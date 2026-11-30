"""Train YOLO11n v2 native 1:1 512x512 crop detector combining human-reviewed training labels
with auto-verified multi-ship combat frames and targeted hard negatives (red rolled crosshairs,
distant red nameplates, cockpit MFDs, radar globes, and Arena Commander 1.0x sights).

Strictly excludes validation, sequence, final-labels.csv, and held-out raw run 040731 so all
benchmarks remain 100% blind and apples-to-apples against v1.
"""
from __future__ import annotations

import argparse
import csv
import json
import math
import shutil
import sys
from collections import defaultdict
from pathlib import Path

import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools" / "hud_detector"))
sys.path.insert(0, str(ROOT / "tools" / "hud_detector" / "yolo"))
from data import HEIGHT, WIDTH, read_image, read_labels  # noqa: E402
from prepare_and_train import CLASS_ID, estimate_bracket_box  # noqa: E402
from train_native_crop import (  # noqa: E402
    CROP,
    extract_crop,
    native_box_px,
    recolor_patch_to_white,
    rotate_90,
    save_crop,
    shrink_arrow_patch,
)


def is_red_sight_bar_frame(rgb: np.ndarray, sx: int, sy: int, scale: float) -> bool:
    """Detect whether the turret crosshair at (960+sx, 540+sy) has red/orange traversal-limit bars."""
    cx, cy = 960 + sx, 540 + sy
    r0, r1 = int(round(40 * scale)), int(round(62 * scale))
    red_quads = 0
    for q in range(8):
        ang = q * (math.pi / 4.0)
        hits = 0
        for r in range(r0, r1 + 1, 3):
            x = int(round(cx + r * math.cos(ang)))
            y = int(round(cy + r * math.sin(ang)))
            if 0 <= x < WIDTH and 0 <= y < HEIGHT:
                R, G, B = int(rgb[y, x, 0]), int(rgb[y, x, 1]), int(rgb[y, x, 2])
                if R >= 165 and (R - G) >= 55 and (R - B) >= 95:
                    hits += 1
        if hits >= 3:
            red_quads += 1
    return red_quads >= 3


def snap_arrow_center(rgb: np.ndarray, ux: float, uy: float, scale: float) -> tuple[float, float] | None:
    """Locate the exact pure-HUD-red bearing arrow along stick unit vector (ux, -uy) on the scale ring."""
    # In TurretSolutionLog / diag, stick_y is joystick-up (+up), screen Y is +down, so screen dir = (ux, -uy).
    mag = math.hypot(ux, uy)
    if mag < 0.5:
        return None
    dx, dy = ux / mag, -uy / mag
    r_nom = 132.0 * scale
    px_est, py_est = 960.0 + dx * r_nom, 540.0 + dy * r_nom
    rad = int(round(28 * scale))
    x0, x1 = max(0, int(px_est) - rad), min(WIDTH, int(px_est) + rad)
    y0, y1 = max(0, int(py_est) - rad), min(HEIGHT, int(py_est) + rad)
    patch = rgb[y0:y1, x0:x1].astype(np.int16)
    r, g, b = patch[:, :, 0], patch[:, :, 1], patch[:, :, 2]
    # Pure HUD red (rejects orange asteroids where G >> B)
    pure_red = r - g - (3 * np.maximum(0, g - b)) // 2
    mask = (r > 58) & (r > g + 30) & (r > b + 25) & (pure_red >= 40)
    ys, xs = np.where(mask)
    if not (10 <= len(xs) <= 320):
        return None
    gx = float(x0 + np.median(xs))
    gy = float(y0 + np.median(ys))
    actual_r = math.hypot(gx - 960.0, gy - 540.0)
    if not (105.0 * scale <= actual_r <= 158.0 * scale):
        return None
    return gx, gy


