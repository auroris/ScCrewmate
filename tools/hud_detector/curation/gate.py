"""Regression gate: compare a candidate ONNX with the committed model on the frozen regression set.

Both models run the 12-tile native 512 x 512 sweep from evaluate_native_crop.py on every frozen frame.
Each cue takes the most confident detection at the production acquire threshold (read from
src/StarCitizen.Crewmate.Core/TurretHud.Yolo.cs), arrows are dropped when brackets pass their threshold (as the
agent does), and compare.classify scores the point. Results are reported per stratum: source (reviewed or
pseudo) x cue, then by split, sight scale, marker colour and capture category.

A stratum fails when, beyond max(--abs-tol, --rel-tol x count), the candidate finds fewer markers, puts
more of them in the wrong place, or raises more false alarms than the baseline, or when its median
centre error grows by more than --max-error-px (brackets) / --max-error-deg (arrows). False alarms on
pseudo-labelled "absent" frames are reported but only fail with --pseudo-absent-fails, because the rules
reader that produced those labels sometimes misses a visible box.

Exit code: 0 pass, 1 regression, 2 could not evaluate.

    python tools/hud_detector/curation/gate.py --candidate captures/hud-detector/yolo_crop512_v3/hud-yolo11n-crop512-v3.onnx
"""
from __future__ import annotations

import argparse
import json
import math
import re
import statistics
import sys
import time
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from common import (  # noqa: E402
    ARCHIVE,
    COMMITTED_MODEL,
    DATASETS,
    REGRESSION_JSON,
    YOLO_THRESHOLDS_SOURCE,
    read_rgb,
    scale_bucket,
    sha256_file,
)
from regression_set import materialised_path, set_digest  # noqa: E402

DEFAULT_THRESHOLDS = {"arrow": 0.20, "brackets": 0.40}


def production_thresholds() -> dict[str, float]:
    found = dict(DEFAULT_THRESHOLDS)
    if YOLO_THRESHOLDS_SOURCE.exists():
        text = YOLO_THRESHOLDS_SOURCE.read_text(encoding="utf-8")
        for cue, name in (("arrow", "NeuralArrowAcquireConfidence"), ("brackets", "NeuralBracketAcquireConfidence")):
            m = re.search(rf"{name}\s*=\s*([0-9.]+)", text)
            if m:
                found[cue] = float(m.group(1))
    return found


def load_rgb(archive: Path, image: dict) -> np.ndarray | None:
    from PIL import Image

    target = materialised_path(image)
    if target.exists():
        with Image.open(target) as im:
            return np.asarray(im.convert("RGB"))
    if (archive / image["path"]).exists():
        return read_rgb(archive, image["path"], int(image["frame"]))
    return None


def detect_all(onnx: Path, images: list[dict], archive: Path, cache_path: Path | None) -> tuple[dict, str]:
    """image id -> list of (cue, x, y, conf). Cached per model hash."""
    cache = {}
    if cache_path and cache_path.exists():
        cache = json.loads(cache_path.read_text(encoding="utf-8"))
    todo = [i for i in images if i["id"] not in cache.get("detections", {})]
    provider = cache.get("provider", "cached")
    if todo:
        from evaluate_native_crop import NativeCropRunner

        runner = NativeCropRunner(onnx)
        provider = runner.provider
        detections = cache.setdefault("detections", {})
        started = time.perf_counter()
        for n, image in enumerate(todo, 1):
            rgb = load_rgb(archive, image)
            if rgb is None:
                continue
            dets, _ = runner.run_full_screen(np.ascontiguousarray(rgb))
            detections[image["id"]] = [(d.cue, round(d.x, 1), round(d.y, 1), round(d.conf, 4)) for d in dets]
            if n % 100 == 0:
                print(f"  {onnx.name}: {n}/{len(todo)} ({n / (time.perf_counter() - started):.1f}/s)", flush=True)
        cache["provider"] = provider
        if cache_path:
            cache_path.parent.mkdir(parents=True, exist_ok=True)
            cache_path.write_text(json.dumps(cache), encoding="utf-8")
    return cache.get("detections", {}), provider


def decide(dets: list, thresholds: dict[str, float]) -> dict[str, tuple[float, float] | None]:
    best = {}
    for cue in ("arrow", "brackets"):
        passing = [d for d in dets if d[0] == cue and d[3] >= thresholds[cue]]
        best[cue] = max(passing, key=lambda d: d[3]) if passing else None
    if best["brackets"] is not None:
        best["arrow"] = None  # the agent drops arrows when strong brackets are present
    return {cue: (d[1], d[2]) if d else None for cue, d in best.items()}


