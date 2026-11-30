"""Fine-tune YOLO11n v4 native 1:1 512x512 crop detector on top of v3 to eliminate
empty-crosshair and post-kill self-locks across all ship turret HUD styles while
sharpening distant fighter detection against bright Dying Star nebulae.

Strictly preserves v2/v3's blind validation, sequence, and final-labels.csv test splits,
and holds out 005903 f >= 28500 (including clip-01 f=29090..29397 and f=28683/28846) as
100% blind Dying Star evaluation frames.
"""
from __future__ import annotations

import argparse
import json
import shutil
import sys
from collections import defaultdict
from pathlib import Path

import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools" / "hud_detector"))
sys.path.insert(0, str(ROOT / "tools" / "hud_detector" / "yolo"))
from data import HEIGHT, WIDTH  # noqa: E402
from uint8_input import convert_file  # noqa: E402
from prepare_and_train import CLASS_ID, estimate_bracket_box  # noqa: E402
from train_native_crop import (  # noqa: E402
    CROP,
    extract_crop,
    recolor_patch_to_white,
    save_crop,
)
from train_native_crop_v2 import (  # noqa: E402
    mine_live_run_diag,
)

# Exact NO TARGET and StyleB strokes verified on 1080p ship contact panels
NO_TARGET_STROKES = [
    (0, 5, -2), (3, 7, 3), (9, 5, 2), (15, 7, 2), (23, 5, 2), (36, 6, 2),
    (43, 12, -2), (46, 5, -3), (50, 10, 3), (55, 6, -2), (62, 10, 3), (69, 3, -3),
    (77, 2, 2), (88, 7, 3), (97, 4, -3), (101, 1, 2),
]
STYLE_B_FACTION_STROKES = [
    (0, 5, -2), (5, 3, 3), (8, 11, -2), (11, 5, -3), (14, 7, 2), (19, 3, -3),
    (30, 4, 3), (36, 4, -2), (42, 4, 2), (51, 8, 3), (53, 1, 3), (59, 1, 2),
]


def has_style_b_faction(rgb: np.ndarray) -> bool:
    h, w, _ = rgb.shape
    if h != 1080 or w < 500:
        return False
    x0, x1 = max(4, w - 335), min(w - 150, w - 70)
    y0, y1 = 190, 510
    B = rgb[:, :, 2].astype(np.int16)
    misses = np.zeros((y1 - y0, x1 - x0), dtype=np.int16)
    for sx, sy, gap in STYLE_B_FACTION_STROKES:
        b = B[y0 + sy : y1 + sy, x0 + sx : x1 + sx]
        gb = B[y0 + sy : y1 + sy, x0 + sx + gap : x1 + sx + gap]
        misses += (b < 82) | (b < gb + 18)
    return int(misses.min()) <= 3


def has_no_target_panel(rgb: np.ndarray) -> bool:
    h, w, _ = rgb.shape
    if h != 1080 or w < 500:
        return False
    x0, x1 = max(4, w - 360), min(w - 130, w - 110)
    y0, y1 = 260, 560
    B = rgb[:, :, 2].astype(np.int16)
    R = rgb[:, :, 0].astype(np.int16)
    misses = np.zeros((y1 - y0, x1 - x0), dtype=np.int16)
    for sx, sy, gap in NO_TARGET_STROKES:
        b = B[y0 + sy : y1 + sy, x0 + sx : x1 + sx]
        gb = B[y0 + sy : y1 + sy, x0 + sx + gap : x1 + sx + gap]
        r = R[y0 + sy : y1 + sy, x0 + sx : x1 + sx]
        misses += (b < 90) | (b < gb + 20) | (b < r + 18)
    return int(misses.min()) <= 3


def count_pure_red_in_patch(patch: np.ndarray) -> tuple[int, int, int]:
    r = patch[:, :, 0].astype(np.int16)
    g = patch[:, :, 1].astype(np.int16)
    b = patch[:, :, 2].astype(np.int16)
    strength = r - np.maximum(g, b) - np.maximum(0, g - b)
    pure = (r > 58) & (r > g + 30) & (r > b + 25) & (strength >= 36)
    mid = patch.shape[0] // 2
    return int(pure.sum()), int(pure[: mid + 4].sum()), int(pure[mid - 4 :].sum())


def take_spaced(items: list, limit: int, gap: int) -> list:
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


