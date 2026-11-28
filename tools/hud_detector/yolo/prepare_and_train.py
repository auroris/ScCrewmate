"""Prepare a split-safe YOLO11n dataset from the reviewed Star Citizen HUD archive and train on GPU."""
from __future__ import annotations

import argparse
import json
import sys
from collections import defaultdict
from pathlib import Path

import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools" / "hud_detector"))
from data import HEIGHT, WIDTH, read_image, read_labels  # noqa: E402

CLASSES = ("arrow", "brackets")
CLASS_ID = {name: idx for idx, name in enumerate(CLASSES)}


def estimate_bracket_box(rgb: np.ndarray, cx: int, cy: int, color: str, style: str) -> tuple[float, float]:
    """Estimate tight bounding box (w, h) around the four corner brackets in native 1080p pixels."""
    half = 135 if style == "enlarged" else 105
    x0, x1 = max(0, cx - half), min(WIDTH, cx + half)
    y0, y1 = max(0, cy - half), min(HEIGHT, cy + half)
    patch = rgb[y0:y1, x0:x1].astype(np.int16)
    r, g, b = patch[:, :, 0], patch[:, :, 1], patch[:, :, 2]
    if color == "red":
        mask = (r > 65) & (r > g + 30) & (r > b + 25)
    else:
        lo = np.minimum(np.minimum(r, g), b)
        hi = np.maximum(np.maximum(r, g), b)
        mask = (lo >= 140) & (hi - lo <= 38)
    ys, xs = np.nonzero(mask)
    if len(xs) >= 12:
        dx = np.abs((xs + x0) - cx)
        dy = np.abs((ys + y0) - cy)
        # Use 92nd percentile to ignore lone distant tracers while capturing all four corners.
        rx = float(np.percentile(dx, 92)) + 10.0
        ry = float(np.percentile(dy, 92)) + 10.0
        w = float(np.clip(2.0 * rx, 46.0, 240.0))
        h = float(np.clip(2.0 * ry, 46.0, 220.0))
        return w, h
    default = 92.0 if style == "enlarged" else 72.0
    return default, default


def box_for_label(rgb: np.ndarray, row: dict) -> tuple[float, float, float, float]:
    cx, cy = float(row["x"]), float(row["y"])
    if row["cue"] == "arrow":
        side = 52.0 if row["style"] == "enlarged" else 38.0
        w = h = side
    else:
        w, h = estimate_bracket_box(rgb, int(cx), int(cy), row["color"], row["style"])
    # Clamp inside image bounds
    x0 = max(0.0, cx - w / 2)
    y0 = max(0.0, cy - h / 2)
    x1 = min(float(WIDTH), cx + w / 2)
    y1 = min(float(HEIGHT), cy + h / 2)
    return (x0 + x1) / 2 / WIDTH, (y0 + y1) / 2 / HEIGHT, (x1 - x0) / WIDTH, (y1 - y0) / HEIGHT


