"""Evaluate YOLO11n + temporal locality hysteresis tracker on the exact blind comparison splits."""
from __future__ import annotations

import argparse
import json
import math
import sys
import time
from collections import Counter
from dataclasses import dataclass
from pathlib import Path

import numpy as np
import torch  # Load CUDA 12.8 runtime DLLs before onnxruntime-gpu
import onnxruntime as ort
from PIL import Image

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools" / "hud_detector"))
from compare import classify, counts, frame_list, group, weighted_f1  # noqa: E402
from data import CUES, HEIGHT, WIDTH, read_image, read_labels  # noqa: E402

INPUT_W, INPUT_H = 960, 544
LETTERBOX_H = 540  # 1920x1080 scaled to width 960 is exactly 960x540, padded +2 top / +2 bottom -> 544.
PAD_Y = (INPUT_H - LETTERBOX_H) // 2


@dataclass
class Detection:
    x: float
    y: float
    cue: str
    conf: float
    size: float


@dataclass
class TrackState:
    x: float
    y: float
    vx: float
    vy: float
    cue: str
    size: float
    last_t: float
    hits: int


class TemporalLocalityTracker:
    """
    Python mirror of StarCitizen.Crewmate.Core.TargetTrackFilter:
    - Motion-predicted locality (alpha-beta filter) with uncertainty growth over dt
    - Nearest-to-predicted disambiguation among multiple YOLO candidates
    - Dual-threshold confidence hysteresis: lower bar inside expected locality (partial occlusion),
      higher bar + 2-frame confirmation outside locality (rejects spurious flashes/tracers)
    """

    def __init__(self, acquire_th: dict[str, float], continue_th: dict[str, float]) -> None:
        self.acquire_th = acquire_th
        self.continue_th = continue_th
        self.confirmed: TrackState | None = None
        self.tentative: TrackState | None = None

    def reset(self) -> None:
        self.confirmed = None
        self.tentative = None

    def _locality(self, track: TrackState, dt: float) -> tuple[float, float, float]:
        decay = math.exp(-3.5 * dt) if dt > 0 else 1.0
        eff_dt = (1.0 - decay) / 3.5 if dt > 0 else 0.0
        px = track.x + track.vx * eff_dt
        py = track.y + track.vy * eff_dt
        speed = math.hypot(track.vx, track.vy)
        if track.cue == "arrow":
            radius = min(140.0, 36.0 + 260.0 * dt + 0.35 * speed * dt)
        else:
            radius = min(220.0, 48.0 + 420.0 * dt + 0.35 * speed * dt)
        return px, py, radius

    def update(self, detections: list[Detection], t_sec: float, adjacent: bool) -> dict[str, tuple[float, float] | None]:
        if not adjacent:
            self.reset()

        if self.confirmed and (t_sec - self.confirmed.last_t) > 0.25:
            self.confirmed = None
        if self.tentative and (t_sec - self.tentative.last_t) > 0.16:
            self.tentative = None

        # Suppress arrows when a strong bracket detection is already present on screen.
        strong_brackets = [d for d in detections if d.cue == "brackets" and d.conf >= self.acquire_th["brackets"]]
        pool = [d for d in detections if not (d.cue == "arrow" and strong_brackets)]

        # 1. If we have an active confirmed track, search inside its motion-predicted locality at the LOWER continue threshold.
        if self.confirmed is not None:
            dt = max(0.0, t_sec - self.confirmed.last_t)
            px, py, radius = self._locality(self.confirmed, dt)
            best = None
            best_cost = float("inf")
            for d in pool:
                if d.cue != self.confirmed.cue:
                    continue
                if d.conf < self.continue_th[d.cue]:
                    continue
                dist = math.hypot(d.x - px, d.y - py)
                if dist > radius:
                    continue
                cost = dist / max(1.0, radius) - 0.20 * d.conf
                if cost < best_cost:
                    best_cost = cost
                    best = d
            if best is not None:
                if dt > 0.002:
                    rx, ry = best.x - (self.confirmed.x + self.confirmed.vx * dt), best.y - (self.confirmed.y + self.confirmed.vy * dt)
                    self.confirmed.x = self.confirmed.x + self.confirmed.vx * dt + 0.65 * rx
                    self.confirmed.y = self.confirmed.y + self.confirmed.vy * dt + 0.65 * ry
                    self.confirmed.vx = max(-1800.0, min(1800.0, self.confirmed.vx + (0.30 / dt) * rx))
                    self.confirmed.vy = max(-1800.0, min(1800.0, self.confirmed.vy + (0.30 / dt) * ry))
                else:
                    self.confirmed.x, self.confirmed.y = best.x, best.y
                self.confirmed.size = best.size
                self.confirmed.last_t = t_sec
                self.confirmed.hits += 1
                self.tentative = None
                return {"arrow": (best.x, best.y) if best.cue == "arrow" else None,
                        "brackets": (best.x, best.y) if best.cue == "brackets" else None}

            # Arrow -> strong bracket transition
            if self.confirmed.cue == "arrow" and strong_brackets:
                b = max(strong_brackets, key=lambda d: d.conf)
                self.confirmed = TrackState(b.x, b.y, 0.0, 0.0, "brackets", b.size, t_sec, 2)
                self.tentative = None
                return {"arrow": None, "brackets": (b.x, b.y)}

        # 2. Outside confirmed locality (or cold start): require higher acquisition threshold + 2-frame agreement
        #    (unless cold-start frame has very high-confidence brackets; configurable via single-frame vs temporal).
        acq_candidates = [d for d in pool if d.conf >= self.acquire_th[d.cue]]
        if self.tentative is not None:
            dt = t_sec - self.tentative.last_t
            if 0 < dt <= 0.16:
                confirm_r = 36.0 if self.tentative.cue == "arrow" else 48.0
                # Frame 1 already cleared acquire_th; allow frame 2 to corroborate down to continue_th inside tight locality.
                matches = [d for d in pool if d.cue == self.tentative.cue and
                           d.conf >= self.continue_th[d.cue] and
                           math.hypot(d.x - self.tentative.x, d.y - self.tentative.y) <= confirm_r]
                if matches:
                    hit = min(matches, key=lambda d: math.hypot(d.x - self.tentative.x, d.y - self.tentative.y))
                    vx = max(-1800.0, min(1800.0, (hit.x - self.tentative.x) / dt)) * 0.5
                    vy = max(-1800.0, min(1800.0, (hit.y - self.tentative.y) / dt)) * 0.5
                    self.confirmed = TrackState(hit.x, hit.y, vx, vy, hit.cue, hit.size, t_sec, 2)
                    self.tentative = None
                    return {"arrow": (hit.x, hit.y) if hit.cue == "arrow" else None,
                            "brackets": (hit.x, hit.y) if hit.cue == "brackets" else None}

        if not acq_candidates:
            return {"arrow": None, "brackets": None}

        # Prefer brackets over arrow when seeding tentative
        top = max(acq_candidates, key=lambda d: (1 if d.cue == "brackets" else 0, d.conf))
        self.tentative = TrackState(top.x, top.y, 0.0, 0.0, top.cue, top.size, t_sec, 1)
        return {"arrow": None, "brackets": None}