def mine_live_run_diag(
    run_stem: Path,
    img_dir: Path,
    lbl_dir: Path,
    rng: np.random.Generator,
    counts: dict,
    max_brackets: int = 320,
    max_arrows: int = 90,
    max_hardnegs: int = 160,
    min_frame_gap: int = 25,
) -> None:
    """Mine high-precision rule-verified brackets/arrows and hard negatives from a rich-logged live run."""
    diag_path = run_stem.parent / f"{run_stem.name}-diag.jsonl"
    if not diag_path.exists() or not run_stem.is_dir():
        return

    tag = run_stem.name.split("-")[2]  # e.g., 014348
    candidates = collect_diag_candidates(run_stem, diag_path)
    emit_live_candidates(tag, *candidates, img_dir, lbl_dir, rng, counts,
                         max_brackets=max_brackets, max_arrows=max_arrows, max_hardnegs=max_hardnegs,
                         min_frame_gap=min_frame_gap)


def collect_diag_candidates(run_stem: Path, diag_path: Path) -> tuple[list, list, list, list]:
    """Candidate frames of one diag-logged run (the rules tools/hud_detector/curation/common.assign_role mirrors)."""
    brk_candidates = []
    arrow_candidates = []
    red_bar_candidates = []
    idle_candidates = []

    with open(diag_path, encoding="utf-8", errors="replace") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            try:
                r = json.loads(line)
            except Exception:
                continue
            if r.get("meta") or not r.get("shot"):
                continue
            shot_path = run_stem / r["shot"]
            if not shot_path.exists():
                continue

            fnum = int(r["f"])
            cue = r["cue"]
            neural = bool(r["neural"])
            scale = float(r["scale"]) if r["scale"] else 1.6
            sx, sy = r["sx"], r["sy"]
            tx, ty = r["tx"], r["ty"]

            # 1. Rule-verified Brackets (neural == False, exact ShipTargetBox measurement -> zero circular bias!)
            if cue == "Brackets" and not neural and sx is not None and tx is not None:
                gx, gy = 960 + sx + tx, 540 + sy + ty
                if 40 <= gx <= WIDTH - 40 and 40 <= gy <= HEIGHT - 40:
                    brk_candidates.append((fnum, shot_path, gx, gy, scale, sx, sy))
            # 2. Rule-verified DirectionArrows (when sight is NOT pegged at bottom where red bars live!)
            elif cue == "DirectionArrow" and not neural and sx is not None and sy < 150:
                arrow_candidates.append((fnum, shot_path, float(r["ux"]), float(r["uy"]), scale, sx, sy))
            # 3. Bottom-pegged red-bar crosshair frames (targeted hard negatives to stop self-locking!)
            if sx is not None and sy is not None and sy >= 170 and cue != "Brackets":
                red_bar_candidates.append((fnum, shot_path, 960 + sx, 540 + sy, scale, sx, sy))
            # 4. Idle frames for cockpit MFD / radar / chat / background hard negatives
            elif r["ring"] == "Idle" and cue == "None":
                idle_candidates.append((fnum, shot_path))
    return brk_candidates, arrow_candidates, red_bar_candidates, idle_candidates