def synthesize_white_and_scaled(
    rgb: np.ndarray,
    boxes: list[tuple[int, float, float, float, float]],
    scale: float,
) -> tuple[np.ndarray, list[tuple[int, float, float, float, float]]]:
    """
    Create a realistic white-HUD / smaller-scale training copy from a red enlarged training frame.
    Recolors red HUD ink near labeled markers to neutral white/silver while keeping background clutter intact,
    and rescales around screen center to bridge the enlarged-red -> standard-white domain gap.
    """
    out = rgb.copy()
    arr = out.astype(np.int16)
    r, g, b = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2]
    other = np.maximum(g, b)
    red_excess = np.maximum(0, r - other)

    # Recolor red marker strokes inside a generous ROI around each labeled cue to realistic bright white/gray.
    for cls_id, xc, yc, wn, hn in boxes:
        cx, cy = int(round(xc * WIDTH)), int(round(yc * HEIGHT))
        rx = int(round(wn * WIDTH * 0.85)) + 24
        ry = int(round(hn * HEIGHT * 0.85)) + 24
        x0, x1 = max(0, cx - rx), min(WIDTH, cx + rx)
        y0, y1 = max(0, cy - ry), min(HEIGHT, cy + ry)
        sub_r = r[y0:y1, x0:x1]
        sub_g = g[y0:y1, x0:x1]
        sub_b = b[y0:y1, x0:x1]
        sub_ex = red_excess[y0:y1, x0:x1]
        mask = (sub_r > 58) & (sub_ex > 24)
        if np.any(mask):
            # Map red ink strength cleanly to luminous white/silver (preserving anti-aliased edges).
            white_val = np.clip(sub_r * 1.12 + 25, 110, 245).astype(np.uint8)
            patch = out[y0:y1, x0:x1]
            patch[mask, 0] = white_val[mask]
            patch[mask, 1] = white_val[mask]
            patch[mask, 2] = white_val[mask]
            out[y0:y1, x0:x1] = patch

    if abs(scale - 1.0) < 1e-3:
        return out, boxes

    nw, nh = int(round(WIDTH * scale)), int(round(HEIGHT * scale))
    resized = np.asarray(Image.fromarray(out).resize((nw, nh), Image.Resampling.BILINEAR))
    # Pad around screen center with edge-replicated dark space background so HUD orbit matches standard scale.
    canvas = np.zeros((HEIGHT, WIDTH, 3), dtype=np.uint8)
    ox, oy = (WIDTH - nw) // 2, (HEIGHT - nh) // 2
    canvas[oy : oy + nh, ox : ox + nw] = resized
    # Fill borders with mirrored/tiled edge strips instead of harsh black rectangles.
    if oy > 0:
        canvas[:oy, ox : ox + nw] = resized[0:1, :]
        canvas[oy + nh :, ox : ox + nw] = resized[-1:, :]
    if ox > 0:
        canvas[:, :ox] = canvas[:, ox : ox + 1]
        canvas[:, ox + nw :] = canvas[:, ox + nw - 1 : ox + nw]

    scaled_boxes = []
    for cls_id, xc, yc, wn, hn in boxes:
        sxc = (xc * nw + ox) / WIDTH
        syc = (yc * nh + oy) / HEIGHT
        swn = wn * scale
        shn = hn * scale
        if 0.0 < sxc < 1.0 and 0.0 < syc < 1.0:
            scaled_boxes.append((cls_id, sxc, syc, swn, shn))
    return canvas, scaled_boxes


def write_sample(img_dir: Path, lbl_dir: Path, stem: str, rgb: np.ndarray, boxes: list[tuple]) -> None:
    # Lossless PNG preserves 1-pixel red/white HUD strokes without JPEG 4:2:0 chroma blur.
    Image.fromarray(rgb).save(img_dir / f"{stem}.png", compress_level=1)
    lines = [f"{cls} {xc:.6f} {yc:.6f} {w:.6f} {h:.6f}" for cls, xc, yc, w, h in boxes]
    (lbl_dir / f"{stem}.txt").write_text("\n".join(lines) + ("\n" if lines else ""))