def run_onnx_on_frames(onnx_path: Path, archive: Path, frames: list[dict], conf_floor: float = 0.05) -> tuple[dict, dict]:
    providers = ["CUDAExecutionProvider", "CPUExecutionProvider"] if "CUDAExecutionProvider" in ort.get_available_providers() else ["CPUExecutionProvider"]
    session = ort.InferenceSession(str(onnx_path), providers=providers)
    in_name = session.get_inputs()[0].name
    print("ONNX providers:", session.get_providers(), flush=True)

    # Warmup
    dummy = np.zeros((1, 3, INPUT_H, INPUT_W), dtype=np.float32)
    for _ in range(5):
        session.run(None, {in_name: dummy})

    dets_by_key: dict[tuple[str, int], list[Detection]] = {}
    times_ms = []
    infer_ms = []
    scale = WIDTH / INPUT_W  # Exact 2.0x for 1920 -> 960, matching Ultralytics letterbox.
    canvas = np.full((INPUT_H, INPUT_W, 3), 114, dtype=np.uint8)

    for row in frames:
        img = read_image(archive, row)
        t0 = time.perf_counter_ns()
        resized = np.asarray(img.resize((INPUT_W, LETTERBOX_H), Image.Resampling.BILINEAR))
        canvas[PAD_Y : PAD_Y + LETTERBOX_H, :, :] = resized
        arr = canvas.astype(np.float32).transpose(2, 0, 1)[None] * (1.0 / 255.0)
        ti0 = time.perf_counter_ns()
        raw = session.run(None, {in_name: arr})[0][0]  # (4 + num_classes, N)
        ti1 = time.perf_counter_ns()
        infer_ms.append((ti1 - ti0) / 1e6)
        # Transpose to (N, 4 + num_classes)
        preds = raw.T
        scores = preds[:, 4:]
        cls_ids = scores.argmax(axis=1)
        confs = scores[np.arange(len(preds)), cls_ids]
        keep = confs >= conf_floor
        preds, cls_ids, confs = preds[keep], cls_ids[keep], confs[keep]

        # Simple per-class NMS
        frame_dets: list[Detection] = []
        for cls_id, cue in enumerate(CUES):
            mask = cls_ids == cls_id
            if not np.any(mask):
                continue
            p = preds[mask]
            c = confs[mask]
            order = np.argsort(-c)
            kept = 0
            for idx in order:
                cx, cy, w, h = p[idx, :4]
                nx, ny = float(cx * scale), float((cy - PAD_Y) * scale)
                # Enforce physical arrow orbit annulus (covers both standard 117-145 and enlarged 187-232)
                if cue == "arrow":
                    rad = math.hypot(nx - WIDTH / 2, ny - HEIGHT / 2)
                    if not (96.0 <= rad <= 255.0):
                        continue
                # Suppress duplicate detections within 28 px
                if any(math.hypot(nx - d.x, ny - d.y) < 28.0 for d in frame_dets if d.cue == cue):
                    continue
                frame_dets.append(Detection(nx, ny, cue, float(c[idx]), float(max(w * scale, h * scale))))
                kept += 1
                if kept >= 8:
                    break
        elapsed_ms = (time.perf_counter_ns() - t0) / 1e6
        times_ms.append(elapsed_ms)
        dets_by_key[(row["path"], row["frame"])] = frame_dets

    timing = {
        "provider": session.get_providers()[0],
        "frames": len(times_ms),
        "gpu_infer_p50_ms": round(float(np.percentile(infer_ms, 50)), 2),
        "gpu_infer_p95_ms": round(float(np.percentile(infer_ms, 95)), 2),
        "total_with_cpu_resize_p50_ms": round(float(np.percentile(times_ms, 50)), 2),
        "total_with_cpu_resize_p95_ms": round(float(np.percentile(times_ms, 95)), 2),
    }
    return dets_by_key, timing


