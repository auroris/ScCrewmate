"""Evaluate native 1:1 512x512 YOLO11n with dynamic moving-locality cropping and full-screen tile sweep."""
from __future__ import annotations

import argparse
import json
import math
import sys
import time
from pathlib import Path

import numpy as np
import torch  # Load CUDA 12.8 runtime DLLs before onnxruntime-gpu
import onnxruntime as ort

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools" / "hud_detector"))
sys.path.insert(0, str(ROOT / "tools" / "hud_detector" / "yolo"))
from compare import classify, counts, frame_list, weighted_f1  # noqa: E402
from data import CUES, HEIGHT, WIDTH, read_image, read_labels  # noqa: E402
from evaluate_yolo import Detection, TemporalLocalityTracker  # noqa: E402

CROP = 512

# 8 overlapping 512x512 native 1:1 tiles covering 100% of 1920x1080 (zero blind spots, zero center lock-in!).
# Columns: 0, 470, 940, 1408 (42 px overlap) | Rows: 0, 568 (wait: 512+512=1024 < 1080! Use 3 rows: 0, 284, 568 for generous overlap!)
# Wait: 4x3 = 12 tiles covers every pixel including seam centers; for active gameplay, a 3x2 + center = 7-tile or 4x3 = 12-tile sweep!
# Let's use 4x3 = 12 tiles with >= 42 px horizontal and >= 228 px vertical overlap so NO bracket or arrow can ever be clipped!
TILE_XS = (0, 469, 938, 1408)
TILE_YS = (0, 284, 568)
FULL_TILES = [(x, y) for y in TILE_YS for x in TILE_XS]  # 12 tiles covering all 1920x1080 at native 1:1