def mine_empty_crosshairs_from_run(
    run_stem: Path,
    img_dir: Path,
    lbl_dir: Path,
    rng: np.random.Generator,
    counts: dict,
    max_empty: int,
    max_frame: int | None = None,
    min_frame: int = 0,
    min_gap: int = 12,
    allow_postkill_neural: bool = False,
    require_no_target_or_no_panel: bool = True,
) -> None:
    """Mine strictly verified empty-crosshair crops centered on the sight reticle (plus slight jitter).
    To guarantee zero false-negative contamination of white or dim bearing arrows, every negative MUST
    either display explicit 'NO TARGET' on the HUD, or come from a verified target-free post-battle range
    (require_no_target_or_no_panel=False), or have no selected contact panel AND zero red pixels on an
    all-red Arena Commander run.
    """
    diag_path = run_stem.parent / f"{run_stem.name}-diag.jsonl"
    if not diag_path.exists() or not run_stem.is_dir():
        return

    tag = run_stem.name.split("-")[2]
    cands = []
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
            fnum = int(r["f"])
            if fnum < min_frame or (max_frame is not None and fnum >= max_frame):
                continue
            shot_path = run_stem / r["shot"]
            if not shot_path.exists():
                continue
            ring = r.get("ring")
            if ring != "Idle":
                continue
            sx, sy = r.get("sx"), r.get("sy")
            if sx is None or sy is None:
                continue
            cue = r.get("cue")
            neural = bool(r.get("neural"))
            if cue == "None":
                cands.append((fnum, shot_path, 960 + int(sx), 540 + int(sy), False))
            elif allow_postkill_neural and neural and cue == "Brackets":
                cands.append((fnum, shot_path, 960 + int(sx), 540 + int(sy), True))

    added = 0
    for fnum, shot_path, cx, cy, was_neural in take_spaced(cands, max_empty * 3, min_gap):
        if added >= max_empty:
            break
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        no_target = has_no_target_panel(rgb)
        jx = int(rng.integers(-28, 29))
        jy = int(rng.integers(-28, 29))
        patch, _ = extract_crop(rgb, cx + jx, cy + jy, [])
        tot_red, _, _ = count_pure_red_in_patch(patch)

        if no_target:
            # Explicit NO TARGET on HUD -> 100% guaranteed no target (includes red kill-feed text below crosshair!)
            suffix = "notarget"
        elif not require_no_target_or_no_panel and tot_red == 0:
            # Verified post-battle target-free period (e.g. 181611 f >= 51290)
            suffix = "postbattle"
        elif require_no_target_or_no_panel and tag == "005903" and tot_red == 0 and not has_style_b_faction(rgb):
            # All-red Arena Commander run with no contact panel and zero red pixels in sight crop
            suffix = "empty"
        else:
            continue

        save_crop(img_dir, lbl_dir, f"v4_{tag}_f{fnum:06d}_{suffix}_neg", patch, [])
        counts[f"v4_{tag}_{suffix}_neg"] += 1
        added += 1

        if was_neural and added < max_empty:
            patch2, _ = extract_crop(rgb, cx + int(rng.integers(-6, 7)), cy + int(rng.integers(-6, 7)), [])
            save_crop(img_dir, lbl_dir, f"v4_{tag}_f{fnum:06d}_{suffix}_ctr_neg", patch2, [])
            counts[f"v4_{tag}_{suffix}_ctr_neg"] += 1
            added += 1


def estimate_pure_red_bracket_box(rgb: np.ndarray, gx: int, gy: int, max_half: int = 64) -> tuple[float, float] | None:
    """Estimate tight bracket box width/height around (gx, gy) using pure HUD red only (immune to orange nebula)."""
    y0, y1 = max(0, gy - max_half), min(HEIGHT, gy + max_half + 1)
    x0, x1 = max(0, gx - max_half), min(WIDTH, gx + max_half + 1)
    patch = rgb[y0:y1, x0:x1]
    r = patch[:, :, 0].astype(np.int16)
    g = patch[:, :, 1].astype(np.int16)
    b = patch[:, :, 2].astype(np.int16)
    strength = r - np.maximum(g, b) - np.maximum(0, g - b)
    pure = (r > 58) & (r > g + 30) & (r > b + 25) & (strength >= 36)
    ys, xs = np.where(pure)
    if len(ys) < 6:
        return None
    # Restrict to points roughly symmetric around (gx, gy) to exclude nameplate text below
    dxs = (xs + x0) - gx
    dys = (ys + y0) - gy
    # Upper half points define top/side corners cleanly (nameplate is always below the box!)
    up_mask = dys <= 3
    dn_mask = (dys >= -3) & (dys <= max_half)
    if int(up_mask.sum()) < 2 or int(dn_mask.sum()) < 2:
        return None
    half_x = float(np.percentile(np.abs(dxs[up_mask]), 92))
    half_y = float(np.percentile(np.abs(dys[up_mask]), 92))
    side = max(half_x, half_y) * 2.0 + 10.0
    if not (24.0 <= side <= 112.0):
        return None
    return side, side