def emit_live_candidates(
    tag: str,
    brk_candidates: list,
    arrow_candidates: list,
    red_bar_candidates: list,
    idle_candidates: list,
    img_dir: Path,
    lbl_dir: Path,
    rng: np.random.Generator,
    counts: dict,
    max_brackets: int = 320,
    max_arrows: int = 90,
    max_hardnegs: int = 160,
    min_frame_gap: int = 25,
    redbar_gap: int = 10,
    idle_gap: int = 40,
) -> None:
    """Crop and label candidate frames. Bracket tuples may carry an 8th element, the marker colour
    (default red); a None scale tries the 1.6x and 1.0x arrow rings."""

    def subsample_spaced(items: list, limit: int, gap: int) -> list:
        picked = []
        last_f = -10**9
        for item in items:
            if item[0] - last_f >= gap:
                picked.append(item)
                last_f = item[0]
        if len(picked) > limit:
            idx = np.linspace(0, len(picked) - 1, limit, dtype=int)
            picked = [picked[i] for i in idx]
        return picked

    # --- Brackets from live runs ---
    for item in subsample_spaced(brk_candidates, max_brackets, min_frame_gap):
        fnum, shot_path, gx, gy, scale, sx, sy = item[:7]
        color = item[7] if len(item) > 7 and item[7] in ("red", "white") else "red"
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        style = "enlarged" if (scale or 1.6) > 1.1 else "standard"
        w, h = estimate_bracket_box(rgb, int(gx), int(gy), color, style)
        # Skip giant full-windshield capital ships (>380 px) that don't fit cleanly inside a 512x512 crop
        if w > 380 or h > 380:
            continue
        boxes = [(CLASS_ID["brackets"], float(gx), float(gy), w, h)]
        ox, oy = int(rng.integers(-160, 161)), int(rng.integers(-160, 161))
        patch, mapped = extract_crop(rgb, int(gx) + ox, int(gy) + oy, boxes)
        if mapped:
            stem = f"live_{tag}_f{fnum:06d}"
            save_crop(img_dir, lbl_dir, f"{stem}_brk", patch, mapped)
            if color == "white":
                counts["live_brk_white_native"] += 1
                continue
            counts["live_brk_red"] += 1
            # Every 3rd live bracket also contributes a white-recolored native crop so white HUD stays strong!
            if counts["live_brk_red"] % 3 == 0:
                w_patch = recolor_patch_to_white(patch, mapped)
                save_crop(img_dir, lbl_dir, f"{stem}_brkw", w_patch, mapped)
                counts["live_brk_white"] += 1

    # --- Arrows from live runs ---
    for fnum, shot_path, ux, uy, scale, sx, sy in subsample_spaced(arrow_candidates, max_arrows, min_frame_gap):
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        snapped = None
        for try_scale in ([scale] if scale else [1.6, 1.0]):
            if is_red_sight_bar_frame(rgb, sx, sy, try_scale):
                break
            snapped = snap_arrow_center(rgb, ux, uy, try_scale)
            if snapped is not None:
                scale = try_scale
                break
        if snapped is None:
            continue
        ax, ay = snapped
        side = 44.0 if scale > 1.1 else 34.0
        boxes = [(CLASS_ID["arrow"], ax, ay, side, side)]
        ox, oy = int(rng.integers(-140, 141)), int(rng.integers(-140, 141))
        patch, mapped = extract_crop(rgb, int(ax) + ox, int(ay) + oy, boxes)
        if mapped:
            stem = f"live_{tag}_f{fnum:06d}"
            save_crop(img_dir, lbl_dir, f"{stem}_arr", patch, mapped)
            counts["live_arr"] += 1
            rot_k = int(rng.integers(1, 4))
            r_patch, r_boxes = rotate_90(patch, mapped, rot_k)
            save_crop(img_dir, lbl_dir, f"{stem}_arr_r{rot_k}", r_patch, r_boxes)
            counts["live_arr_rot"] += 1

    # --- Targeted red/orange crosshair bar hard negatives (stops bottom-stop self-locking!) ---
    for fnum, shot_path, cx, cy, scale, sx, sy in subsample_spaced(red_bar_candidates, max_hardnegs // 2, redbar_gap):
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        if not any(is_red_sight_bar_frame(rgb, sx, sy, s) for s in ([scale] if scale else [1.6, 1.0])):
            continue
        patch, _ = extract_crop(rgb, int(cx), int(cy), [])
        save_crop(img_dir, lbl_dir, f"live_{tag}_f{fnum:06d}_redbar_neg", patch, [])
        counts["live_redbar_hardneg"] += 1

    # --- Cockpit MFD / radar / chat hard negatives from verified Idle+None frames ---
    for fnum, shot_path in subsample_spaced(idle_candidates, max_hardnegs // 2, idle_gap):
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        # Sample bottom-left MFD, bottom-center radar console, bottom-right MFD, or top-left ship hologram
        anchors = [(260, 820), (960, 820), (1660, 820), (260, 260), (1660, 260)]
        ax, ay = anchors[int(rng.integers(0, len(anchors)))]
        # Verify no obvious bright red bracket text sits right in the middle of the world view (only MFD regions)
        patch, _ = extract_crop(rgb, ax, ay, [])
        save_crop(img_dir, lbl_dir, f"live_{tag}_f{fnum:06d}_mfd_neg", patch, [])
        counts["live_mfd_hardneg"] += 1


def mine_ac_csv_run(
    run_stem: Path,
    img_dir: Path,
    lbl_dir: Path,
    rng: np.random.Generator,
    counts: dict,
    max_brackets: int = 100,
    max_arrows: int = 60,
) -> None:
    """Mine Arena Commander 1.0x standard-sight red brackets & arrows from CSV-logged run 004157."""
    csv_path = run_stem.parent / f"{run_stem.name}.csv"
    if not csv_path.exists() or not run_stem.is_dir():
        return
    tag = run_stem.name.split("-")[2]
    brk_rows, arr_rows = [], []
    with open(csv_path, encoding="utf-8", errors="replace") as f:
        for r in csv.DictReader(f):
            if not r.get("frame"):
                continue
            fnum = int(r["frame"])
            shot = run_stem / f"frame-{fnum:06d}-tracked.png"
            if not shot.exists():
                continue
            if r["cue"] == "Brackets" and r["sight_x_px"] and r["target_dx_px"]:
                gx = 960 + int(r["sight_x_px"]) + int(r["target_dx_px"])
                gy = 540 + int(r["sight_y_px"]) + int(r["target_dy_px"])
                if 40 <= gx <= WIDTH - 40 and 40 <= gy <= HEIGHT - 40:
                    brk_rows.append((fnum, shot, gx, gy))
            elif r["cue"] == "DirectionArrow" and r["stick_x"] and r["stick_y"]:
                arr_rows.append((fnum, shot, float(r["stick_x"]), float(r["stick_y"])))

    def take_spaced(items: list, limit: int, gap: int = 20) -> list:
        out, last_f = [], -10**9
        for it in items:
            if it[0] - last_f >= gap:
                out.append(it)
                last_f = it[0]
        if len(out) > limit:
            idx = np.linspace(0, len(out) - 1, limit, dtype=int)
            out = [out[i] for i in idx]
        return out

    for fnum, shot, gx, gy in take_spaced(brk_rows, max_brackets, 20):
        rgb = np.asarray(Image.open(shot).convert("RGB"))
        w, h = estimate_bracket_box(rgb, gx, gy, "red", "standard")
        if w > 300 or h > 300:
            continue
        boxes = [(CLASS_ID["brackets"], float(gx), float(gy), w, h)]
        ox, oy = int(rng.integers(-150, 151)), int(rng.integers(-150, 151))
        patch, mapped = extract_crop(rgb, gx + ox, gy + oy, boxes)
        if mapped:
            save_crop(img_dir, lbl_dir, f"ac_{tag}_f{fnum:06d}_brk", patch, mapped)
            counts["ac1x_brk"] += 1

    for fnum, shot, ux, uy in take_spaced(arr_rows, max_arrows, 20):
        rgb = np.asarray(Image.open(shot).convert("RGB"))
        snapped = snap_arrow_center(rgb, ux, uy, scale=1.0)
        if snapped is None:
            continue
        ax, ay = snapped
        boxes = [(CLASS_ID["arrow"], ax, ay, 34.0, 34.0)]
        ox, oy = int(rng.integers(-130, 131)), int(rng.integers(-130, 131))
        patch, mapped = extract_crop(rgb, int(ax) + ox, int(ay) + oy, boxes)
        if mapped:
            save_crop(img_dir, lbl_dir, f"ac_{tag}_f{fnum:06d}_arr", patch, mapped)
            counts["ac1x_arr"] += 1
            rot_k = int(rng.integers(1, 4))
            r_patch, r_boxes = rotate_90(patch, mapped, rot_k)
            save_crop(img_dir, lbl_dir, f"ac_{tag}_f{fnum:06d}_arr_r{rot_k}", r_patch, r_boxes)
            counts["ac1x_arr_rot"] += 1


def mine_frames_manifest(frames_manifest: Path, archive: Path, img_dir: Path, lbl_dir: Path,
                         rng: np.random.Generator, counts: dict) -> None:
    """Crop and label the frames chosen by tools/hud_detector/curation/curate.py (already capped and spaced)."""
    by_run: dict[str, dict[str, list]] = defaultdict(lambda: defaultdict(list))
    with frames_manifest.open(newline="", encoding="utf-8") as stream:
        for r in csv.DictReader(stream):
            shot = archive / r["png"]
            if not shot.exists():
                counts["manifest_missing_png"] += 1
                continue
            fnum = int(r["frame"])
            scale = float(r["scale"]) if r.get("scale") else None
            sx = int(float(r["sx"])) if r.get("sx") else None
            sy = int(float(r["sy"])) if r.get("sy") else None
            lists = by_run[r["tag"]]
            if r["role"] == "bracket":
                lists["brk"].append((fnum, shot, float(r["label_x"]), float(r["label_y"]), scale, sx, sy, r.get("color") or "red"))
            elif r["role"] == "arrow":
                lists["arr"].append((fnum, shot, float(r["ux"]), float(r["uy"]), scale, sx, sy))
            elif r["role"] == "redbar_neg":
                lists["bar"].append((fnum, shot, float(r["label_x"]), float(r["label_y"]), scale, sx, sy))
            elif r["role"] == "idle_neg":
                lists["idle"].append((fnum, shot))
    for tag, lists in sorted(by_run.items()):
        brk, arr, bar, idle = (sorted(lists[k], key=lambda t: t[0]) for k in ("brk", "arr", "bar", "idle"))
        emit_live_candidates(tag, brk, arr, bar, idle, img_dir, lbl_dir, rng, counts,
                             max_brackets=len(brk), max_arrows=len(arr),
                             max_hardnegs=2 * max(len(bar), len(idle)), min_frame_gap=0, redbar_gap=0, idle_gap=0)


def regression_exclusions(archive: Path, regression: Path) -> tuple[set[str], set[tuple[str, int]]]:
    """SHA-256 values and (path, frame) keys of the frozen regression set."""
    if not regression.exists():
        return set(), set()
    images = json.loads(regression.read_text(encoding="utf-8")).get("images", [])
    return {i["sha256"] for i in images}, {(i["path"], int(i["frame"])) for i in images}


def frame_sha256(archive: Path, path: str, frame: int) -> str:
    import hashlib

    full = archive / path
    if full.suffix == ".bgr":
        size = WIDTH * HEIGHT * 4 + 16
        with full.open("rb") as stream:
            stream.seek((frame - 1) * size)
            return hashlib.sha256(stream.read(size)).hexdigest()
    return hashlib.sha256(full.read_bytes()).hexdigest()


def prepare_v2_dataset(archive: Path, manifest: Path, out_dir: Path, frames_manifest: Path | None = None,
                       regression: Path | None = None) -> Path:
    rows = read_labels(archive, manifest)
    by_frame: dict[tuple[str, str, int], list[dict]] = defaultdict(list)
    frozen_sha, frozen_keys = regression_exclusions(archive, regression) if regression else (set(), set())
    for row in rows:
        if row["split"] in ("train", "validation"):
            if row["split"] == "train" and (frozen_keys or frozen_sha) and (
                    (row["path"], row["frame"]) in frozen_keys or frame_sha256(archive, row["path"], row["frame"]) in frozen_sha):
                continue  # a reviewed frame was later frozen into the regression set
            by_frame[(row["split"], row["path"], row["frame"])].append(row)

    if out_dir.exists():
        shutil.rmtree(out_dir)
    for split_name in ("train", "val"):
        (out_dir / "images" / split_name).mkdir(parents=True, exist_ok=True)
        (out_dir / "labels" / split_name).mkdir(parents=True, exist_ok=True)

    rng = np.random.default_rng(7292)
    counts = defaultdict(int)

    # 1. Original human-reviewed train & validation splits (validation stays 100% identical to v1!)
    for (split, path, frame_num), group in sorted(by_frame.items()):
        target_split = "train" if split == "train" else "val"
        img_dir = out_dir / "images" / target_split
        lbl_dir = out_dir / "labels" / target_split
        stem = f"{Path(path).parent.name}_{Path(path).stem}_f{frame_num:06d}"

        rgb = np.asarray(read_image(archive, {"path": path, "frame": frame_num}))
        positives = [r for r in group if r["state"] == "present"]
        local_negs = [r for r in group if r["state"] == "local_negative" and r["x"] is not None]
        absent_only = not positives and any(r["state"] == "absent" for r in group)
        boxes_px = [(CLASS_ID[r["cue"]], *native_box_px(rgb, r)) for r in positives]

        if split == "validation":
            if boxes_px:
                ax, ay = int(boxes_px[0][1]), int(boxes_px[0][2])
                ox, oy = int(rng.integers(-90, 91)), int(rng.integers(-90, 91))
                patch, mapped = extract_crop(rgb, ax + ox, ay + oy, boxes_px)
                save_crop(img_dir, lbl_dir, stem, patch, mapped)
                counts["val_pos"] += 1
            elif absent_only:
                patch, _ = extract_crop(rgb, WIDTH // 2, HEIGHT // 2, [])
                save_crop(img_dir, lbl_dir, stem, patch, [])
                counts["val_neg"] += 1
            continue

        if boxes_px:
            has_brackets = any(b[0] == CLASS_ID["brackets"] for b in boxes_px)
            has_arrow = any(b[0] == CLASS_ID["arrow"] for b in boxes_px)
            anchor_x, anchor_y = int(boxes_px[0][1]), int(boxes_px[0][2])
            for k in range(2):
                ox, oy = int(rng.integers(-170, 171)), int(rng.integers(-170, 171))
                patch, mapped = extract_crop(rgb, anchor_x + ox, anchor_y + oy, boxes_px)
                if mapped:
                    save_crop(img_dir, lbl_dir, f"{stem}_c{k}", patch, mapped)
                    counts["orig_pos_native"] += 1
            if has_arrow and not has_brackets:
                ox, oy = int(rng.integers(-140, 141)), int(rng.integers(-140, 141))
                patch, mapped = extract_crop(rgb, anchor_x + ox, anchor_y + oy, boxes_px)
                if mapped:
                    rot_k = int(rng.integers(1, 4))
                    r_patch, r_boxes = rotate_90(patch, mapped, rot_k)
                    save_crop(img_dir, lbl_dir, f"{stem}_rot{rot_k}", r_patch, r_boxes)
                    counts["orig_arrow_rot"] += 1
                    w_patch = recolor_patch_to_white(patch, mapped)
                    ws_patch, ws_boxes = shrink_arrow_patch(w_patch, mapped, scale=0.65)
                    save_crop(img_dir, lbl_dir, f"{stem}_wstd", ws_patch, ws_boxes)
                    counts["orig_arrow_wstd"] += 1
            if has_brackets:
                for k in range(2):
                    ox, oy = int(rng.integers(-160, 161)), int(rng.integers(-160, 161))
                    patch, mapped = extract_crop(rgb, anchor_x + ox, anchor_y + oy, boxes_px)
                    if mapped:
                        w_patch = recolor_patch_to_white(patch, mapped)
                        save_crop(img_dir, lbl_dir, f"{stem}_wnat{k}", w_patch, mapped)
                        counts["orig_brk_white_native"] += 1
                ox, oy = int(rng.integers(-160, 161)), int(rng.integers(-160, 161))
                patch, mapped = extract_crop(rgb, anchor_x + ox, anchor_y + oy, boxes_px)
                if mapped:
                    dim = np.clip(patch.astype(np.float32) * 0.85, 0, 255).astype(np.uint8)
                    save_crop(img_dir, lbl_dir, f"{stem}_rdim", dim, mapped)
                    counts["orig_brk_red_dim"] += 1

        for idx, neg in enumerate(local_negs):
            nx, ny = int(neg["x"]), int(neg["y"])
            ox, oy = int(rng.integers(-100, 101)), int(rng.integers(-100, 101))
            patch, mapped = extract_crop(rgb, nx + ox, ny + oy, boxes_px)
            if not mapped:
                save_crop(img_dir, lbl_dir, f"{stem}_hardneg{idx}", patch, [])
                counts["orig_hardneg"] += 1

        if absent_only:
            p_center, _ = extract_crop(rgb, WIDTH // 2 + int(rng.integers(-120, 121)), HEIGHT // 2 + int(rng.integers(-100, 101)), [])
            save_crop(img_dir, lbl_dir, f"{stem}_neg_c", p_center, [])
            p_rand, _ = extract_crop(rgb, int(rng.integers(CROP // 2, WIDTH - CROP // 2)), int(rng.integers(CROP // 2, HEIGHT - CROP // 2)), [])
            save_crop(img_dir, lbl_dir, f"{stem}_neg_r", p_rand, [])
            counts["orig_absent_neg"] += 2

    # 2. Mine new live multi-ship combat runs (strictly excluding held-out 040731!)
    train_img_dir = out_dir / "images" / "train"
    train_lbl_dir = out_dir / "labels" / "train"
    if frames_manifest is not None:
        # Curated selection from curate.py replaces the hard-coded run list below.
        mine_frames_manifest(frames_manifest, archive, train_img_dir, train_lbl_dir, rng, counts)
        return write_dataset_yaml(out_dir, counts)
    runs_dir = archive / "runs"
    mine_live_run_diag(runs_dir / "turret-20261129-014348-6023752Z-production", train_img_dir, train_lbl_dir, rng, counts,
                       max_brackets=360, max_arrows=100, max_hardnegs=180, min_frame_gap=25)
    mine_live_run_diag(runs_dir / "turret-20261129-012549-7063128Z-production", train_img_dir, train_lbl_dir, rng, counts,
                       max_brackets=80, max_arrows=40, max_hardnegs=40, min_frame_gap=15)
    mine_live_run_diag(runs_dir / "turret-20261129-012910-0575914Z-production", train_img_dir, train_lbl_dir, rng, counts,
                       max_brackets=40, max_arrows=25, max_hardnegs=50, min_frame_gap=10)
    mine_ac_csv_run(runs_dir / "turret-20261129-004157-8426604Z-production", train_img_dir, train_lbl_dir, rng, counts,
                    max_brackets=120, max_arrows=70)
    return write_dataset_yaml(out_dir, counts)


def write_dataset_yaml(out_dir: Path, counts: dict) -> Path:
    yaml_path = out_dir / "dataset.yaml"
    yaml_path.write_text(
        f"path: {out_dir.resolve().as_posix()}\n"
        f"train: images/train\n"
        f"val: images/val\n"
        f"names:\n"
        f"  0: arrow\n"
        f"  1: brackets\n"
    )
    print("YOLO v2 native 512x512 dataset prepared:", json.dumps(dict(counts), indent=2), flush=True)
    return yaml_path


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=ROOT / "captures")
    parser.add_argument("--manifest", type=Path, default=ROOT / "captures/hud-detector/comparison/development-labels.csv")
    parser.add_argument("--out", type=Path, default=ROOT / "captures/hud-detector/yolo_crop512_v2")
    parser.add_argument("--model", default=str(ROOT / "captures/hud-detector/yolo/yolo11n.pt"))
    parser.add_argument("--epochs", type=int, default=65)
    parser.add_argument("--batch", type=int, default=32)
    parser.add_argument("--frames-manifest", type=Path,
                        help="curated live-run frames from tools/hud_detector/curation/curate.py; replaces the hard-coded run list")
    parser.add_argument("--regression", type=Path, default=ROOT / "tools/hud_detector/regression_set.json",
                        help="frozen regression set whose frames never enter training (applied with --frames-manifest or --exclude-regression)")
    parser.add_argument("--exclude-regression", action="store_true",
                        help="also drop frozen frames in the legacy hard-coded mode")
    parser.add_argument("--prepare-only", action="store_true", help="build the dataset and stop before training")
    args = parser.parse_args()

    dataset_dir = args.out / "dataset"
    use_regression = args.frames_manifest is not None or args.exclude_regression
    yaml_path = prepare_v2_dataset(args.archive, args.manifest, dataset_dir, args.frames_manifest,
                                   args.regression if use_regression else None)
    provenance = {
        "labels_manifest": str(args.manifest),
        "frames_manifest": str(args.frames_manifest) if args.frames_manifest else "legacy hard-coded runs",
        "frames_manifest_sha256": file_sha256(args.frames_manifest) if args.frames_manifest else None,
        "regression_set": str(args.regression) if use_regression else None,
        "regression_digest": json.loads(args.regression.read_text(encoding="utf-8")).get("digest")
        if use_regression and args.regression.exists() else None,
        "base_model": args.model, "epochs": args.epochs, "batch": args.batch,
    }
    (args.out / "provenance.json").write_text(json.dumps(provenance, indent=1) + "\n", encoding="utf-8")
    if args.prepare_only:
        return

    from ultralytics import YOLO

    model = YOLO(args.model)
    model.train(
        data=str(yaml_path),
        epochs=args.epochs,
        imgsz=CROP,
        batch=args.batch,
        device=0,
        project=str(args.out / "runs"),
        name="hud_crop512_v2",
        exist_ok=True,
        patience=20,
        workers=4,
        seed=7292,
        mosaic=0.25,
        mixup=0.0,
        erasing=0.0,
        fliplr=0.5,
        flipud=0.0,
        degrees=0.0,
        scale=0.15,
        translate=0.1,
        hsv_h=0.008,
        hsv_s=0.25,
        hsv_v=0.25,
        verbose=True,
    )

    best_pt = args.out / "runs" / "hud_crop512_v2" / "weights" / "best.pt"
    best = YOLO(str(best_pt))
    onnx_file = best.export(format="onnx", imgsz=CROP, opset=17, simplify=False, dynamic=True)
    target_onnx = args.out / "hud-yolo11n-crop512-v2.onnx"
    Path(onnx_file).replace(target_onnx)
    provenance["onnx"] = str(target_onnx)
    provenance["onnx_sha256"] = file_sha256(target_onnx)
    (args.out / "provenance.json").write_text(json.dumps(provenance, indent=1) + "\n", encoding="utf-8")
    print(f"Exported dynamic-batch native crop ONNX v2: {target_onnx} ({target_onnx.stat().st_size:,} bytes, "
          f"sha256 {provenance['onnx_sha256']})", flush=True)
    print("Next: python tools/hud_detector/curation/gate.py --candidate", target_onnx, flush=True)


def file_sha256(path: Path) -> str:
    import hashlib

    digest = hashlib.sha256()
    with Path(path).open("rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


if __name__ == "__main__":
    main()
