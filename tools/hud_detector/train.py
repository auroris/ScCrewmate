"""Train on reviewed HUD capture runs and choose a checkpoint using validation runs."""
import argparse
import json
import math
from pathlib import Path

import numpy as np
from PIL import Image
import torch
from torch.nn import functional as F

from data import CUES, HEIGHT, WIDTH, ImageCache, read_labels, selected_channels
from detector import HudDetector, predict, pytorch_inference, tune

PATCH = 144  # Half-resolution feature pixels. The model downsamples by four.
GY, GX = np.ogrid[:PATCH // 4, :PATCH // 4]


class Sampler:
    def __init__(self, rows, cache, seed):
        self.rng = np.random.default_rng(seed)
        self.cache = cache
        self.groups = {(cue, state): [r for r in rows if (r["cue"], r["state"]) == (cue, state)]
                       for cue in CUES for state in ("present", "local_negative", "absent")}

    def example(self, index):
        rng = self.rng
        mode = rng.random()
        cue = CUES[index]
        local = 0.62 <= mode < 0.79
        absent = bool(self.groups[cue, "absent"]) and mode >= 0.79 and rng.random() < 0.85
        state = "local_negative" if local else "present"
        if absent:
            state = "absent"  # Any crop is a negative for this reviewed cue.
        group = self.groups[cue, state]
        row = group[rng.integers(len(group))]
        features = self.cache.get(row["path"], row["frame"])
        px, py = (0, 0) if absent else (row["x"] / 2, row["y"] / 2)
        cx, cy = px, py
        if mode >= 0.79:
            if cue == "arrow" and rng.random() < 0.7:
                angle = rng.uniform(-math.pi, math.pi)
                radius = (rng.normal(63 if row["style"] == "standard" else 101, 5) if absent
                          else rng.uniform(51, 110))
                cx = WIDTH / 4 + radius * math.cos(angle)
                cy = HEIGHT / 4 + radius * math.sin(angle)
            else:
                cx = rng.uniform(0, WIDTH / 2)
                cy = rng.uniform(0, HEIGHT / 2)

        side = round(PATCH * rng.uniform(0.76, 1.67))
        left = round(cx - side / 2 + rng.uniform(-0.22, 0.22) * side)
        top = round(cy - side / 2 + rng.uniform(-0.22, 0.22) * side)
        x0, y0 = max(0, left), max(0, top)
        x1, y1 = min(features.shape[1], left + side), min(features.shape[0], top + side)
        tile = np.zeros((side, side, 3), dtype=np.uint8)
        tile[y0-top:y1-top, x0-left:x1-left] = features[y0:y1, x0:x1]
        tile = np.asarray(Image.fromarray(tile).resize((PATCH, PATCH), Image.Resampling.BILINEAR))
        planes = selected_channels(tile, row["color"], row["color"] == "red" and rng.random() < 0.35)
        px = (px - left + 0.5) * PATCH / side - 0.5
        py = (py - top + 0.5) * PATCH / side - 0.5
        if rng.random() < 0.5:
            planes = planes[:, :, ::-1]
            px = PATCH - 1 - px
        if rng.random() < 0.5:
            planes = planes[:, ::-1, :]
            py = PATCH - 1 - py
        if rng.random() < 0.5:
            planes = planes.transpose(0, 2, 1)
            px, py = py, px

        x, y = round(px / 4), round(py / 4)
        dist_sq = (GX - x) ** 2 + (GY - y) ** 2
        heat = np.zeros((PATCH // 4, PATCH // 4), dtype=np.float32)
        mask = np.ones_like(heat)
        if local:
            mask = (dist_sq <= 20).astype(np.float32)
        elif not absent and 0 <= x < heat.shape[1] and 0 <= y < heat.shape[0]:
            heat = np.exp(-dist_sq / (2 * (1.4 if cue == "arrow" else 1.8) ** 2)).astype(np.float32)
        return planes, heat, mask

    def batch(self, count, device):
        indices = self.rng.integers(len(CUES), size=count)
        planes, heat, mask = zip(*(self.example(i) for i in indices))
        def tensor(values):
            return torch.from_numpy(np.stack(values)).to(device, dtype=torch.float32)
        return tensor(planes) / 255, tensor(heat), tensor(mask), torch.as_tensor(indices, device=device)


def train(archive, steps, batch_size, seed, manifest=None):
    torch.manual_seed(seed)
    torch.set_num_threads(4)
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    rows = read_labels(archive, manifest)
    train_rows = [r for r in rows if r["split"] == "train"]
    validation = [r for r in rows if r["split"] == "validation"]
    output = manifest.parent if manifest else archive / "hud-detector"
    cache = ImageCache(archive)
    cache.prepare(train_rows + validation)
    sampler = Sampler(train_rows, cache, seed)
    model = HudDetector().to(device)
    opt = torch.optim.AdamW(model.parameters(), lr=0.0015)
    history = []
    best = -1.0
    print(f"Training on {device} with {len(train_rows)} labels, validating on {len(validation)}", flush=True)
    for step in range(1, steps + 1):
        inputs, heat, mask, indices = sampler.batch(batch_size, device)
        logits = model(inputs)[torch.arange(batch_size, device=device), indices]
        p = logits.sigmoid()
        positives = heat.eq(1)
        loss = (F.softplus(-logits) * (1 - p).square() * positives
                + F.softplus(logits) * p.square() * (1 - heat).pow(4) * ~positives)
        loss = (loss * mask).sum() / batch_size
        opt.zero_grad(set_to_none=True)
        loss.backward()
        opt.step()
        if step == steps * 2 // 3:
            opt.param_groups[0]["lr"] = 0.0006
        if step % 100 != 0 and step != steps:
            continue
        model.eval()
        validation_predictions = predict(pytorch_inference(model, device), cache, validation)
        thresholds, score = tune(validation_predictions)
        history.append(dict(step=step, mean_validation_f1=score, thresholds=thresholds))
        if score > best:
            best = score
            torch.save(dict(weights=model.state_dict(), thresholds=thresholds, step=step, seed=seed),
                       output / "hud-markers.pt")
        print(f"Step {step:4d}  loss {loss.item():.3f}  validation F1 {score:.3f}  {thresholds}", flush=True)
        model.train()
    (output / "training.json").write_text(json.dumps(dict(steps=steps, batch_size=batch_size, seed=seed,
                                                          device=str(device), history=history), indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=Path("captures"))
    parser.add_argument("--manifest", type=Path, help="Reviewed labels CSV; model outputs are written beside it.")
    parser.add_argument("--steps", type=int, default=1800)
    parser.add_argument("--batch-size", type=int, default=32)
    parser.add_argument("--seed", type=int, default=7291)
    args = parser.parse_args()
    train(args.archive, args.steps, args.batch_size, args.seed, args.manifest)