def prepare_dataset(archive: Path, manifest: Path, out_dir: Path) -> Path:
    rows = read_labels(archive, manifest)
    by_frame: dict[tuple[str, str, int], list[dict]] = defaultdict(list)
    for row in rows:
        if row["split"] not in ("train", "validation"):
            continue
        by_frame[(row["split"], row["path"], row["frame"])].append(row)

    # Clear previous dataset directory so stale .jpg files don't mix with lossless .png files.
    import shutil
    if out_dir.exists():
        shutil.rmtree(out_dir)

    for split_name in ("train", "val"):
        (out_dir / "images" / split_name).mkdir(parents=True, exist_ok=True)
        (out_dir / "labels" / split_name).mkdir(parents=True, exist_ok=True)

    counts = defaultdict(int)
    rng = np.random.default_rng(7291)

    for (split, path, frame_num), group in sorted(by_frame.items()):
        target_split = "train" if split == "train" else "val"
        img_dir = out_dir / "images" / target_split
        lbl_dir = out_dir / "labels" / target_split

        image = read_image(archive, {"path": path, "frame": frame_num})
        rgb = np.asarray(image)
        positives = [r for r in group if r["state"] == "present"]
        absent_only = not positives and any(r["state"] in ("absent", "local_negative") for r in group)

        boxes = []
        for r in positives:
            xc, yc, w, h = box_for_label(rgb, r)
            boxes.append((CLASS_ID[r["cue"]], xc, yc, w, h))

        stem = f"{Path(path).parent.name}_{Path(path).stem}_f{frame_num:06d}"
        if boxes or absent_only:
            write_sample(img_dir, lbl_dir, stem, rgb, boxes)
            counts[f"{target_split}_orig_pos" if boxes else f"{target_split}_orig_neg"] += 1

        # Training-only augmentation:
        # In Star Citizen, ship corners keep NATIVE 1.0x pixel size on both standard & enlarged sights,
        # while the bearing arrow shrinks to 0.625x on the standard sight.
        if split == "train" and boxes:
            has_brackets = any(b[0] == CLASS_ID["brackets"] for b in boxes)
            has_arrow = any(b[0] == CLASS_ID["arrow"] for b in boxes)

            # 1. Native 1.0x white-recolored copy for ALL brackets (and half of arrows): matches real white brackets!
            if has_brackets or rng.random() < 0.5:
                w_rgb, w_boxes = synthesize_white_and_scaled(rgb, boxes, scale=1.0)
                write_sample(img_dir, lbl_dir, f"{stem}_white_native", w_rgb, w_boxes)
                counts["train_aug_white_native"] += 1

            # 2. Standard 0.625x white-recolored copy for arrows (matches standard white HUD orbit & arrow scale).
            if has_arrow:
                w_std_rgb, w_std_boxes = synthesize_white_and_scaled(rgb, boxes, scale=0.625)
                write_sample(img_dir, lbl_dir, f"{stem}_white_std", w_std_rgb, w_std_boxes)
                counts["train_aug_white_std"] += 1

            # 3. Extra native-scale copy with slight brightness/dimming for brackets to balance 56 brackets vs 200 arrows.
            if has_brackets:
                dim_rgb = np.clip(rgb.astype(np.float32) * 0.85, 0, 255).astype(np.uint8)
                write_sample(img_dir, lbl_dir, f"{stem}_red_dim", dim_rgb, boxes)
                counts["train_aug_red_dim"] += 1
                w_dim_rgb, w_dim_boxes = synthesize_white_and_scaled(dim_rgb, boxes, scale=1.0)
                write_sample(img_dir, lbl_dir, f"{stem}_white_dim", w_dim_rgb, w_dim_boxes)
                counts["train_aug_white_dim"] += 1

    yaml_path = out_dir / "dataset.yaml"
    yaml_path.write_text(
        f"path: {out_dir.resolve().as_posix()}\n"
        f"train: images/train\n"
        f"val: images/val\n"
        f"names:\n"
        f"  0: arrow\n"
        f"  1: brackets\n"
    )
    print("Dataset prepared:", json.dumps(dict(counts), indent=2), flush=True)
    return yaml_path


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=ROOT / "captures")
    parser.add_argument("--manifest", type=Path, default=ROOT / "captures/hud-detector/comparison/development-labels.csv")
    parser.add_argument("--out", type=Path, default=ROOT / "captures/hud-detector/yolo")
    parser.add_argument("--model", default="yolo11n.pt")
    parser.add_argument("--epochs", type=int, default=65)
    parser.add_argument("--imgsz", type=int, default=1280)
    parser.add_argument("--batch", type=int, default=8)
    args = parser.parse_args()

    dataset_dir = args.out / "dataset"
    yaml_path = prepare_dataset(args.archive, args.manifest, dataset_dir)

    from ultralytics import YOLO

    model = YOLO(args.model)
    model.train(
        data=str(yaml_path),
        epochs=args.epochs,
        imgsz=args.imgsz,
        batch=args.batch,
        device=0,
        project=str(args.out / "runs"),
        name="hud_yolo11n_1280",
        exist_ok=True,
        patience=20,
        workers=4,
        seed=7291,
        mosaic=0.3,
        mixup=0.0,
        erasing=0.0,
        fliplr=0.5,
        flipud=0.5,
        degrees=0.0,
        scale=0.20,
        translate=0.1,
        hsv_h=0.008,
        hsv_s=0.25,
        hsv_v=0.25,
        verbose=True,
    )

    best_pt = args.out / "runs" / "hud_yolo11n_1280" / "weights" / "best.pt"
    best = YOLO(str(best_pt))
    onnx_file = best.export(format="onnx", imgsz=(736, 1280), opset=17, simplify=False, dynamic=False)
    target_onnx = args.out / "hud-yolo11n.onnx"
    Path(onnx_file).replace(target_onnx)
    print(f"Exported ONNX: {target_onnx} ({target_onnx.stat().st_size:,} bytes)", flush=True)


if __name__ == "__main__":
    main()
