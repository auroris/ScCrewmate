"""Small point detector for the two selected-contact HUD glyphs in Star Citizen."""
import math

import numpy as np
import torch
from torch import nn

from data import CUES, HEIGHT, STRIDE, WIDTH, selected_channels


class HudDetector(nn.Module):
    def __init__(self):
        super().__init__()
        layers = []
        channels = 2
        for out_channels, kernel, stride, dilation in (
            (12, 5, 2, 1), (24, 3, 2, 1), (32, 3, 1, 1),
            (32, 3, 1, 2), (32, 3, 1, 4), (32, 3, 1, 6), (24, 3, 1, 1),
        ):
            layers.extend((nn.Conv2d(channels, out_channels, kernel, stride,
                                     padding=(kernel // 2) * dilation, dilation=dilation, bias=False),
                           nn.BatchNorm2d(out_channels), nn.ReLU()))
            channels = out_channels
        self.features = nn.Sequential(*layers)
        self.head = nn.Conv2d(channels, len(CUES), 1)
        nn.init.constant_(self.head.bias, -3.0)

    def forward(self, image):
        return self.head(self.features(image))


CELL_Y, CELL_X = np.ogrid[:HEIGHT // STRIDE, :WIDTH // STRIDE]
RADIUS = np.hypot(CELL_X * STRIDE - WIDTH / 2, CELL_Y * STRIDE - HEIGHT / 2)
ARROW_ORBIT = (RADIUS >= 88) & (RADIUS <= 240)


def candidates(logits):
    result = {}
    for index, cue in enumerate(CUES):
        grid = logits[index]
        if cue == "arrow":
            grid = np.where(ARROW_ORBIT, grid, -np.inf)
        y, x = np.unravel_index(int(grid.argmax()), grid.shape)
        logit = float(np.clip(grid[y, x], -80, 80))
        score = 1 / (1 + math.exp(-logit))
        result[cue] = (score, int(x) * STRIDE, int(y) * STRIDE)
    return result


def pytorch_inference(model, device):
    @torch.no_grad()
    def forward(planes):
        image = torch.from_numpy(planes).unsqueeze(0).to(device, dtype=torch.float32) / 255
        return model(image)[0].cpu().numpy()
    return forward


def predict(infer, cache, rows):
    results = []
    last = {}
    for row in rows:
        key = (row["path"], row["frame"], row["color"])
        if key not in last:
            features = cache.get(*key[:2])
            planes = selected_channels(features, key[2])
            last[key] = candidates(infer(planes))
        score, x, y = last[key][row["cue"]]
        radius_error = angle_error = pixel_error = None
        located = False
        if row["state"] == "present":
            pixel_error = math.hypot(x - row["x"], y - row["y"])
            if row["cue"] == "arrow":
                dx, dy = x - WIDTH / 2, y - HEIGHT / 2
                tx, ty = row["x"] - WIDTH / 2, row["y"] - HEIGHT / 2
                angle_error = abs((math.degrees(math.atan2(dy, dx) - math.atan2(ty, tx)) + 180) % 360 - 180)
                radius_error = abs(math.hypot(dx, dy) - math.hypot(tx, ty))
                located = angle_error <= 12 and radius_error <= 36
            else:
                located = pixel_error <= 24
        results.append(dict(**row, score=score, predicted_x=x, predicted_y=y,
                            error_px=pixel_error, angle_deg=angle_error, radial_error_px=radius_error,
                            localized=located))
    return results


def outcome(row, threshold):
    if row["score"] < threshold:
        return "miss" if row["state"] == "present" else "absent"
    if row["state"] == "absent":
        return "false_alarm"
    return "found" if row["localized"] else "wrong_location"


def metrics(rows, threshold):
    counts = dict.fromkeys(("found", "miss", "wrong_location", "false_alarm", "absent"), 0)
    for row in rows:
        counts[outcome(row, threshold)] += 1
    found = counts["found"]
    emitted = found + counts["wrong_location"] + counts["false_alarm"]
    present = found + counts["miss"] + counts["wrong_location"]
    precision, recall = found / max(1, emitted), found / max(1, present)
    below = sum(r["localized"] and r["score"] < threshold for r in rows)
    return dict(**counts, present=present, correct_peak_below_threshold=below, precision=precision, recall=recall,
                f1=(2 * precision * recall / (precision + recall)) if found else 0.0)


def tune(validation):
    thresholds = {}
    scores = []
    for cue in CUES:
        rows = [r for r in validation if r["cue"] == cue]
        options = []
        for t in np.arange(0.03, 1.0, 0.01):
            m = metrics(rows, float(t))
            options.append((m["f1"], m["precision"], float(t)))
        f1, _, threshold = max(options)
        thresholds[cue] = round(threshold, 2)
        scores.append(f1)
    return thresholds, sum(scores) / len(scores)