def evaluate_raw(dets_by_key: dict, labels: list[dict], thresholds: dict[str, float]) -> dict:
    by_cue = {cue: [] for cue in CUES}
    for row in labels:
        dets = [d for d in dets_by_key[(row["path"], row["frame"])] if d.cue == row["cue"] and d.conf >= thresholds[row["cue"]]]
        # Suppress arrow when brackets above threshold exist
        if row["cue"] == "arrow":
            has_brk = any(d.cue == "brackets" and d.conf >= thresholds["brackets"] for d in dets_by_key[(row["path"], row["frame"])])
            if has_brk:
                dets = []
        pt = (max(dets, key=lambda d: d.conf).x, max(dets, key=lambda d: d.conf).y) if dets else None
        by_cue[row["cue"]].append(classify(row, pt))
    return {cue: counts(by_cue[cue]) for cue in CUES}


def evaluate_temporal(frames: list[dict], dets_by_key: dict, labels: list[dict],
                      acquire_th: dict[str, float], continue_th: dict[str, float]) -> dict:
    tracker = TemporalLocalityTracker(acquire_th, continue_th)
    prev_run = None
    prev_frame = 0
    prev_t = 0.0
    decisions = {}
    adj_map = {}

    for row in frames:
        run = row["run"]
        t_sec = row["elapsed_ms"] / 1000.0 if row["elapsed_ms"] > 0 else row["frame"] / 30.0
        adjacent = (prev_run == run and row["frame"] == prev_frame + 1 and 0 < (t_sec - prev_t) <= 0.16)
        decisions[(row["path"], row["frame"])] = tracker.update(dets_by_key[(row["path"], row["frame"])], t_sec, adjacent)
        adj_map[(row["path"], row["frame"])] = adjacent
        prev_run, prev_frame, prev_t = run, row["frame"], t_sec

    def summarize(subset: list[dict]) -> dict:
        by_cue = {cue: [] for cue in CUES}
        for r in subset:
            pt = decisions[(r["path"], r["frame"])][r["cue"]]
            by_cue[r["cue"]].append(classify(r, pt))
        return {cue: counts(by_cue[cue]) for cue in CUES}

    return {
        "overall": summarize(labels),
        "after_adjacent_frame": summarize([r for r in labels if adj_map[(r["path"], r["frame"])]]),
        "cold_start": summarize([r for r in labels if not adj_map[(r["path"], r["frame"])]]),
    }