class NativeCropRunner:
    def __init__(self, onnx_path: Path, conf_floor: float = 0.05) -> None:
        providers = ["CUDAExecutionProvider", "CPUExecutionProvider"] if "CUDAExecutionProvider" in ort.get_available_providers() else ["CPUExecutionProvider"]
        self.session = ort.InferenceSession(str(onnx_path), providers=providers)
        self.in_name = self.session.get_inputs()[0].name
        # A model converted by uint8_input.py scales bytes itself; an Ultralytics export takes float32 in 0..1.
        self.byte_input = self.session.get_inputs()[0].type == "tensor(uint8)"
        self.in_dtype = np.uint8 if self.byte_input else np.float32
        self.conf_floor = conf_floor
        self.provider = self.session.get_providers()[0]
        # Warm up both batch=1 (moving locality crop) and batch=12 (full-screen cold-start sweep)
        for bs in (1, len(FULL_TILES)):
            dummy = np.zeros((bs, 3, CROP, CROP), dtype=self.in_dtype)
            for _ in range(3):
                self.session.run(None, {self.in_name: dummy})

    def run_crops(self, rgb: np.ndarray, origins: list[tuple[int, int]]) -> tuple[list[Detection], float]:
        """Run one batched CUDA inference across 1 or more native 1:1 512x512 crops (no resizing!)."""
        t0 = time.perf_counter_ns()
        batch = np.empty((len(origins), 3, CROP, CROP), dtype=self.in_dtype)
        for i, (left, top) in enumerate(origins):
            batch[i] = rgb[top : top + CROP, left : left + CROP].transpose(2, 0, 1)
        if not self.byte_input:
            batch *= np.float32(1.0) / np.float32(255.0)
        outputs = self.session.run(None, {self.in_name: batch})[0]  # (B, 6, N)

        raw_dets: list[Detection] = []
        for i, (left, top) in enumerate(origins):
            preds = outputs[i].T
            scores = preds[:, 4:]
            cls_ids = scores.argmax(axis=1)
            confs = scores[np.arange(len(preds)), cls_ids]
            keep = confs >= self.conf_floor
            preds, cls_ids, confs = preds[keep], cls_ids[keep], confs[keep]
            for idx in range(len(confs)):
                cx, cy, w, h = preds[idx, :4]
                # Reject detections clipped right on the outer 6 px edge of an internal tile (covered cleanly by adjacent overlapping tile)
                if len(origins) > 1 and (cx < 6 or cx > CROP - 6 or cy < 6 or cy > CROP - 6):
                    continue
                gx, gy = float(left + cx), float(top + cy)
                cue = CUES[int(cls_ids[idx])]
                if cue == "arrow":
                    rad = math.hypot(gx - WIDTH / 2, gy - HEIGHT / 2)
                    if not (96.0 <= rad <= 255.0):
                        continue
                raw_dets.append(Detection(gx, gy, cue, float(confs[idx]), float(max(w, h))))

        # Per-class distance NMS across merged tiles
        merged: list[Detection] = []
        raw_dets.sort(key=lambda d: -d.conf)
        for d in raw_dets:
            if any(d.cue == m.cue and math.hypot(d.x - m.x, d.y - m.y) < 30.0 for m in merged):
                continue
            merged.append(d)

        elapsed_ms = (time.perf_counter_ns() - t0) / 1e6
        return merged, elapsed_ms

    def run_moving_crop(self, rgb: np.ndarray, center_x: float, center_y: float) -> tuple[list[Detection], float]:
        left = int(np.clip(round(center_x) - CROP // 2, 0, WIDTH - CROP))
        top = int(np.clip(round(center_y) - CROP // 2, 0, HEIGHT - CROP))
        return self.run_crops(rgb, [(left, top)])

    def run_full_screen(self, rgb: np.ndarray) -> tuple[list[Detection], float]:
        return self.run_crops(rgb, FULL_TILES)


def evaluate_raw_fullscreen(dets_by_key: dict, labels: list[dict], thresholds: dict[str, float]) -> dict:
    by_cue = {cue: [] for cue in CUES}
    for row in labels:
        dets = [d for d in dets_by_key[(row["path"], row["frame"])] if d.cue == row["cue"] and d.conf >= thresholds[row["cue"]]]
        if row["cue"] == "arrow":
            has_brk = any(d.cue == "brackets" and d.conf >= thresholds["brackets"] for d in dets_by_key[(row["path"], row["frame"])])
            if has_brk:
                dets = []
        pt = (max(dets, key=lambda d: d.conf).x, max(dets, key=lambda d: d.conf).y) if dets else None
        by_cue[row["cue"]].append(classify(row, pt))
    return {cue: counts(by_cue[cue]) for cue in CUES}


def calibrate(dets_by_key: dict, val_labels: list[dict]) -> tuple[dict[str, float], dict[str, float]]:
    acquire_th = {}
    for cue in CUES:
        rows = [r for r in val_labels if r["cue"] == cue]
        best_t, best_f1 = 0.35, -1.0
        for i in range(10, 90, 2):
            t = i / 100.0
            outcomes = []
            for r in rows:
                dets = [d for d in dets_by_key[(r["path"], r["frame"])] if d.cue == cue and d.conf >= t]
                pt = (max(dets, key=lambda d: d.conf).x, max(dets, key=lambda d: d.conf).y) if dets else None
                outcomes.append(classify(r, pt))
            f1 = weighted_f1(rows, outcomes)
            if f1 > best_f1:
                best_f1, best_t = f1, t
        acquire_th[cue] = round(best_t, 2)
    continue_th = {cue: round(max(0.08, acquire_th[cue] * 0.40), 2) for cue in CUES}
    return acquire_th, continue_th


def run_dynamic_tracking_sequence(
    runner: NativeCropRunner,
    archive: Path,
    frames: list[dict],
    labels: list[dict],
    acquire_th: dict[str, float],
    continue_th: dict[str, float],
) -> tuple[dict, dict]:
    """
    True dynamic moving-crop simulation:
    - When tracking a confirmed/tentative target: runs ONE single 512x512 native crop centered on its
      motion-predicted locality (predX, predY) — works anywhere on the 1920x1080 screen!
    - Only falls back to the full-screen 12-tile sweep on cold start or if the moving crop misses!
    """
    tracker = TemporalLocalityTracker(acquire_th, continue_th)
    prev_run, prev_f, prev_t = None, 0, 0.0
    decisions = {}
    adj_map = {}
    single_crop_ms = []
    sweep_ms = []
    single_crop_hits = 0

    for row in frames:
        key = (row["path"], row["frame"])
        t_sec = row["elapsed_ms"] / 1000.0 if row["elapsed_ms"] > 0 else row["frame"] / 30.0
        adjacent = (prev_run == row["run"] and row["frame"] == prev_f + 1 and 0 < (t_sec - prev_t) <= 0.16)
        if not adjacent:
            tracker.reset()

        rgb = np.asarray(read_image(archive, row))
        used_single = False
        anchor = tracker.confirmed or tracker.tentative
        if anchor is not None and (t_sec - anchor.last_t) <= 0.25:
            dt = max(0.0, t_sec - anchor.last_t)
            px, py, _ = tracker._locality(anchor, dt)
            dets, ms = runner.run_moving_crop(rgb, px, py)
            single_crop_ms.append(ms)
            out = tracker.update(dets, t_sec, adjacent)
            if out["arrow"] is not None or out["brackets"] is not None:
                used_single = True
                single_crop_hits += 1
            else:
                # Moving crop missed -> fall back to full-screen native tile sweep to reacquire anywhere on screen.
                dets, sms = runner.run_full_screen(rgb)
                sweep_ms.append(sms)
                out = tracker.update(dets, t_sec, adjacent)
        else:
            dets, sms = runner.run_full_screen(rgb)
            sweep_ms.append(sms)
            out = tracker.update(dets, t_sec, adjacent)

        decisions[key] = out
        adj_map[key] = adjacent
        prev_run, prev_f, prev_t = row["run"], row["frame"], t_sec

    def summarize(subset: list[dict]) -> dict:
        by_cue = {cue: [] for cue in CUES}
        for r in subset:
            pt = decisions[(r["path"], r["frame"])][r["cue"]]
            by_cue[r["cue"]].append(classify(r, pt))
        return {cue: counts(by_cue[cue]) for cue in CUES}

    timing = {
        "provider": runner.provider,
        "single_moving_crop_calls": len(single_crop_ms),
        "single_moving_crop_hits": single_crop_hits,
        "single_crop_p50_ms": round(float(np.percentile(single_crop_ms, 50)), 2) if single_crop_ms else None,
        "single_crop_p95_ms": round(float(np.percentile(single_crop_ms, 95)), 2) if single_crop_ms else None,
        "full_screen_sweep_calls": len(sweep_ms),
        "full_screen_sweep_p50_ms": round(float(np.percentile(sweep_ms, 50)), 2) if sweep_ms else None,
    }
    metrics = {
        "overall": summarize(labels),
        "after_adjacent_frame": summarize([r for r in labels if adj_map[(r["path"], r["frame"])]]),
        "cold_start": summarize([r for r in labels if not adj_map[(r["path"], r["frame"])]]),
    }
    return metrics, timing


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=ROOT / "captures")
    parser.add_argument("--onnx", type=Path, default=ROOT / "captures/hud-detector/yolo_crop512/hud-yolo11n-crop512.onnx")
    args = parser.parse_args()

    comp = args.archive / "hud-detector" / "comparison"
    dev_labels = read_labels(args.archive, comp / "development-labels.csv")
    val_labels = [r for r in dev_labels if r["split"] == "validation"]
    seq_labels = [r for r in dev_labels if r["split"] == "sequence"]
    test_labels = [r for r in read_labels(args.archive, comp / "final-labels.csv") if r["split"] == "test"]

    runner = NativeCropRunner(args.onnx)
    print("ONNX provider:", runner.provider, flush=True)

    # Full-screen native tile sweep on validation to calibrate thresholds cleanly.
    val_frames = list(frame_list(args.archive, val_labels))
    val_dets = {}
    for row in val_frames:
        rgb = np.asarray(read_image(args.archive, row))
        val_dets[(row["path"], row["frame"])], _ = runner.run_full_screen(rgb)
    acquire_th, continue_th = calibrate(val_dets, val_labels)
    print(f"Calibrated on validation: acquire={acquire_th}, continue={continue_th}", flush=True)

    # Full-screen raw evaluation on blind test & continuous sequence
    test_frames = list(frame_list(args.archive, test_labels))
    test_dets = {}
    for row in test_frames:
        rgb = np.asarray(read_image(args.archive, row))
        test_dets[(row["path"], row["frame"])], _ = runner.run_full_screen(rgb)
    raw_test = evaluate_raw_fullscreen(test_dets, test_labels, acquire_th)

    # Dynamic moving-crop + temporal locality hysteresis evaluation on blind test & continuous sequence
    dyn_test, test_timing = run_dynamic_tracking_sequence(runner, args.archive, test_frames, test_labels, acquire_th, continue_th)

    seq_frames = list(frame_list(args.archive, seq_labels))
    seq_dets = {}
    for row in seq_frames:
        rgb = np.asarray(read_image(args.archive, row))
        seq_dets[(row["path"], row["frame"])], _ = runner.run_full_screen(rgb)
    raw_seq = evaluate_raw_fullscreen(seq_dets, seq_labels, acquire_th)
    dyn_seq, seq_timing = run_dynamic_tracking_sequence(runner, args.archive, seq_frames, seq_labels, acquire_th, continue_th)

    report = {
        "onnx": str(args.onnx),
        "onnx_bytes": args.onnx.stat().st_size,
        "acquire_thresholds": acquire_th,
        "continue_thresholds": continue_th,
        "validation_raw_fullscreen": evaluate_raw_fullscreen(val_dets, val_labels, acquire_th),
        "test_raw_fullscreen": raw_test,
        "test_dynamic_moving_crop": dyn_test,
        "test_timing": test_timing,
        "sequence_raw_fullscreen": raw_seq,
        "sequence_dynamic_moving_crop": dyn_seq,
        "sequence_timing": seq_timing,
    }
    out_json = args.onnx.parent / "native-crop512-results.json"
    out_json.write_text(json.dumps(report, indent=2) + "\n")
    print(json.dumps(report, indent=2), flush=True)


if __name__ == "__main__":
    main()
