"""Read reviewed Star Citizen HUD points and local BGRA recordings."""
import csv
import struct
from functools import lru_cache
from pathlib import Path

import numpy as np
from PIL import Image

CUES = ("arrow", "brackets")
WIDTH, HEIGHT = 1920, 1080
STRIDE = 8  # Native pixels per output cell.


def read_labels(archive, manifest=None):
    with (manifest or archive / "hud-detector" / "labels.csv").open(newline="") as stream:
        rows = list(csv.DictReader(stream))
    for row in rows:
        row["frame"] = int(row["frame"])
        for key in ("x", "y"):
            row[key] = int(row[key]) if row[key] else None
    # Adjacent screenshots from the same capture session belong to one split.
    groups = {}
    for row in rows:
        path = Path(row["path"])
        group = path if path.suffix == ".bgr" else path.parent
        if groups.setdefault(group, row["split"]) != row["split"]:
            raise ValueError(f"Run occurs in more than one split: {group}")
    return rows


def read_image(archive, row):
    path = archive / row["path"]
    if path.suffix != ".bgr":
        with Image.open(path) as image:
            return image.convert("RGB")
    size = WIDTH * HEIGHT * 4
    with path.open("rb") as stream:
        stream.seek((row["frame"] - 1) * (size + 16))
        width, height, _ = struct.unpack("<iiq", stream.read(16))
        if (width, height) != (WIDTH, HEIGHT):
            raise ValueError(f"Unexpected recorded frame size: {width} x {height}")
        return Image.frombytes("RGB", (width, height), stream.read(size), "raw", "BGRX")


def image_features(image):
    if image.size != (WIDTH, HEIGHT):
        raise ValueError("The experiment expects the agent's 1080p captures")
    red, green, blue = map(np.asarray, image.split())
    other = np.maximum(green, blue)
    red_ink = red - np.minimum(red, other)
    low = np.minimum(np.minimum(red, green), blue)
    high = np.maximum(red, other)
    white_ink = low - np.minimum(low, high - low)

    def half_max(channel):
        top = np.maximum(channel[::2, ::2], channel[::2, 1::2])
        bottom = np.maximum(channel[1::2, ::2], channel[1::2, 1::2])
        return np.maximum(top, bottom, out=top)

    gray = np.asarray(image.convert("L").resize((WIDTH // 2, HEIGHT // 2), Image.Resampling.BOX))
    return np.stack((half_max(red_ink), half_max(white_ink), gray), axis=2)


def selected_channels(features, color, simulate_white=False):
    red, white, gray = (features[:, :, i] for i in range(3))
    if simulate_white:
        # Preserve bright neutral HUD clutter when augmenting a red glyph as white.
        return np.stack((np.maximum(red, white), np.maximum(gray, red)))
    return np.stack((red if color == "red" else white, gray))


class ImageCache:
    def __init__(self, archive):
        self.archive = archive
        self.directory = archive / "hud-detector" / "features"
        self.directory.mkdir(exist_ok=True)

    @lru_cache(maxsize=512)
    def get(self, path, frame):
        stem = Path(path).parent.name + "-" + Path(path).stem + "-" + str(frame)
        cached = self.directory / (stem + ".npy")
        if not cached.exists():
            image = read_image(self.archive, {"path": path, "frame": frame})
            np.save(cached, image_features(image))
        return np.load(cached, mmap_mode="r")

    def prepare(self, rows):
        for row in rows:
            self.get(row["path"], row["frame"])