def location_error(cue: str, label: dict, point: tuple[float, float]) -> float:
    from data import HEIGHT, WIDTH

    if cue == "brackets":
        return math.dist(point, (label["x"], label["y"]))
    a = math.atan2(point[1] - HEIGHT / 2, point[0] - WIDTH / 2)
    b = math.atan2(label["y"] - HEIGHT / 2, label["x"] - WIDTH / 2)
    return abs((math.degrees(a - b) + 180) % 360 - 180)


def score(images: list[dict], detections: dict, thresholds: dict[str, float]) -> dict:
    from compare import classify, counts

    outcomes: dict[str, list[str]] = defaultdict(list)
    errors: dict[str, list[float]] = defaultdict(list)
    per_image = {}
    for image in images:
        if image["id"] not in detections:
            continue
        decision = decide(detections[image["id"]], thresholds)
        per_image[image["id"]] = {}
        for label in image["labels"]:
            cue = label["cue"]
            row = {"cue": cue, "state": label["state"], "x": label["x"], "y": label["y"]}
            point = decision[cue]
            result = classify(row, point)
            per_image[image["id"]][cue] = result
            keys = [
                f"{image['source']}|{cue}",
                f"{image['source']}|{cue}|split={image.get('split')}",
                f"{image['source']}|{cue}|scale={scale_bucket(image.get('scale'))}",
                f"{image['source']}|{cue}|colour={image.get('color') or 'unknown'}",
                f"{image['source']}|{cue}|category={image.get('category')}",
                f"all|{cue}",
            ]
            for key in keys:
                outcomes[key].append(result)
                if point is not None and label["state"] == "present":
                    errors[key].append(location_error(cue, label, point))
    strata = {}
    for key, results in sorted(outcomes.items()):
        c = counts(results)
        c["median_error"] = round(statistics.median(errors[key]), 2) if errors[key] else None
        strata[key] = c
    return {"strata": strata, "per_image": per_image}


