"""Select a balanced, de-duplicated training manifest from captures/datasets/index.csv.

Steps:
  1. Assign each indexed PNG the role train_native_crop_v2.py would mine it for (bracket, arrow,
     redbar_neg, idle_neg); frames whose cue came from YOLO are skipped as circular pseudo-labels.
  2. Exclude the frozen regression set: matching SHA-256, frames within its guard band in the same run,
     near-duplicates by difference hash, its hold-out runs, and every run used by reviewed
     validation/sequence/test labels.
  3. Within each stratum (role x category x sight scale x marker colour) take frames in priority order
     (lost/jump/acquired, frames next to a YOLO fallback, traverse limit, temporal/continued boxes,
     rules-vs-YOLO disagreement from optional HudReplay outputs), skipping byte duplicates, frames
     closer than --min-gap in the same run, and near-duplicates whose label also matches.
  4. Cap each stratum (--cap) and each run's share of it (--run-share).

Writes captures/datasets/train-manifest.csv and a .summary.json beside it. The manifest lists source
PNGs; train_native_crop_v2.py --frames-manifest crops and labels them.

    python tools/hud_detector/curation/curate.py
    python tools/hud_detector/curation/curate.py --cap 200 --replay captures/regression/hybrid.jsonl captures/regression/rules.jsonl
"""
from __future__ import annotations

import argparse
import json
import math
import sys
from collections import Counter, defaultdict
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from common import (  # noqa: E402
    ARCHIVE,
    DATASETS,
    REGRESSION_JSON,
    hamming_to_many,
    phash_matrix,
    priority,
    read_csv_rows,
    reviewed_eval_groups,
    stratum_key,
    to_float,
    write_csv_rows,
)
from index_runs import FIELDS as INDEX_FIELDS  # noqa: E402

TRAIN_ROLES = ("bracket", "arrow", "redbar_neg", "idle_neg")
MANIFEST_FIELDS = INDEX_FIELDS + ["stratum", "priority", "disagreement"]


def load_disagreements(paths: list[Path]) -> set[tuple[str, int]]:
    """Frames where two HudReplay outputs (e.g. --detector rules and --detector yolo) disagree."""
    if len(paths) < 2:
        return set()
    readings = []
    for path in paths:
        table = {}
        with path.open(encoding="utf-8") as stream:
            for line in stream:
                r = json.loads(line)
                table[(r["Path"], int(r["Frame"]))] = (r.get("Cue"), r.get("X"), r.get("Y"))
        readings.append(table)
    out = set()
    for key in set(readings[0]).intersection(*readings[1:]):
        cues = {t[key][0] for t in readings}
        if len(cues) > 1:
            out.add(key)
            continue
        points = [(t[key][1], t[key][2]) for t in readings if t[key][1] is not None]
        if len(points) > 1 and max(math.dist(p, points[0]) for p in points) > 24:
            out.add(key)
    return out


