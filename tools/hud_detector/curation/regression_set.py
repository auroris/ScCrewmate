"""Maintain the frozen YOLO regression set in tools/hud_detector/regression_set.json.

The set never enters training: curate.py drops any frame whose SHA-256 matches, any frame within
``guard_frames`` of a frozen frame in the same run, and any near-duplicate by difference hash. Images are
hard-linked (or copied) into captures/datasets/regression-set/images/ so they survive a cleanup of
captures/runs; the JSON keeps hashes and labels so the set can be verified and rebuilt.

    python tools/hud_detector/curation/regression_set.py freeze            # first build
    python tools/hud_detector/curation/regression_set.py freeze --extend   # add pseudo frames from new runs
    python tools/hud_detector/curation/regression_set.py add --labels my-review.csv --reason "tracer over brackets"
    python tools/hud_detector/curation/regression_set.py export-review     # CSV + contact sheets to check pseudo labels
    python tools/hud_detector/curation/regression_set.py remove --ids <id> ...
    python tools/hud_detector/curation/regression_set.py verify
    python tools/hud_detector/curation/regression_set.py stats

Sources:
  reviewed  hand-reviewed labels: final-labels.csv (test), development-labels.csv (validation, sequence),
            and anything added with ``add`` (development-labels.csv column layout).
  pseudo    rule-measured frames from runs the committed model never trained on (no YOLO-supplied cue):
            brackets present at the measured box centre, an arrow snapped from pixels along the logged
            bearing, or an idle frame with both cues absent. Pseudo labels inherit the rules reader's
            mistakes, so the gate reports them separately from reviewed labels.
"""
from __future__ import annotations

import argparse
import csv
import json
import math
import os
import random
import shutil
import sys
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from common import (  # noqa: E402
    ARCHIVE,
    DATASETS,
    NEAR_NEURAL_FRAMES,
    REGRESSION_IMAGES,
    REGRESSION_JSON,
    V2_HOLDOUT_RUN_TAGS,
    V2_MINED_RUN_TAGS,
    bgr_frame_bytes,
    dhash_rgb,
    hamming_to_many,
    label_group,
    phash_matrix,
    priority,
    read_csv_rows,
    read_reviewed_labels,
    read_rgb,
    reviewed_eval_groups,
    reviewed_train_groups,
    scale_bucket,
    sha256_bytes,
    sha256_file,
    stratum_key,
    to_float,
    to_int,
)

DEFAULT_GUARD = 30
DUP_HAMMING = 12


def now_utc() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def load_set(path: Path = REGRESSION_JSON) -> dict:
    if path.exists():
        return json.loads(path.read_text(encoding="utf-8"))
    return {"version": 1, "images": []}


def set_digest(data: dict) -> str:
    canonical = json.dumps(sorted(data.get("images", []), key=lambda i: i["sha256"]), sort_keys=True, separators=(",", ":"))
    return sha256_bytes(canonical.encode("utf-8"))


def save_set(data: dict, path: Path = REGRESSION_JSON) -> None:
    data["images"].sort(key=lambda i: (i["source"], i.get("split", ""), i["path"], i["frame"]))
    data["updated_utc"] = now_utc()
    data["digest"] = set_digest(data)
    path.write_text(json.dumps(data, indent=1) + "\n", encoding="utf-8")


def materialised_path(image: dict) -> Path:
    return REGRESSION_IMAGES / f"{image['sha256'][:20]}.png"


def image_sha_and_rgb(archive: Path, rel_path: str, frame: int) -> tuple[str, np.ndarray]:
    full = archive / rel_path
    sha = sha256_bytes(bgr_frame_bytes(full, frame)) if full.suffix == ".bgr" else sha256_file(full)
    return sha, read_rgb(archive, rel_path, frame)


def materialise(archive: Path, image: dict, rgb: np.ndarray | None = None) -> None:
    target = materialised_path(image)
    if target.exists():
        return
    target.parent.mkdir(parents=True, exist_ok=True)
    source = archive / image["path"]
    if source.suffix == ".png":
        try:
            os.link(source, target)  # a hard link keeps the bytes alive after captures/runs is cleaned
            return
        except OSError:
            shutil.copy2(source, target)
            return
    from PIL import Image

    Image.fromarray(rgb if rgb is not None else read_rgb(archive, image["path"], image["frame"])).save(target, compress_level=1)