def calibrate(dets_by_key: dict, frames: list[dict], val_labels: list[dict]) -> tuple[dict[str, float], dict[str, float]]:
    # 1. Calibrate single-frame / acquisition thresholds by weighted run-level F1 on validation runs only.
    acquire_th = {}
    for cue in CUES:
        rows = [r for r in val_labels if r["cue"] == cue]
        best_t, best_f1 = 0.35, -1.0
        for i in range(10, 86, 2):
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

    # 2. Calibrate continuation threshold (inside motion-predicted locality) <= acquire_th.
    continue_th = {cue: round(max(0.08, acquire_th[cue] * 0.40), 2) for cue in CUES}
    return acquire_th, continue_th


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=ROOT / "captures")
    parser.add_argument("--onnx", type=Path, default=ROOT / "captures/hud-detector/yolo/hud-yolo11n.onnx")
    args = parser.parse_args()

    comp = args.archive / "hud-detector" / "comparison"
    dev_labels = read_labels(args.archive, comp / "development-labels.csv")
    val_labels = [r for r in dev_labels if r["split"] == "validation"]
    seq_labels = [r for r in dev_labels if r["split"] == "sequence"]
    test_labels = [r for r in read_labels(args.archive, comp / "final-labels.csv") if r["split"] == "test"]

    val_frames = list(frame_list(args.archive, val_labels))
    val_dets, val_timing = run_onnx_on_frames(args.onnx, args.archive, val_frames)
    acquire_th, continue_th = calibrate(val_dets, val_frames, val_labels)
    print(f"Calibrated on validation: acquire={acquire_th}, continue={continue_th}", flush=True)

    test_frames = list(frame_list(args.archive, test_labels))
    test_dets, test_timing = run_onnx_on_frames(args.onnx, args.archive, test_frames)
    raw_test = evaluate_raw(test_dets, test_labels, acquire_th)
    temp_test = evaluate_temporal(test_frames, test_dets, test_labels, acquire_th, continue_th)

    seq_frames = list(frame_list(args.archive, seq_labels))
    seq_dets, _ = run_onnx_on_frames(args.onnx, args.archive, seq_frames)
    raw_seq = evaluate_raw(seq_dets, seq_labels, acquire_th)
    temp_seq = evaluate_temporal(seq_frames, seq_dets, seq_labels, acquire_th, continue_th)

    report = {
        "onnx": str(args.onnx),
        "onnx_bytes": args.onnx.stat().st_size,
        "acquire_thresholds": acquire_th,
        "continue_thresholds": continue_th,
        "timing_val": val_timing,
        "timing_test": test_timing,
        "validation_raw": evaluate_raw(val_dets, val_labels, acquire_th),
        "test_raw": raw_test,
        "test_temporal_locality": temp_test,
        "sequence_raw": raw_seq,
        "sequence_temporal_locality": temp_seq,
    }
    out_json = args.onnx.parent / "yolo-comparison-results.json"
    out_json.write_text(json.dumps(report, indent=2) + "\n")
    print(json.dumps(report, indent=2), flush=True)


if __name__ == "__main__":
    main()