def mine_verified_005903_positives(
    run_stem: Path,
    img_dir: Path,
    lbl_dir: Path,
    rng: np.random.Generator,
    counts: dict,
    max_bm_brackets: int = 90,
    max_ds_brackets: int = 90,
    max_arrows: int = 80,
    max_frame: int = 28500,
) -> None:
    """Mine rule-verified real fighter brackets and bearing arrows from 005903 (Broken Moon + Dying Star < 28500)."""
    diag_path = run_stem.parent / f"{run_stem.name}-diag.jsonl"
    if not diag_path.exists() or not run_stem.is_dir():
        return

    bm_brackets = []
    ds_brackets = []
    arrows = []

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
            fnum = int(r["f"])
            if fnum >= max_frame:
                continue
            if r.get("neural"):
                continue
            shot_path = run_stem / r["shot"]
            if not shot_path.exists():
                continue
            cue = r.get("cue")
            sx, sy = r.get("sx"), r.get("sy")
            tx, ty = r.get("tx"), r.get("ty")
            scale = float(r["scale"]) if r.get("scale") else 1.0
            if cue == "Brackets" and sx is not None and tx is not None:
                gx, gy = 960 + int(sx) + int(tx), 540 + int(sy) + int(ty)
                if 32 <= gx <= WIDTH - 32 and 32 <= gy <= HEIGHT - 32:
                    if fnum < 21616:
                        bm_brackets.append((fnum, shot_path, gx, gy, scale))
                    else:
                        ds_brackets.append((fnum, shot_path, gx, gy, scale))
            elif cue == "DirectionArrow" and r.get("ux") is not None and r.get("uy") is not None:
                ax, ay = float(r["ux"]), float(r["uy"])
                mag = (ax * ax + ay * ay) ** 0.5
                if mag > 0.1:
                    rad = 132.0 * scale
                    gx = int(round(960 + (ax / mag) * rad))
                    gy = int(round(540 + (ay / mag) * rad))
                    arrows.append((fnum, shot_path, gx, gy, scale))

    for group_name, items, limit, gap in [
        ("bm_brk", bm_brackets, max_bm_brackets, 40),
        ("ds_brk", ds_brackets, max_ds_brackets, 12),
    ]:
        for fnum, shot_path, gx, gy, scale in take_spaced(items, limit, gap):
            rgb = np.asarray(Image.open(shot_path).convert("RGB"))
            if has_no_target_panel(rgb):
                continue
            est = estimate_pure_red_bracket_box(rgb, gx, gy, max_half=60)
            if est is None:
                continue
            w, h = est
            boxes = [(CLASS_ID["brackets"], float(gx), float(gy), w, h)]
            ox = int(rng.integers(-120, 121))
            oy = int(rng.integers(-120, 121))
            patch, mapped = extract_crop(rgb, gx + ox, gy + oy, boxes)
            if mapped:
                save_crop(img_dir, lbl_dir, f"v4_005903_{group_name}_f{fnum:06d}", patch, mapped)
                counts[f"v4_005903_{group_name}"] += 1
                # Also create a white-recolored copy (every other crop) so the model learns exact contrast
                # between empty 1.0x crosshairs (negative) and real 1.0x white/red brackets on the crosshair!
                if counts[f"v4_005903_{group_name}"] % 2 == 0:
                    wpatch = recolor_patch_to_white(patch, mapped)
                    save_crop(img_dir, lbl_dir, f"v4_005903_{group_name}_f{fnum:06d}_w", wpatch, mapped)
                    counts[f"v4_005903_{group_name}_white"] += 1

    for fnum, shot_path, gx, gy, scale in take_spaced(arrows, max_arrows, 35):
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        if has_no_target_panel(rgb):
            continue
        # Verify pure-red arrow pixels right around (gx, gy)
        y0, y1 = max(0, gy - 18), min(HEIGHT, gy + 19)
        x0, x1 = max(0, gx - 18), min(WIDTH, gx + 19)
        tot_r, _, _ = count_pure_red_in_patch(rgb[y0:y1, x0:x1])
        if tot_r < 5:
            continue
        sz = 34.0 * scale
        boxes = [(CLASS_ID["arrow"], float(gx), float(gy), sz, sz)]
        ox = int(rng.integers(-100, 101))
        oy = int(rng.integers(-100, 101))
        patch, mapped = extract_crop(rgb, gx + ox, gy + oy, boxes)
        if mapped:
            save_crop(img_dir, lbl_dir, f"v4_005903_arr_f{fnum:06d}", patch, mapped)
            counts["v4_005903_arr"] += 1


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=ROOT / "captures")
    parser.add_argument("--out", type=Path, default=ROOT / "captures/hud-detector/yolo_crop512_v4")
    parser.add_argument("--base-model", default=str(ROOT / "captures/hud-detector/yolo_crop512_v3/runs/hud_crop512_v3/weights/best.pt"))
    parser.add_argument("--epochs", type=int, default=15)
    parser.add_argument("--batch", type=int, default=32)
    args = parser.parse_args()

    v3_dataset = args.archive / "hud-detector" / "yolo_crop512_v3" / "dataset"
    if not v3_dataset.exists():
        raise FileNotFoundError(f"Expected v3 base dataset at {v3_dataset}")

    dataset_dir = args.out / "dataset"
    if dataset_dir.exists():
        shutil.rmtree(dataset_dir)
    shutil.copytree(v3_dataset, dataset_dir)
    yaml_path = dataset_dir / "dataset.yaml"
    yaml_path.write_text(
        f"path: {dataset_dir.resolve().as_posix()}\n"
        f"train: images/train\n"
        f"val: images/val\n"
        f"names:\n"
        f"  0: arrow\n"
        f"  1: brackets\n"
    )
    print(f"Cloned v3 base dataset from {v3_dataset}", flush=True)

    rng = np.random.default_rng(20261130)
    counts = defaultdict(int)
    train_img_dir = dataset_dir / "images" / "train"
    train_lbl_dir = dataset_dir / "labels" / "train"

    runs = args.archive / "runs"
    run_005903 = runs / "turret-20261130-005903-0667465Z-production"
    run_181611 = runs / "turret-20261129-181611-1629967Z-production"
    run_061249 = runs / "turret-20261129-061249-3694190Z-production"
    run_014348 = runs / "turret-20261129-014348-6023752Z-production"

    # 1. Strictly verified empty-crosshair & NO TARGET hard negatives (holding out 005903 f >= 28500 & clip-01!)
    # Broken Moon (1.0x dual-arc dark space, NO TARGET or no-panel & 0-red)
    mine_empty_crosshairs_from_run(
        run_005903, train_img_dir, train_lbl_dir, rng, counts,
        max_empty=35, min_frame=0, max_frame=21616, min_gap=30, allow_postkill_neural=True,
        require_no_target_or_no_panel=True,
    )
    # Dying Star (1.0x dual-arc orange nebula/asteroids + kill-feed text, holding out f >= 28500 & clip-01!)
    mine_empty_crosshairs_from_run(
        run_005903, train_img_dir, train_lbl_dir, rng, counts,
        max_empty=65, min_frame=21616, max_frame=28500, min_gap=15, allow_postkill_neural=True,
        require_no_target_or_no_panel=True,
    )
    # Corsair/Polaris (1.6x, verified post-battle target-free period f >= 51290 only!)
    mine_empty_crosshairs_from_run(
        run_181611, train_img_dir, train_lbl_dir, rng, counts,
        max_empty=20, min_frame=51290, min_gap=30, allow_postkill_neural=False,
        require_no_target_or_no_panel=False,
    )
    # Aegis 1.0x (061249, explicit NO TARGET panel only!)
    mine_empty_crosshairs_from_run(
        run_061249, train_img_dir, train_lbl_dir, rng, counts,
        max_empty=15, min_gap=25, allow_postkill_neural=False,
        require_no_target_or_no_panel=True,
    )

    # 2. Rule-verified real 1.0x fighters (red + white-recolored) & arrows (Broken Moon & Dying Star f < 28500)
    mine_verified_005903_positives(
        run_005903, train_img_dir, train_lbl_dir, rng, counts,
        max_bm_brackets=60, max_ds_brackets=60, max_arrows=90, max_frame=28500,
    )

    print("YOLO v4 added dataset counts:", json.dumps(dict(counts), indent=2), flush=True)

    from ultralytics import YOLO

    model = YOLO(args.base_model)
    model.train(
        data=str(yaml_path),
        epochs=args.epochs,
        imgsz=CROP,
        batch=args.batch,
        device=0,
        optimizer="SGD",
        lr0=0.0008,
        lrf=0.10,
        warmup_epochs=1.0,
        project=str(args.out / "runs"),
        name="hud_crop512_v4",
        exist_ok=True,
        patience=15,
        workers=4,
        seed=20261130,
        mosaic=0.15,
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

    best_pt = args.out / "runs" / "hud_crop512_v4" / "weights" / "best.pt"
    best = YOLO(str(best_pt))
    onnx_file = best.export(format="onnx", imgsz=CROP, opset=17, simplify=False, dynamic=True)
    target_onnx = args.out / "hud-yolo11n-crop512-v4.onnx"
    Path(onnx_file).replace(target_onnx)
    # The agent feeds RGB bytes; the graph scales them by 1/255 exactly as the float export expects.
    convert_file(target_onnx)
    print(f"Exported dynamic-batch native crop ONNX v4: {target_onnx} ({target_onnx.stat().st_size:,} bytes)", flush=True)


if __name__ == "__main__":
    main()
