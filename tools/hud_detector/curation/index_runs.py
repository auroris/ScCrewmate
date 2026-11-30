"""Index every saved run PNG under captures/runs into captures/datasets/index.csv.

One row per PNG: run, frame, category (from the file name), the run CSV / diagnostic JSONL fields for
that frame, any reviewed label, file size, SHA-256 and a 256-bit difference hash. Re-running reuses rows
whose file size and modification time are unchanged, so only new captures are hashed.

    python tools/hud_detector/curation/index_runs.py
    python tools/hud_detector/curation/index_runs.py --runs 181611 040731 --max-files 400
"""
from __future__ import annotations

import argparse
import os
import sys
import time
from collections import Counter, defaultdict
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from common import (  # noqa: E402
    ARCHIVE,
    DATASETS,
    KNOWN_RUN_SCALES,
    PNG_RE,
    assign_role,
    dhash_png,
    load_run_frames,
    nearest_distance,
    read_csv_rows,
    read_reviewed_labels,
    run_tag,
    sha256_file,
    summarise_labels,
    write_csv_rows,
)

FIELDS = [
    "run", "tag", "png", "frame", "category", "ring", "cue", "neural", "limit", "scale", "color",
    "sx", "sy", "tx", "ty", "ux", "uy", "steering", "continued_box", "panel_confirmed_box", "temporal_box",
    "elapsed_ms", "near_neural", "has_diag", "has_csv_row", "role", "label_x", "label_y",
    "reviewed", "bytes", "mtime_ns", "sha256", "phash",
]


def _hash_one(job: tuple[str, str]) -> tuple[str, str, str]:
    rel, full = job
    path = Path(full)
    return rel, sha256_file(path), dhash_png(path)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--archive", type=Path, default=ARCHIVE)
    parser.add_argument("--out", type=Path, default=DATASETS / "index.csv")
    parser.add_argument("--runs", nargs="*", help="only runs whose folder name contains one of these strings")
    parser.add_argument("--max-files", type=int, help="stop after this many PNGs (for trials)")
    parser.add_argument("--workers", type=int, default=max(1, min(8, (os.cpu_count() or 2) - 1)))
    parser.add_argument("--refresh", action="store_true", help="re-hash every file")
    args = parser.parse_args()

    runs_dir = args.archive / "runs"
    run_dirs = sorted(p for p in runs_dir.iterdir() if p.is_dir() and p.name.startswith("turret-"))
    if args.runs:
        run_dirs = [p for p in run_dirs if any(s in p.name for s in args.runs)]

    previous: dict[str, dict] = {}
    if args.out.exists() and not args.refresh:
        previous = {r["png"]: r for r in read_csv_rows(args.out)}

    reviewed = defaultdict(list)
    for row in read_reviewed_labels(args.archive):
        reviewed[(row["path"], row["frame"])].append(row)

    rows: list[dict] = []
    jobs: list[tuple[str, str]] = []
    reused = 0
    started = time.perf_counter()
    for run_dir in run_dirs:
        pngs = []
        for entry in os.scandir(run_dir):
            match = PNG_RE.match(entry.name)
            if match:
                pngs.append((int(match.group(1)), match.group(2), entry))
        if not pngs:
            continue
        pngs.sort(key=lambda t: (t[0], t[1]))
        if args.max_files is not None:
            pngs = pngs[: max(0, args.max_files - len(rows))]
        meta, neural_frames = load_run_frames(run_dir, {f for f, _, _ in pngs})
        for frame, category, entry in pngs:
            stat = entry.stat()
            rel = f"runs/{run_dir.name}/{entry.name}"
            m = meta.get(frame, {})
            row = {
                "run": run_dir.name,
                "tag": run_tag(run_dir.name),
                "png": rel,
                "frame": frame,
                "category": category,
                "has_csv_row": "ring" in m,
                "near_neural": nearest_distance(neural_frames, frame),
                "reviewed": summarise_labels(reviewed.get((rel, frame), [])),
                "bytes": stat.st_size,
                "mtime_ns": stat.st_mtime_ns,
                **{k: m.get(k) for k in ("ring", "cue", "neural", "limit", "scale", "color", "sx", "sy", "tx", "ty",
                                          "ux", "uy", "steering", "continued_box", "panel_confirmed_box",
                                          "temporal_box", "elapsed_ms", "has_diag")},
            }
            if row["scale"] is None and row["tag"] in KNOWN_RUN_SCALES:
                row["scale"] = KNOWN_RUN_SCALES[row["tag"]]
            role, lx, ly = assign_role(row)
            row.update(role=role, label_x=lx, label_y=ly)
            old = previous.get(rel)
            if old and old.get("sha256") and str(old.get("bytes")) == str(stat.st_size) and str(old.get("mtime_ns")) == str(stat.st_mtime_ns):
                row["sha256"], row["phash"] = old["sha256"], old["phash"]
                reused += 1
            else:
                jobs.append((rel, entry.path))
            rows.append(row)
        if args.max_files is not None and len(rows) >= args.max_files:
            break

    print(f"{len(rows)} PNGs in {len({r['run'] for r in rows})} runs; hashing {len(jobs)} ({reused} reused) "
          f"with {args.workers} workers", flush=True)
    by_png = {r["png"]: r for r in rows}
    done = 0
    if jobs:
        with ProcessPoolExecutor(max_workers=args.workers) as pool:
            for rel, sha, phash in pool.map(_hash_one, jobs, chunksize=8):
                by_png[rel]["sha256"], by_png[rel]["phash"] = sha, phash
                done += 1
                if done % 500 == 0:
                    rate = done / max(1e-6, time.perf_counter() - started)
                    print(f"  hashed {done}/{len(jobs)} ({rate:.1f}/s)", flush=True)

    # Keep rows for runs outside a --runs/--max-files trial so a partial index never forgets data.
    if previous and (args.runs or args.max_files is not None):
        seen = set(by_png)
        rows.extend(r for png, r in previous.items() if png not in seen)
    rows.sort(key=lambda r: (r["run"], int(r["frame"]), r["category"]))
    write_csv_rows(args.out, rows, FIELDS)

    dup = Counter(r["sha256"] for r in rows if r.get("sha256"))
    print(f"wrote {args.out} ({len(rows)} rows, {sum(c - 1 for c in dup.values() if c > 1)} byte-identical duplicates) "
          f"in {time.perf_counter() - started:.1f}s")
    trial = [r for r in rows if r["png"] in by_png]
    print("categories:", dict(Counter(r["category"] for r in trial)))
    print("roles:     ", dict(Counter(r["role"] for r in trial)))
    print("with diag: ", sum(1 for r in trial if r.get("has_diag")), "| with CSV row:", sum(1 for r in trial if r.get("has_csv_row")),
          "| reviewed:", sum(1 for r in trial if r.get("reviewed")))


if __name__ == "__main__":
    main()