def labels_for_role(row: dict, rgb: np.ndarray) -> list[dict] | None:
    role = row["role"]
    if role == "bracket":
        return [{"cue": "brackets", "state": "present", "x": int(round(float(row["label_x"]))), "y": int(round(float(row["label_y"])))}]
    if role == "arrow":
        from train_native_crop_v2 import is_red_sight_bar_frame, snap_arrow_center

        scale = to_float(row.get("scale"))
        sx, sy = to_int(row.get("sx")), to_int(row.get("sy"))
        for s in ([scale] if scale else [1.6, 1.0]):
            if sx is not None and sy is not None and is_red_sight_bar_frame(rgb, sx, sy, s):
                return None
            snapped = snap_arrow_center(rgb, float(row["ux"]), float(row["uy"]), s)
            if snapped:
                return [{"cue": "arrow", "state": "present", "x": int(round(snapped[0])), "y": int(round(snapped[1]))}]
        return None
    if role == "idle_neg":
        return [{"cue": "arrow", "state": "absent", "x": None, "y": None},
                {"cue": "brackets", "state": "absent", "x": None, "y": None}]
    return None


def reviewed_images(archive: Path) -> list[dict]:
    wanted = {"test", "validation", "sequence"}
    groups: dict[tuple[str, int], list[dict]] = defaultdict(list)
    for row in read_reviewed_labels(archive):
        if row["source_file"].endswith(("development-labels.csv", "final-labels.csv")) and row["split"] in wanted:
            groups[(row["path"], row["frame"])].append(row)
    images = []
    for (rel, frame), rows in sorted(groups.items()):
        if not (archive / rel).exists():
            print(f"  skipped missing reviewed image {rel}#{frame}")
            continue
        sha, rgb = image_sha_and_rgb(archive, rel, frame)
        style = rows[0].get("style", "")
        image = {
            "id": sha[:20], "sha256": sha, "phash": dhash_rgb(rgb), "path": rel, "frame": frame,
            "run": label_group(rel).split("/")[-1], "category": Path(rel).stem.split("-")[-1] if rel.endswith(".png") else "recording",
            "scale": 1.6 if style == "enlarged" else 1.0 if style == "standard" else None,
            "color": rows[0].get("color") or None, "source": "reviewed", "split": rows[0]["split"],
            "reason": f"{rows[0]['source_file']} {rows[0]['split']}", "added_utc": now_utc(),
            "labels": [{"cue": r["cue"], "state": r["state"], "x": r["x"], "y": r["y"]} for r in rows
                       if r["state"] in ("present", "absent")],
        }
        if image["labels"]:
            materialise(archive, image, rgb)
            images.append(image)
    return images