def same_label(a: dict, b: dict) -> bool:
    """Two frames teach the same thing if their labels agree (negatives always do)."""
    if a["role"] != b["role"]:
        return False
    if a["role"] == "bracket":
        return math.dist((float(a["label_x"]), float(a["label_y"])), (float(b["label_x"]), float(b["label_y"]))) <= 24
    if a["role"] == "arrow":
        ua, va, ub, vb = (to_float(a["ux"]) or 0, to_float(a["uy"]) or 0, to_float(b["ux"]) or 0, to_float(b["uy"]) or 0)
        angle = abs((math.degrees(math.atan2(va, ua) - math.atan2(vb, ub)) + 180) % 360 - 180)
        return angle <= 8
    return True


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--archive", type=Path, default=ARCHIVE)
    parser.add_argument("--index", type=Path, default=DATASETS / "index.csv")
    parser.add_argument("--regression", type=Path, default=REGRESSION_JSON)
    parser.add_argument("--out", type=Path, default=DATASETS / "train-manifest.csv")
    parser.add_argument("--cap", type=int, default=120, help="maximum frames per stratum")
    parser.add_argument("--run-share", type=float, default=0.5, help="maximum share of a stratum from one run")
    parser.add_argument("--min-gap", type=int, default=10, help="minimum frame spacing within a run and stratum")
    parser.add_argument("--dup-hamming", type=int, default=12, help="difference-hash distance (of 256) treated as duplicate")
    parser.add_argument("--runs", nargs="*", help="only runs whose name contains one of these strings")
    parser.add_argument("--replay", type=Path, nargs="*", default=[], help="two or more HudReplay outputs to flag disagreements")
    args = parser.parse_args()

    rows = read_csv_rows(args.index)
    if args.runs:
        rows = [r for r in rows if any(s in r["run"] for s in args.runs)]
    regression = json.loads(args.regression.read_text(encoding="utf-8")) if args.regression.exists() else {"images": []}
    frozen = regression.get("images", [])
    guard = int(regression.get("guard_frames", 30))
    holdout_tags = set(regression.get("holdout_runs", []))
    frozen_sha = {i["sha256"] for i in frozen}
    frozen_frames = defaultdict(list)
    for i in frozen:
        frozen_frames[i["run"]].append(int(i["frame"]))
    frozen_phash = phash_matrix([i["phash"] for i in frozen if i.get("phash")])
    eval_groups = reviewed_eval_groups(args.archive)
    disagreements = load_disagreements(args.replay)
    if not frozen:
        print(f"warning: {args.regression} is empty; run regression_set.py freeze first so the benchmark stays out of training")

    excluded = Counter()
    candidates: dict[str, list[dict]] = defaultdict(list)
    for r in rows:
        if r["role"] not in TRAIN_ROLES:
            excluded["no training role (YOLO cue, missing offsets, or other)"] += 1
            continue
        if not r.get("sha256"):
            excluded["not hashed"] += 1
            continue
        if r["tag"] in holdout_tags:
            excluded["regression hold-out run"] += 1
            continue
        if f"runs/{r['run']}" in eval_groups:
            excluded["reviewed validation/sequence/test run"] += 1
            continue
        if r["sha256"] in frozen_sha:
            excluded["regression frame (sha256)"] += 1
            continue
        f = int(r["frame"])
        if any(abs(f - g) <= guard for g in frozen_frames.get(r["run"], ())):
            excluded["within regression guard band"] += 1
            continue
        if len(frozen_phash) and hamming_to_many(r["phash"], frozen_phash).min() <= args.dup_hamming:
            excluded["near-duplicate of a regression frame"] += 1
            continue
        r["disagreement"] = (r["png"], f) in disagreements
        r["priority"] = priority(r)
        r["stratum"] = stratum_key(r, r["role"])
        candidates[r["stratum"]].append(r)

    chosen: list[dict] = []
    per_stratum = {}
    seen_sha: set[str] = set()
    for key in sorted(candidates):
        pool = sorted(candidates[key], key=lambda r: (-r["priority"], r["run"], int(r["frame"])))
        run_count = len({r["run"] for r in pool})
        run_cap = args.cap if run_count == 1 else max(1, math.ceil(args.cap * args.run_share))
        kept: list[dict] = []
        kept_hash = np.zeros((0, 32), dtype=np.uint8)
        per_run = Counter()
        frames_by_run = defaultdict(list)
        reasons = Counter()
        for r in pool:
            if len(kept) >= args.cap:
                reasons["stratum cap"] += 1
                continue
            if r["sha256"] in seen_sha:
                reasons["byte duplicate"] += 1
                continue
            if per_run[r["run"]] >= run_cap:
                reasons["run share cap"] += 1
                continue
            f = int(r["frame"])
            if any(abs(f - g) < args.min_gap for g in frames_by_run[r["run"]]):
                reasons["closer than min gap"] += 1
                continue
            if len(kept_hash):
                close = np.nonzero(hamming_to_many(r["phash"], kept_hash) <= args.dup_hamming)[0]
                if any(same_label(r, kept[i]) for i in close):
                    reasons["near duplicate"] += 1
                    continue
            kept.append(r)
            kept_hash = np.vstack([kept_hash, phash_matrix([r["phash"]])])
            seen_sha.add(r["sha256"])
            per_run[r["run"]] += 1
            frames_by_run[r["run"]].append(f)
        chosen.extend(kept)
        per_stratum[key] = {"candidates": len(pool), "kept": len(kept), "runs": dict(per_run), "dropped": dict(reasons)}

    chosen.sort(key=lambda r: (r["run"], int(r["frame"])))
    write_csv_rows(args.out, chosen, MANIFEST_FIELDS)
    summary = {
        "index": str(args.index), "regression_digest": regression.get("digest"), "cap": args.cap,
        "run_share": args.run_share, "min_gap": args.min_gap, "dup_hamming": args.dup_hamming,
        "indexed": len(rows), "selected": len(chosen), "excluded": dict(excluded),
        "selected_by_role": dict(Counter(r["role"] for r in chosen)),
        "selected_by_run": dict(Counter(r["run"] for r in chosen)), "strata": per_stratum,
    }
    args.out.with_suffix(".summary.json").write_text(json.dumps(summary, indent=1) + "\n", encoding="utf-8")

    print(f"{len(rows)} indexed -> {len(chosen)} selected into {args.out}")
    print("excluded:", dict(excluded))
    print("selected by role:", summary["selected_by_role"])
    print(f"{'stratum':44} {'cand':>6} {'kept':>5}  dropped")
    for key, s in per_stratum.items():
        print(f"{key:44} {s['candidates']:6} {s['kept']:5}  {s['dropped']}")


if __name__ == "__main__":
    main()
