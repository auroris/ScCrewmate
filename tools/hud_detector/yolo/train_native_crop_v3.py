"""Fine-tune YOLO11n v3 native 1:1 512x512 crop detector on top of v2 by adding
rule-verified positives and targeted hard negatives from the 2026-11-29 live session
(right-panel damaged ship holograms, left-canopy ammo counters, standalone red ship
nameplates, sunlit orange cockpit struts, death explosions, and 45-deg red limit bars).

Strictly preserves v2's blind validation, sequence, and final-labels.csv test splits.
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
from prepare_and_train import CLASS_ID, estimate_bracket_box  # noqa: E402
from train_native_crop import (  # noqa: E402
    CROP,
    extract_crop,
    recolor_patch_to_white,
    rotate_90,
    save_crop,
)
from train_native_crop_v2 import (  # noqa: E402
    is_red_sight_bar_frame,
    mine_live_run_diag,
    prepare_v2_dataset,
)


def mine_targeted_hard_negatives(
    run_stem: Path,
    img_dir: Path,
    lbl_dir: Path,
    rng: np.random.Generator,
    counts: dict,
    max_hologram: int = 80,
    max_ammo: int = 80,
    max_nameplate: int = 90,
    max_post_idle: int = 60,
    max_limit: int = 60,
) -> None:
    """Mine targeted hard negatives for the exact false-positive modes observed in live combat."""
    diag_path = run_stem.parent / f"{run_stem.name}-diag.jsonl"
    if not diag_path.exists() or not run_stem.is_dir():
        return

    tag = run_stem.name.split("-")[2]
    holo_cands = []
    ammo_cands = []
    plate_cands = []
    post_idle_cands = []
    limit_cands = []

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
            limit = bool(r.get("limit"))

            if cue == "Brackets" and not neural and sx is not None and tx is not None:
                gx, gy = 960 + sx + tx, 540 + sy + ty
                # Right-panel ship hologram crop (left=1408, top=220 -> x in [1408,1920], y in [220,732]):
                # safe negative whenever the real target ship sits left of x=1220!
                if gx < 1220:
                    holo_cands.append((fnum, shot_path))
                # Left-canopy ammo counter crop (left=0, top=110 -> x in [0,512], y in [110,622]):
                # safe negative whenever the real target ship sits right of x=700!
                if gx > 700:
                    ammo_cands.append((fnum, shot_path))
                # Ship + nameplate context crop: keep the TRUE ship box near the top half of the 512x512 crop
                # so the red nameplate 80-220 px below is fully visible inside the crop as negative background!
                if 260 <= gx <= WIDTH - 260 and 160 <= gy <= 660:
                    plate_cands.append((fnum, shot_path, gx, gy, scale))

            if limit and sx is not None and sy is not None and cue == "None":
                limit_cands.append((fnum, shot_path, 960 + sx, 540 + sy, scale, sx, sy))

            # Post-battle / explosion / sunlit idle frames (f >= 51290 have NO TARGET on screen)
            if fnum >= 51290 and cue == "None" and r["ring"] == "Idle":
                post_idle_cands.append((fnum, shot_path))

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

    # 1. Right-panel damaged ship hologram hard negatives
    for fnum, shot_path in take_spaced(holo_cands, max_hologram, 35):
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        cx = 1664 + int(rng.integers(-24, 25))
        cy = 480 + int(rng.integers(-60, 61))
        patch, _ = extract_crop(rgb, cx, cy, [])
        save_crop(img_dir, lbl_dir, f"v3_{tag}_f{fnum:06d}_holo_neg", patch, [])
        counts["v3_holo_hardneg"] += 1

    # 2. Left-canopy ammo counter hard negatives
    for fnum, shot_path in take_spaced(ammo_cands, max_ammo, 35):
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        cx = 256 + int(rng.integers(-20, 21))
        cy = 370 + int(rng.integers(-55, 56))
        patch, _ = extract_crop(rgb, cx, cy, [])
        save_crop(img_dir, lbl_dir, f"v3_{tag}_f{fnum:06d}_ammo_neg", patch, [])
        counts["v3_ammo_hardneg"] += 1

    # 3. Nameplate-below-ship context crops (teaches YOLO that red text below brackets is NOT brackets!)
    for fnum, shot_path, gx, gy, scale in take_spaced(plate_cands, max_nameplate, 30):
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        style = "enlarged" if scale > 1.1 else "standard"
        w, h = estimate_bracket_box(rgb, int(gx), int(gy), "red", style)
        if not (24 <= w <= 360 and 24 <= h <= 360):
            continue
        boxes = [(CLASS_ID["brackets"], float(gx), float(gy), w, h)]
        # Shift crop center downward (+75..+145 px below ship center) so BOTH ship brackets and nameplate appear
        ox = int(rng.integers(-60, 61))
        oy = int(rng.integers(75, 146))
        patch, mapped = extract_crop(rgb, int(gx) + ox, int(gy) + oy, boxes)
        if mapped:
            save_crop(img_dir, lbl_dir, f"v3_{tag}_f{fnum:06d}_plate_ctx", patch, mapped)
            counts["v3_nameplate_ctx"] += 1

    # 4. Verified red traverse-limit crosshair hard negatives
    for fnum, shot_path, cx, cy, scale, sx, sy in take_spaced(limit_cands, max_limit, 15):
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        if not is_red_sight_bar_frame(rgb, sx, sy, scale):
            continue
        patch, _ = extract_crop(rgb, int(cx), int(cy), [])
        save_crop(img_dir, lbl_dir, f"v3_{tag}_f{fnum:06d}_lim_neg", patch, [])
        counts["v3_limit_hardneg"] += 1

    # 5. Post-battle target-free & known explosion/sunlit hard negatives
    for fnum, shot_path in take_spaced(post_idle_cands, max_post_idle, 15):
        rgb = np.asarray(Image.open(shot_path).convert("RGB"))
        cx = WIDTH // 2 + int(rng.integers(-180, 181))
        cy = HEIGHT // 2 + int(rng.integers(-120, 121))
        patch, _ = extract_crop(rgb, cx, cy, [])
        save_crop(img_dir, lbl_dir, f"v3_{tag}_f{fnum:06d}_clear_neg", patch, [])
        counts["v3_clear_hardneg"] += 1

    # Explicitly include the exact explosion/sunlit/panel failure frames from 181611!
    explicit_neg_crops = [
        ("frame-044152-acquired.png", 960, 540, "explosion_44152"),
        ("frame-012632-acquired.png", 256, 364, "ammo_12632"),
        ("frame-020007-acquired.png", 256, 362, "ammo_20007"),
        ("frame-020798-acquired.png", 256, 354, "ammo_20798"),
        ("frame-050621-tracked.png", 1664, 420, "holo_50621"),
        ("frame-051210-acquired.png", 1664, 520, "holo_51210"),
        ("frame-039083-idle.png", 420, 320, "sunlit_39083_l"),
        ("frame-039083-idle.png", 1500, 320, "sunlit_39083_r"),
    ]
    for fname, cx, cy, label in explicit_neg_crops:
        p = run_stem / fname
        if p.exists():
            rgb = np.asarray(Image.open(p).convert("RGB"))
            patch, _ = extract_crop(rgb, cx, cy, [])
            save_crop(img_dir, lbl_dir, f"v3_{tag}_{label}_neg", patch, [])
            counts["v3_explicit_hardneg"] += 1


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=ROOT / "captures")
    parser.add_argument("--manifest", type=Path, default=ROOT / "captures/hud-detector/comparison/development-labels.csv")
    parser.add_argument("--out", type=Path, default=ROOT / "captures/hud-detector/yolo_crop512_v3")
    parser.add_argument("--base-model", default=str(ROOT / "captures/hud-detector/yolo_crop512_v2/runs/hud_crop512_v2/weights/best.pt"))
    parser.add_argument("--epochs", type=int, default=40)
    parser.add_argument("--batch", type=int, default=32)
    args = parser.parse_args()

    dataset_dir = args.out / "dataset"
    # Reuse exact v2 dataset base (copies or rebuilds cleanly, then appends v3 mined crops from 181611)
    v2_dataset = args.archive / "hud-detector" / "yolo_crop512_v2" / "dataset"
    if v2_dataset.exists():
        if dataset_dir.exists():
            shutil.rmtree(dataset_dir)
        shutil.copytree(v2_dataset, dataset_dir)
        yaml_path = dataset_dir / "dataset.yaml"
        yaml_path.write_text(
            f"path: {dataset_dir.resolve().as_posix()}\n"
            f"train: images/train\n"
            f"val: images/val\n"
            f"names:\n"
            f"  0: arrow\n"
            f"  1: brackets\n"
        )
        print(f"Cloned v2 base dataset from {v2_dataset}", flush=True)
    else:
        yaml_path = prepare_v2_dataset(args.archive, args.manifest, dataset_dir)

    rng = np.random.default_rng(20261129)
    counts = defaultdict(int)
    train_img_dir = dataset_dir / "images" / "train"
    train_lbl_dir = dataset_dir / "labels" / "train"
    run_181611 = args.archive / "runs" / "turret-20261129-181611-1629967Z-production"

    mine_live_run_diag(
        run_181611, train_img_dir, train_lbl_dir, rng, counts,
        max_brackets=360, max_arrows=100, max_hardnegs=120, min_frame_gap=40,
    )
    mine_targeted_hard_negatives(
        run_181611, train_img_dir, train_lbl_dir, rng, counts,
    )
    print("YOLO v3 added dataset counts:", json.dumps(dict(counts), indent=2), flush=True)

    from ultralytics import YOLO

    model = YOLO(args.base_model)
    model.train(
        data=str(yaml_path),
        epochs=args.epochs,
        imgsz=CROP,
        batch=args.batch,
        device=0,
        lr0=0.0025,
        lrf=0.05,
        project=str(args.out / "runs"),
        name="hud_crop512_v3",
        exist_ok=True,
        patience=15,
        workers=4,
        seed=20261129,
        mosaic=0.20,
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

    best_pt = args.out / "runs" / "hud_crop512_v3" / "weights" / "best.pt"
    best = YOLO(str(best_pt))
    onnx_file = best.export(format="onnx", imgsz=CROP, opset=17, simplify=False, dynamic=True)
    target_onnx = args.out / "hud-yolo11n-crop512-v3.onnx"
    Path(onnx_file).replace(target_onnx)
    print(f"Exported dynamic-batch native crop ONNX v3: {target_onnx} ({target_onnx.stat().st_size:,} bytes)", flush=True)


if __name__ == "__main__":
    main()