def compare_strata(base: dict, cand: dict, args) -> list[dict]:
    failures = []

    def tol(n: int) -> int:
        return max(args.abs_tol, math.ceil(args.rel_tol * n))

    for key, b in base.items():
        c = cand.get(key)
        if c is None:
            continue
        if b["present"] >= args.min_count:
            t = tol(b["present"])
            if c["found"] < b["found"] - t:
                failures.append({"stratum": key, "metric": "found", "baseline": b["found"], "candidate": c["found"], "of": b["present"], "tolerance": t})
            if c["wrong_location"] > b["wrong_location"] + t:
                failures.append({"stratum": key, "metric": "wrong_location", "baseline": b["wrong_location"], "candidate": c["wrong_location"], "of": b["present"], "tolerance": t})
        # Pseudo "absent" frames can hide a box the rules reader missed, so by default they only report.
        pseudo_absent_report_only = key.startswith("pseudo|") and not args.pseudo_absent_fails
        if b["reviewed_absent"] >= args.min_count and not pseudo_absent_report_only:
            t = tol(b["reviewed_absent"])
            if c["false_alarm"] > b["false_alarm"] + t:
                failures.append({"stratum": key, "metric": "false_alarm", "baseline": b["false_alarm"], "candidate": c["false_alarm"], "of": b["reviewed_absent"], "tolerance": t})
        if b["median_error"] is not None and c["median_error"] is not None and b["found"] >= args.min_count:
            limit = args.max_error_deg if "|arrow" in key else args.max_error_px
            if c["median_error"] > b["median_error"] + limit:
                failures.append({"stratum": key, "metric": "median_error", "baseline": b["median_error"], "candidate": c["median_error"], "tolerance": limit})
    return failures


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--baseline", type=Path, default=COMMITTED_MODEL)
    parser.add_argument("--archive", type=Path, default=ARCHIVE)
    parser.add_argument("--regression", type=Path, default=REGRESSION_JSON)
    parser.add_argument("--out", type=Path, default=DATASETS / "gate")
    parser.add_argument("--abs-tol", type=int, default=1)
    parser.add_argument("--rel-tol", type=float, default=0.03)
    parser.add_argument("--min-count", type=int, default=5, help="ignore strata with fewer scored labels")
    parser.add_argument("--max-error-px", type=float, default=3.0)
    parser.add_argument("--max-error-deg", type=float, default=2.0)
    parser.add_argument("--pseudo-absent-fails", action="store_true",
                        help="also fail on extra false alarms in pseudo-labelled absent frames (report-only by default)")
    parser.add_argument("--limit", type=int, help="evaluate only the first N frozen images (trial)")
    args = parser.parse_args()

    try:
        regression = json.loads(args.regression.read_text(encoding="utf-8"))
        images = regression["images"][: args.limit] if args.limit else regression["images"]
        if not images:
            raise ValueError(f"{args.regression} holds no images; run regression_set.py freeze")
        thresholds = production_thresholds()
        base_sha, cand_sha = sha256_file(args.baseline), sha256_file(args.candidate)
        cache = args.out / "cache"
        base_dets, base_provider = detect_all(args.baseline, images, args.archive, cache / f"{base_sha[:16]}.json")
        cand_dets, cand_provider = detect_all(args.candidate, images, args.archive, cache / f"{cand_sha[:16]}.json")
    except Exception as error:  # noqa: BLE001 - any failure means the gate could not run
        print(f"gate error: {error}", file=sys.stderr)
        sys.exit(2)

    missing = [i["id"] for i in images if i["id"] not in base_dets or i["id"] not in cand_dets]
    scored = [i for i in images if i["id"] not in missing]
    base = score(scored, base_dets, thresholds)
    cand = score(scored, cand_dets, thresholds)
    failures = compare_strata(base["strata"], cand["strata"], args)
    changed = [
        {"id": i["id"], "path": i["path"], "frame": i["frame"], "cue": cue, "baseline": r, "candidate": cand["per_image"][i["id"]].get(cue)}
        for i in scored for cue, r in base["per_image"][i["id"]].items() if cand["per_image"][i["id"]].get(cue) != r
    ]
    report = {
        "utc": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "passed": not failures,
        "candidate": {"path": str(args.candidate), "sha256": cand_sha, "bytes": args.candidate.stat().st_size, "provider": cand_provider},
        "baseline": {"path": str(args.baseline), "sha256": base_sha, "bytes": args.baseline.stat().st_size, "provider": base_provider},
        "regression_set": {"path": str(args.regression), "digest": regression.get("digest") or set_digest(regression),
                           "images": len(images), "scored": len(scored), "missing_images": missing},
        "thresholds": thresholds,
        "tolerances": {"abs": args.abs_tol, "rel": args.rel_tol, "min_count": args.min_count,
                       "max_error_px": args.max_error_px, "max_error_deg": args.max_error_deg},
        "failures": failures,
        "strata": {k: {"baseline": base["strata"][k], "candidate": cand["strata"].get(k)} for k in base["strata"]},
        "changed_outcomes": changed,
    }
    args.out.mkdir(parents=True, exist_ok=True)
    out = args.out / f"gate-{cand_sha[:12]}-vs-{base_sha[:12]}.json"
    out.write_text(json.dumps(report, indent=1) + "\n", encoding="utf-8")
    with (args.out / "history.jsonl").open("a", encoding="utf-8") as history:
        history.write(json.dumps({k: report[k] for k in ("utc", "passed", "candidate", "baseline", "thresholds")}
                                 | {"regression_digest": report["regression_set"]["digest"], "failures": len(failures)}) + "\n")

    print(f"baseline  {args.baseline.name} {base_sha[:12]} ({base_provider})")
    print(f"candidate {args.candidate.name} {cand_sha[:12]} ({cand_provider})")
    print(f"{len(scored)} frozen images scored, {len(missing)} unavailable; thresholds {thresholds}")
    print(f"{'stratum':46} {'found':>11} {'wrong':>9} {'false':>9} {'err':>11}")
    for key, b in base["strata"].items():
        if key.count("|") > 1 and b["present"] + b["reviewed_absent"] < args.min_count:
            continue
        c = cand["strata"][key]
        print(f"{key:46} {b['found']:4}->{c['found']:<4}/{b['present']:<3} {b['wrong_location']:3}->{c['wrong_location']:<4}"
              f" {b['false_alarm']:3}->{c['false_alarm']:<4} {str(b['median_error']):>5}->{str(c['median_error']):<5}")
    print(f"{len(changed)} label outcomes changed; report {out}")
    if failures:
        print("REGRESSION:")
        for f in failures:
            print(f"  {f}")
        sys.exit(1)
    print("PASS")


if __name__ == "__main__":
    main()