def pick_pseudo(archive: Path, index_rows: list[dict], existing: list[dict], per_stratum: int, guard: int,
                seed: int, holdout_tags: set[str]) -> list[dict]:
    excluded_groups = reviewed_eval_groups(archive) | reviewed_train_groups(archive)
    mined = set(V2_MINED_RUN_TAGS)
    existing_sha = {i["sha256"] for i in existing}
    existing_frames = defaultdict(list)
    for i in existing:
        existing_frames[i["run"]].append(int(i["frame"]))
    phashes = phash_matrix([i["phash"] for i in existing if i.get("phash")])
    have = Counter(f"{i.get('role', '')}|{i.get('category', '')}|{scale_bucket(i.get('scale'))}|{i.get('color') or 'unknown'}"
                   for i in existing if i["source"] == "pseudo")

    eligible = []
    for r in index_rows:
        if r["role"] not in ("bracket", "arrow", "idle_neg") or not r.get("sha256"):
            continue
        if r["tag"] in mined or f"runs/{r['run']}" in excluded_groups or r["sha256"] in existing_sha:
            continue
        # Frozen pseudo labels must be trustworthy: skip readings the rules reader is least sure of.
        # (Hard cases belong in the set too, but through `add` after a human review.)
        if r.get("limit") in ("True", "true") or r.get("temporal_box") in ("True", "true") \
                or r.get("continued_box") in ("True", "true"):
            continue
        if r["role"] == "idle_neg" and r["category"] != "idle":
            continue  # a "lost"/"unseen" frame can still show the target the reader just dropped
        if r["role"] == "idle_neg":
            near = to_int(r.get("near_neural"))
            if near is not None and near <= 6 * NEAR_NEURAL_FRAMES:
                continue  # YOLO saw something nearby: "absent" would be a guess
        eligible.append(r)

    rng = random.Random(seed)
    strata: dict[str, list[dict]] = defaultdict(list)
    for r in eligible:
        strata[stratum_key(r, r["role"])].append(r)

    chosen: list[dict] = []
    for key in sorted(strata):
        pool = strata[key]
        room = per_stratum - have[key]
        if room <= 0:
            continue
        by_priority = sorted(pool, key=lambda r: (-priority(r), rng.random()))
        shuffled = pool[:]
        rng.shuffle(shuffled)
        runs_in_pool = {r["run"] for r in pool}
        run_cap = room if len(runs_in_pool) == 1 else max(1, (room + 1) // 2)
        per_run = Counter()
        taken = 0
        for a, b in zip(by_priority, shuffled):  # alternate hard cases and representative ones
            for r in (a, b):
                if taken >= room:
                    break
                f = int(r["frame"])
                if per_run[r["run"]] >= run_cap or any(abs(f - g) <= guard for g in existing_frames[r["run"]]):
                    continue
                if len(phashes) and hamming_to_many(r["phash"], phashes).min() <= DUP_HAMMING:
                    continue
                rgb = read_rgb(archive, r["png"], f)
                labels = labels_for_role(r, rgb)
                if not labels:
                    continue
                image = {
                    "id": r["sha256"][:20], "sha256": r["sha256"], "phash": r["phash"], "path": r["png"], "frame": f,
                    "run": r["run"], "category": r["category"], "scale": to_float(r.get("scale")),
                    "color": r.get("color") or None, "source": "pseudo",
                    "split": "holdout-run" if r["tag"] in holdout_tags else "holdout-frame",
                    "role": r["role"], "reason": f"stratum {key}, priority {priority(r)}", "added_utc": now_utc(),
                    "labels": labels,
                }
                materialise(archive, image, rgb)
                chosen.append(image)
                existing_frames[r["run"]].append(f)
                phashes = np.vstack([phashes, phash_matrix([r["phash"]])])
                per_run[r["run"]] += 1
                taken += 1
            if taken >= room:
                break
    return chosen


def cmd_freeze(args) -> None:
    data = load_set(args.json)
    if data["images"] and not (args.extend or args.force):
        sys.exit(f"{args.json} already holds {len(data['images'])} frozen images. Use --extend to add pseudo frames "
                 "from new runs, or --force to rebuild (this changes the benchmark).")
    if args.force:
        data = {"version": 1, "images": []}
    data.setdefault("created_utc", now_utc())
    data["description"] = ("Frozen YOLO HUD regression set. Never train on these frames; "
                           "see tools/hud_detector/curation/regression_set.py.")
    data["scoring"] = "compare.classify: arrows within 12 deg bearing and 36 px radius; brackets within 24 px of centre."
    data["holdout_runs"] = sorted(set(data.get("holdout_runs", [])) | set(args.holdout_run))
    data["guard_frames"] = args.guard
    index_rows = read_csv_rows(args.index)
    if not data["images"]:
        print("Adding reviewed benchmark frames...", flush=True)
        data["images"].extend(reviewed_images(args.archive))
    print("Sampling pseudo-labelled frames...", flush=True)
    data["images"].extend(pick_pseudo(args.archive, index_rows, data["images"], args.per_stratum, args.guard,
                                      args.seed, set(data["holdout_runs"])))
    save_set(data, args.json)
    if args.force and REGRESSION_IMAGES.exists():
        # Only our own hard links / copies live here; the archive originals are untouched.
        keep = {materialised_path(i).name for i in data["images"]}
        stale = [p for p in REGRESSION_IMAGES.glob("*.png") if p.name not in keep]
        for p in stale:
            p.unlink()
        print(f"removed {len(stale)} stale materialised images")
    print_stats(data)


def cmd_add(args) -> None:
    data = load_set(args.json)
    index = {}
    if args.index.exists():
        index = {(r["png"], int(r["frame"])): r for r in read_csv_rows(args.index)}
    by_sha = {i["sha256"]: i for i in data["images"]}
    groups: dict[tuple[str, int], list[dict]] = defaultdict(list)
    with args.labels.open(newline="", encoding="utf-8") as stream:
        for row in csv.DictReader(stream):
            groups[(row["path"], int(row["frame"]))].append(row)
    added = merged = 0
    for (rel, frame), rows in groups.items():
        sha, rgb = image_sha_and_rgb(args.archive, rel, frame)
        labels = [{"cue": r["cue"], "state": r["state"], "x": to_int(r.get("x")), "y": to_int(r.get("y"))}
                  for r in rows if r["state"] in ("present", "absent")]
        if sha in by_sha:
            image = by_sha[sha]
            keep = [lab for lab in image["labels"] if lab["cue"] not in {lab2["cue"] for lab2 in labels}]
            image["labels"] = keep + labels
            image["source"] = "reviewed"
            image["reason"] = f"{image.get('reason', '')}; reviewed: {args.reason}".strip("; ")
            merged += 1
            continue
        meta = index.get((rel, frame), {})
        style = rows[0].get("style", "")
        image = {
            "id": sha[:20], "sha256": sha, "phash": dhash_rgb(rgb), "path": rel, "frame": frame,
            "run": label_group(rel).split("/")[-1],
            "category": meta.get("category") or (Path(rel).stem.split("-")[-1] if rel.endswith(".png") else "recording"),
            "scale": to_float(meta.get("scale")) or (1.6 if style == "enlarged" else 1.0 if style == "standard" else None),
            "color": rows[0].get("color") or meta.get("color") or None,
            "source": "reviewed", "split": "added", "reason": args.reason, "added_utc": now_utc(), "labels": labels,
        }
        materialise(args.archive, image, rgb)
        data["images"].append(image)
        by_sha[sha] = image
        added += 1
    save_set(data, args.json)
    print(f"added {added} images, updated labels on {merged}; set now holds {len(data['images'])} images")


def cmd_verify(args) -> None:
    data = load_set(args.json)
    missing, relinked = [], 0
    for image in data["images"]:
        target = materialised_path(image)
        if target.exists():
            continue
        source = args.archive / image["path"]
        if source.exists():
            sha, rgb = image_sha_and_rgb(args.archive, image["path"], image["frame"])
            if sha == image["sha256"]:
                materialise(args.archive, image, rgb)
                relinked += 1
                continue
        missing.append(image)
    print(f"{len(data['images'])} images, {relinked} re-linked, {len(missing)} missing; digest {data.get('digest', '?')[:16]}")
    for image in missing[:20]:
        print(f"  missing {image['id']} {image['path']}#{image['frame']}")
    if missing:
        sys.exit(1)


def cmd_export_review(args) -> None:
    """Write a review CSV (development-labels.csv columns plus id/sheet) and numbered contact sheets."""
    from PIL import Image, ImageDraw

    data = load_set(args.json)
    images = [i for i in data["images"] if i["source"] == "pseudo"]
    out_dir = DATASETS / "regression-set" / "review"
    out_dir.mkdir(parents=True, exist_ok=True)
    rows, tiles = [], []
    for n, image in enumerate(images, 1):
        style = "enlarged" if (image.get("scale") or 1.0) > 1.1 else "standard"
        for lab in image["labels"]:
            rows.append({"id": image["id"], "sheet": f"{(n - 1) // 16 + 1}:{(n - 1) % 16 + 1}", "path": image["path"],
                         "frame": image["frame"], "split": "regression", "style": style, "color": image.get("color") or "",
                         "cue": lab["cue"], "state": lab["state"], "x": lab["x"] if lab["x"] is not None else "",
                         "y": lab["y"] if lab["y"] is not None else ""})
        with Image.open(materialised_path(image)) as im:
            im = im.convert("RGB")
            present = [lab for lab in image["labels"] if lab["state"] == "present"]
            if present:
                x, y = present[0]["x"], present[0]["y"]
                tile = im.crop((x - 160, y - 160, x + 160, y + 160))
                draw = ImageDraw.Draw(tile)
                draw.line((145, 160, 175, 160), fill=(0, 255, 255))
                draw.line((160, 145, 160, 175), fill=(0, 255, 255))
            else:
                tile = im.resize((320, 180)).crop((0, -70, 320, 250))
                draw = ImageDraw.Draw(tile)
            label = ",".join(f"{lab['cue']}:{lab['state']}" for lab in image["labels"])
            draw.rectangle((0, 0, 320, 14), fill=(0, 0, 0))
            draw.text((3, 2), f"#{(n - 1) % 16 + 1} {image['category']} {image.get('scale')} {label}", fill=(255, 255, 0))
            tiles.append(tile)
    for page in range(0, len(tiles), 16):
        sheet = Image.new("RGB", (4 * 320, 4 * 320))
        for k, tile in enumerate(tiles[page:page + 16]):
            sheet.paste(tile, ((k % 4) * 320, (k // 4) * 320))
        sheet.save(out_dir / f"sheet-{page // 16 + 1:02d}.jpg", quality=88)
    fields = ["id", "sheet", "path", "frame", "split", "style", "color", "cue", "state", "x", "y"]
    with (out_dir / "review.csv").open("w", newline="", encoding="utf-8") as stream:
        writer = csv.DictWriter(stream, fieldnames=fields)
        writer.writeheader()
        writer.writerows(rows)
    print(f"{len(images)} pseudo images -> {out_dir / 'review.csv'} and {math.ceil(len(tiles) / 16)} sheets in {out_dir}.\n"
          "Fix wrong rows (state/x/y), delete rows you cannot judge, then: "
          "regression_set.py add --labels <that csv> --reason \"reviewed pseudo labels\"; "
          "drop unusable frames with: regression_set.py remove --ids <id> ...")


def cmd_remove(args) -> None:
    data = load_set(args.json)
    before = len(data["images"])
    gone = [i for i in data["images"] if i["id"] in set(args.ids)]
    data["images"] = [i for i in data["images"] if i["id"] not in set(args.ids)]
    save_set(data, args.json)
    for image in gone:
        target = materialised_path(image)
        if target.exists():
            target.unlink()
    print(f"removed {before - len(data['images'])} images; {len(data['images'])} remain. Removed frames may now be "
          "used for training again unless you also add their run to holdout_runs.")


def print_stats(data: dict) -> None:
    images = data["images"]
    labels = Counter()
    for i in images:
        for lab in i["labels"]:
            labels[(i["source"], lab["cue"], lab["state"])] += 1
    print(f"{len(images)} images ({Counter(i['source'] for i in images)}), digest {data.get('digest', '?')[:16]}")
    print("splits:", dict(Counter(i.get("split") for i in images)))
    print("labels:", {"/".join(k): v for k, v in sorted(labels.items())})
    print("scale:", dict(Counter(scale_bucket(i.get("scale")) for i in images)),
          "colour:", dict(Counter(i.get("color") or "unknown" for i in images)))
    print("runs:", len({i["run"] for i in images}))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--archive", type=Path, default=ARCHIVE)
    parser.add_argument("--json", type=Path, default=REGRESSION_JSON)
    parser.add_argument("--index", type=Path, default=DATASETS / "index.csv")
    sub = parser.add_subparsers(dest="command", required=True)
    freeze = sub.add_parser("freeze", help="build the set, or --extend it with pseudo frames from new runs")
    freeze.add_argument("--per-stratum", type=int, default=12)
    freeze.add_argument("--guard", type=int, default=DEFAULT_GUARD, help="frames either side kept out of training")
    freeze.add_argument("--holdout-run", nargs="*", default=list(V2_HOLDOUT_RUN_TAGS),
                        help="run tags excluded from training entirely")
    freeze.add_argument("--seed", type=int, default=7292)
    freeze.add_argument("--extend", action="store_true")
    freeze.add_argument("--force", action="store_true")
    add = sub.add_parser("add", help="add reviewed hard cases (development-labels.csv columns)")
    add.add_argument("--labels", type=Path, required=True)
    add.add_argument("--reason", required=True)
    sub.add_parser("verify", help="check every frozen image is present and unchanged")
    sub.add_parser("stats")
    sub.add_parser("export-review", help="review CSV and contact sheets for the pseudo-labelled frames")
    remove = sub.add_parser("remove", help="drop frozen images by id")
    remove.add_argument("--ids", nargs="+", required=True)
    args = parser.parse_args()
    if args.command == "freeze":
        cmd_freeze(args)
    elif args.command == "add":
        cmd_add(args)
    elif args.command == "export-review":
        cmd_export_review(args)
    elif args.command == "remove":
        cmd_remove(args)
    elif args.command == "verify":
        cmd_verify(args)
    else:
        print_stats(load_set(args.json))


if __name__ == "__main__":
    main()
