"""Train a native 1:1 512x512 crop YOLO11n detector (no downscale blur, works anywhere on 1920x1080)."""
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
from data import HEIGHT, WIDTH, read_image, read_labels  # noqa: E402
from prepare_and_train import CLASS_ID, estimate_bracket_box  # noqa: E402

CROP = 512


def native_box_px(rgb: np.ndarray, row: dict) -> tuple[float, float, float, float]:
    cx, cy = float(row["x"]), float(row["y"])
    if row["cue"] == "arrow":
        side = 44.0 if row["style"] == "enlarged" else 34.0
        return cx, cy, side, side
    w, h = estimate_bracket_box(rgb, int(cx), int(cy), row["color"], row["style"])
    return cx, cy, w, h


def extract_crop(
    rgb: np.ndarray,
    center_x: int,
    center_y: int,
    boxes_px: list[tuple[int, float, float, float, float]],
) -> tuple[np.ndarray, list[tuple[int, float, float, float, float]]]:
    """Extract a native 1:1 512x512 crop clamped to the 1920x1080 frame and map boxes into crop-normalized coords."""
    left = int(np.clip(center_x - CROP // 2, 0, WIDTH - CROP))
    top = int(np.clip(center_y - CROP // 2, 0, HEIGHT - CROP))
    patch = rgb[top : top + CROP, left : left + CROP].copy()
    mapped = []
    for cls_id, cx, cy, w, h in boxes_px:
        lx, ly = cx - left, cy - top
        if 8 <= lx <= CROP - 8 and 8 <= ly <= CROP - 8:
            x0 = max(0.0, lx - w / 2)
            y0 = max(0.0, ly - h / 2)
            x1 = min(float(CROP), lx + w / 2)
            y1 = min(float(CROP), ly + h / 2)
            if x1 - x0 >= 12 and y1 - y0 >= 12:
                mapped.append((cls_id, (x0 + x1) / 2 / CROP, (y0 + y1) / 2 / CROP, (x1 - x0) / CROP, (y1 - y0) / CROP))
    return patch, mapped


def recolor_patch_to_white(
    patch: np.ndarray,
    boxes_norm: list[tuple[int, float, float, float, float]],
) -> np.ndarray:
    """Recolor red HUD marker strokes near labeled objects in a 512x512 native patch to realistic white/silver."""
    out = patch.copy()
    arr = out.astype(np.int16)
    r, g, b = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2]
    red_ex = np.maximum(0, r - np.maximum(g, b))
    for _, xc, yc, wn, hn in boxes_norm:
        cx, cy = int(round(xc * CROP)), int(round(yc * CROP))
        rx = int(round(wn * CROP * 0.9)) + 20
        ry = int(round(hn * CROP * 0.9)) + 20
        x0, x1 = max(0, cx - rx), min(CROP, cx + rx)
        y0, y1 = max(0, cy - ry), min(CROP, cy + ry)
        sub_r = r[y0:y1, x0:x1]
        sub_ex = red_ex[y0:y1, x0:x1]
        mask = (sub_r > 56) & (sub_ex > 22)
        if np.any(mask):
            white_val = np.clip(sub_r * 1.12 + 25, 110, 245).astype(np.uint8)
            sub = out[y0:y1, x0:x1]
            sub[mask, 0] = white_val[mask]
            sub[mask, 1] = white_val[mask]
            sub[mask, 2] = white_val[mask]
            out[y0:y1, x0:x1] = sub
    return out


def rotate_90(patch: np.ndarray, boxes_norm: list[tuple], k: int) -> tuple[np.ndarray, list[tuple]]:
    """Rotate a 512x512 patch and normalized boxes counter-clockwise by k*90 degrees (for 360-degree arrow coverage)."""
    rot = np.rot90(patch, k=k).copy()
    out_boxes = []
    for cls_id, xc, yc, wn, hn in boxes_norm:
        x, y, w, h = xc, yc, wn, hn
        for _ in range(k % 4):
            x, y, w, h = y, 1.0 - x, h, w
        out_boxes.append((cls_id, x, y, w, h))
    return rot, out_boxes


def shrink_arrow_patch(patch: np.ndarray, boxes_norm: list[tuple], scale: float = 0.65) -> tuple[np.ndarray, list[tuple]]:
    """Scale an enlarged arrow crop down to standard-HUD arrow pixel size while keeping 512x512 native output."""
    s = int(round(CROP * scale))
    small = np.asarray(Image.fromarray(patch).resize((s, s), Image.Resampling.BILINEAR))
    canvas = np.zeros((CROP, CROP, 3), dtype=np.uint8)
    o = (CROP - s) // 2
    canvas[o : o + s, o : o + s] = small
    canvas[:o, o : o + s] = small[0:1, :]
    canvas[o + s :, o : o + s] = small[-1:, :]
    canvas[:, :o] = canvas[:, o : o + 1]
    canvas[:, o + s :] = canvas[:, o + s - 1 : o + s]
    out_boxes = [(c, (xc * s + o) / CROP, (yc * s + o) / CROP, wn * scale, hn * scale)
                 for c, xc, yc, wn, hn in boxes_norm]
    return canvas, out_boxes


def save_crop(img_dir: Path, lbl_dir: Path, stem: str, patch: np.ndarray, boxes_norm: list[tuple]) -> None:
    Image.fromarray(patch).save(img_dir / f"{stem}.png", compress_level=1)
    lines = [f"{cls} {xc:.6f} {yc:.6f} {w:.6f} {h:.6f}" for cls, xc, yc, w, h in boxes_norm]
    (lbl_dir / f"{stem}.txt").write_text("\n".join(lines) + ("\n" if lines else ""))


def prepare_crop_dataset(archive: Path, manifest: Path, out_dir: Path) -> Path:
    rows = read_labels(archive, manifest)
    by_frame: dict[tuple[str, str, int], list[dict]] = defaultdict(list)
    for row in rows:
        if row["split"] in ("train", "validation"):
            by_frame[(row["split"], row["path"], row["frame"])].append(row)

    if out_dir.exists():
        shutil.rmtree(out_dir)
    for split_name in ("train", "val"):
        (out_dir / "images" / split_name).mkdir(parents=True, exist_ok=True)
        (out_dir / "labels" / split_name).mkdir(parents=True, exist_ok=True)

    rng = np.random.default_rng(7291)
    counts = defaultdict(int)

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
            # Validation crops: centered with mild deterministic offset around the target (or screen center if absent).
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

        # --- TRAIN SPLIT ---
        if boxes_px:
            has_brackets = any(b[0] == CLASS_ID["brackets"] for b in boxes_px)
            has_arrow = any(b[0] == CLASS_ID["arrow"] for b in boxes_px)
            anchor_x, anchor_y = int(boxes_px[0][1]), int(boxes_px[0][2])

            # 1. Two randomly offset native 1:1 512x512 crops (target appears anywhere inside the crop, NOT locked to center!).
            for k in range(2):
                ox, oy = int(rng.integers(-170, 171)), int(rng.integers(-170, 171))
                patch, mapped = extract_crop(rgb, anchor_x + ox, anchor_y + oy, boxes_px)
                if mapped:
                    save_crop(img_dir, lbl_dir, f"{stem}_c{k}", patch, mapped)
                    counts["train_pos_native"] += 1

            # 2. For arrow-only crops: add 90/180/270 rotations (full 360-deg coverage!) + standard white arrow aug.
            if has_arrow and not has_brackets:
                ox, oy = int(rng.integers(-140, 141)), int(rng.integers(-140, 141))
                patch, mapped = extract_crop(rgb, anchor_x + ox, anchor_y + oy, boxes_px)
                if mapped:
                    rot_k = int(rng.integers(1, 4))
                    r_patch, r_boxes = rotate_90(patch, mapped, rot_k)
                    save_crop(img_dir, lbl_dir, f"{stem}_rot{rot_k}", r_patch, r_boxes)
                    counts["train_arrow_rot"] += 1

                    # White standard-scale arrow copy
                    w_patch = recolor_patch_to_white(patch, mapped)
                    ws_patch, ws_boxes = shrink_arrow_patch(w_patch, mapped, scale=0.65)
                    save_crop(img_dir, lbl_dir, f"{stem}_wstd", ws_patch, ws_boxes)
                    counts["train_arrow_wstd"] += 1

            # 3. For bracket crops: keep NATIVE 1.0x corner pixel size! Add white-recolored + jittered copies to balance count.
            if has_brackets:
                for k in range(2):
                    ox, oy = int(rng.integers(-160, 161)), int(rng.integers(-160, 161))
                    patch, mapped = extract_crop(rgb, anchor_x + ox, anchor_y + oy, boxes_px)
                    if mapped:
                        w_patch = recolor_patch_to_white(patch, mapped)
                        save_crop(img_dir, lbl_dir, f"{stem}_wnat{k}", w_patch, mapped)
                        counts["train_brk_white_native"] += 1
                # Extra red jittered copy
                ox, oy = int(rng.integers(-160, 161)), int(rng.integers(-160, 161))
                patch, mapped = extract_crop(rgb, anchor_x + ox, anchor_y + oy, boxes_px)
                if mapped:
                    dim = np.clip(patch.astype(np.float32) * 0.85, 0, 255).astype(np.uint8)
                    save_crop(img_dir, lbl_dir, f"{stem}_rdim", dim, mapped)
                    counts["train_brk_red_dim"] += 1

        # Hard-negative crops around every reviewed local_negative clutter (tracers, struts, MFDs, orange rocks)
        # ONLY when no positive target falls inside that crop!
        for idx, neg in enumerate(local_negs):
            nx, ny = int(neg["x"]), int(neg["y"])
            ox, oy = int(rng.integers(-100, 101)), int(rng.integers(-100, 101))
            patch, mapped = extract_crop(rgb, nx + ox, ny + oy, boxes_px)
            if not mapped:
                save_crop(img_dir, lbl_dir, f"{stem}_hardneg{idx}", patch, [])
                counts["train_hardneg"] += 1

        # Pure negative crops from combat frames with verified absence of target cues
        if absent_only:
            # 1 center crop + 1 random peripheral crop (covers cockpit struts/MFDs/planets)
            p_center, _ = extract_crop(rgb, WIDTH // 2 + int(rng.integers(-120, 121)), HEIGHT // 2 + int(rng.integers(-100, 101)), [])
            save_crop(img_dir, lbl_dir, f"{stem}_neg_c", p_center, [])
            p_rand, _ = extract_crop(rgb, int(rng.integers(CROP // 2, WIDTH - CROP // 2)), int(rng.integers(CROP // 2, HEIGHT - CROP // 2)), [])
            save_crop(img_dir, lbl_dir, f"{stem}_neg_r", p_rand, [])
            counts["train_absent_neg"] += 2

    yaml_path = out_dir / "dataset.yaml"
    yaml_path.write_text(
        f"path: {out_dir.resolve().as_posix()}\n"
        f"train: images/train\n"
        f"val: images/val\n"
        f"names:\n"
        f"  0: arrow\n"
        f"  1: brackets\n"
    )
    print("Native 512x512 crop dataset prepared:", json.dumps(dict(counts), indent=2), flush=True)
    return yaml_path


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=ROOT / "captures")
    parser.add_argument("--manifest", type=Path, default=ROOT / "captures/hud-detector/comparison/development-labels.csv")
    parser.add_argument("--out", type=Path, default=ROOT / "captures/hud-detector/yolo_crop512")
    parser.add_argument("--model", default=str(ROOT / "captures/hud-detector/yolo/yolo11n.pt"))
    parser.add_argument("--epochs", type=int, default=65)
    parser.add_argument("--batch", type=int, default=32)
    args = parser.parse_args()

    dataset_dir = args.out / "dataset"
    yaml_path = prepare_crop_dataset(args.archive, args.manifest, dataset_dir)

    from ultralytics import YOLO

    model = YOLO(args.model)
    model.train(
        data=str(yaml_path),
        epochs=args.epochs,
        imgsz=CROP,
        batch=args.batch,
        device=0,
        project=str(args.out / "runs"),
        name="hud_crop512",
        exist_ok=True,
        patience=20,
        workers=4,
        seed=7291,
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

    best_pt = args.out / "runs" / "hud_crop512" / "weights" / "best.pt"
    best = YOLO(str(best_pt))
    # Dynamic batch axis lets one ONNX model serve BOTH batch=1 moving-locality crops AND batched full-screen tile sweeps!
    onnx_file = best.export(format="onnx", imgsz=CROP, opset=17, simplify=False, dynamic=True)
    target_onnx = args.out / "hud-yolo11n-crop512.onnx"
    Path(onnx_file).replace(target_onnx)
    print(f"Exported dynamic-batch native crop ONNX: {target_onnx} ({target_onnx.stat().st_size:,} bytes)", flush=True)


if __name__ == "__main__":
    main()
