"""Shared helpers for indexing, curating and freezing the YOLO HUD training archive.

Everything here only reads ``captures/``. Generated files go to ``captures/datasets/``.
"""
from __future__ import annotations

import bisect
import csv
import hashlib
import json
import math
import re
import struct
import sys
from collections import defaultdict
from pathlib import Path

import numpy as np

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools" / "hud_detector"))
sys.path.insert(0, str(ROOT / "tools" / "hud_detector" / "yolo"))

from data import HEIGHT, WIDTH  # noqa: E402

ARCHIVE = ROOT / "captures"
DATASETS = ARCHIVE / "datasets"
REGRESSION_JSON = ROOT / "tools" / "hud_detector" / "regression_set.json"
REGRESSION_IMAGES = DATASETS / "regression-set" / "images"
COMMITTED_MODEL = ROOT / "src" / "StarCitizen.Crewmate.Agent" / "models" / "hud-yolo11n-crop512.onnx"
YOLO_THRESHOLDS_SOURCE = ROOT / "src" / "StarCitizen.Crewmate.Core" / "TurretHud.Yolo.cs"

PNG_RE = re.compile(r"^frame-(\d+)-([a-z]+)\.png$")
# Higher weight = harder or rarer evidence for the detector.
CATEGORY_WEIGHT = {"lost": 3.0, "jump": 2.0, "acquired": 2.5, "unseen": 2.0, "tracked": 1.5, "combat": 1.0, "idle": 1.0}
# Runs mined by train_native_crop_v2.py for the committed model (its hard-coded list).
V2_MINED_RUN_TAGS = ("014348", "012549", "012910", "004157")
# Run held out from v2 training entirely.
V2_HOLDOUT_RUN_TAGS = ("040731",)
# Reviewed label files and the splits they contain.
REVIEWED_LABEL_FILES = (
    Path("hud-detector") / "labels.csv",
    Path("hud-detector") / "comparison" / "development-labels.csv",
    Path("hud-detector") / "comparison" / "final-labels.csv",
)
# Sight scale of runs logged before the diagnostic JSONL existed (CSV only), where it is known.
KNOWN_RUN_SCALES = {"004157": 1.0}  # Arena Commander 1.0x run that train_native_crop_v2 mines at 1.0x
NEAR_NEURAL_FRAMES = 5
PHASH_BYTES = 32  # 16 x 16 difference hash


def run_tag(name: str) -> str:
    """turret-20261129-014348-6023752Z-production -> 014348 (the tag train_native_crop_v2 uses)."""
    parts = name.split("-")
    return parts[2] if len(parts) > 2 and parts[0] == "turret" else name


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def dhash_gray(gray: np.ndarray) -> str:
    """256-bit difference hash of a grayscale image (hex)."""
    import cv2

    small = cv2.resize(gray, (17, 16), interpolation=cv2.INTER_AREA).astype(np.int16)
    bits = (small[:, 1:] > small[:, :-1]).flatten()
    return np.packbits(bits).tobytes().hex()


def dhash_png(path: Path) -> str:
    import cv2

    data = np.fromfile(str(path), dtype=np.uint8)  # np.fromfile + imdecode tolerates any path characters
    gray = cv2.imdecode(data, cv2.IMREAD_GRAYSCALE)
    if gray is None:
        raise ValueError(f"cannot decode {path}")
    return dhash_gray(gray)


def dhash_rgb(rgb: np.ndarray) -> str:
    import cv2

    return dhash_gray(cv2.cvtColor(np.ascontiguousarray(rgb), cv2.COLOR_RGB2GRAY))


def phash_matrix(hashes: list[str]) -> np.ndarray:
    """(N, 32) uint8 matrix for vectorised Hamming distances."""
    if not hashes:
        return np.zeros((0, PHASH_BYTES), dtype=np.uint8)
    return np.frombuffer(bytes.fromhex("".join(hashes)), dtype=np.uint8).reshape(len(hashes), PHASH_BYTES)


def hamming_to_many(one: str, many: np.ndarray) -> np.ndarray:
    if len(many) == 0:
        return np.zeros(0, dtype=np.int32)
    a = np.frombuffer(bytes.fromhex(one), dtype=np.uint8)
    return np.unpackbits(np.bitwise_xor(many, a), axis=1).sum(axis=1)


def to_int(value) -> int | None:
    if value is None or value == "":
        return None
    try:
        return int(round(float(value)))
    except ValueError:
        return None


def to_float(value) -> float | None:
    if value is None or value == "":
        return None
    try:
        return float(value)
    except ValueError:
        return None


def to_bool(value) -> bool:
    return str(value).strip().lower() in ("true", "1")


def scale_bucket(scale: float | None) -> str:
    if scale is None:
        return "unknown"
    if scale < 1.1:
        return "1.0x"
    if 1.5 <= scale <= 1.7:
        return "1.6x"
    return "zoom"


def bgr_frame_bytes(path: Path, frame: int) -> bytes:
    """The 16-byte header plus pixels of one frame of a raw .bgr recording (1-based frame)."""
    size = WIDTH * HEIGHT * 4 + 16
    with path.open("rb") as stream:
        stream.seek((frame - 1) * size)
        data = stream.read(size)
    if len(data) != size:
        raise ValueError(f"{path} has no frame {frame}")
    width, height, _ = struct.unpack("<iiq", data[:16])
    if (width, height) != (WIDTH, HEIGHT):
        raise ValueError(f"unexpected recorded frame size {width} x {height}")
    return data


def read_rgb(archive: Path, rel_path: str, frame: int) -> np.ndarray:
    from data import read_image

    return np.asarray(read_image(archive, {"path": rel_path, "frame": frame}))


def read_reviewed_labels(archive: Path) -> list[dict]:
    """Every reviewed label row, tagged with the file it came from."""
    rows: list[dict] = []
    for rel in REVIEWED_LABEL_FILES:
        path = archive / rel
        if not path.exists():
            continue
        with path.open(newline="", encoding="utf-8") as stream:
            for row in csv.DictReader(stream):
                row = dict(row)
                row["frame"] = int(row["frame"])
                row["x"] = to_int(row.get("x"))
                row["y"] = to_int(row.get("y"))
                row["source_file"] = rel.as_posix()
                rows.append(row)
    return rows


def label_group(rel_path: str) -> str:
    path = Path(rel_path)
    return path.as_posix() if path.suffix == ".bgr" else path.parent.as_posix()


def reviewed_eval_groups(archive: Path) -> set[str]:
    """Run folders / recordings that any reviewed label file uses for validation, sequence or test."""
    return {label_group(r["path"]) for r in read_reviewed_labels(archive) if r.get("split") not in ("train", None, "")}


def reviewed_train_groups(archive: Path) -> set[str]:
    return {label_group(r["path"]) for r in read_reviewed_labels(archive) if r.get("split") == "train"}


def summarise_labels(rows: list[dict]) -> str:
    parts = []
    for r in sorted(rows, key=lambda r: (r["cue"], r["state"])):
        point = f"@{r['x']},{r['y']}" if r["x"] is not None else ""
        parts.append(f"{r.get('split', '')}:{r['cue']}:{r['state']}{point}")
    return ";".join(parts)


def load_run_frames(run_dir: Path, frames: set[int]) -> tuple[dict[int, dict], list[int]]:
    """Merge the run CSV and diagnostic JSONL for the requested frames.

    Streams both files. Returns (frame -> metadata, sorted list of frames where YOLO supplied the cue).
    """
    meta: dict[int, dict] = defaultdict(dict)
    neural_frames: list[int] = []
    csv_path = run_dir.with_suffix(".csv")
    if csv_path.exists():
        with csv_path.open(newline="", encoding="utf-8", errors="replace") as stream:
            for row in csv.DictReader(stream):
                f = to_int(row.get("frame"))
                if f is None or f not in frames:
                    continue
                m = meta[f]
                m["ring"] = row.get("ring") or ""
                m["cue"] = row.get("cue") or ""
                m["sx"], m["sy"] = to_int(row.get("sight_x_px")), to_int(row.get("sight_y_px"))
                m["tx"], m["ty"] = to_int(row.get("target_dx_px")), to_int(row.get("target_dy_px"))
                m["ux"], m["uy"] = to_float(row.get("stick_x")), to_float(row.get("stick_y"))
                m["color"] = (row.get("marker_color") or "").lower()
                m["steering"] = row.get("steering") or ""
                m["continued_box"] = to_bool(row.get("continued_box"))
                m["panel_confirmed_box"] = to_bool(row.get("panel_confirmed_box"))
                m["temporal_box"] = to_bool(row.get("temporal_box"))
                m["elapsed_ms"] = to_float(row.get("elapsed_ms"))
    diag_path = run_dir.parent / f"{run_dir.name}-diag.jsonl"
    if diag_path.exists():
        with diag_path.open(encoding="utf-8", errors="replace") as stream:
            for line in stream:
                if not line.startswith('{"f"'):
                    continue
                try:
                    r = json.loads(line)
                except json.JSONDecodeError:
                    continue
                f = int(r["f"])
                if r.get("neural"):
                    neural_frames.append(f)
                if f not in frames:
                    continue
                m = meta[f]
                m["has_diag"] = True
                m["ring"] = r.get("ring") or m.get("ring", "")
                m["cue"] = r.get("cue") or m.get("cue", "")
                m["neural"] = bool(r.get("neural"))
                m["limit"] = bool(r.get("limit"))
                m["scale"] = to_float(r.get("scale"))
                for key in ("sx", "sy", "tx", "ty"):
                    m[key] = r.get(key)
                m["ux"], m["uy"] = to_float(r.get("ux")), to_float(r.get("uy"))
    neural_frames.sort()
    return dict(meta), neural_frames


def nearest_distance(sorted_frames: list[int], frame: int) -> int | None:
    if not sorted_frames:
        return None
    i = bisect.bisect_left(sorted_frames, frame)
    best = None
    for j in (i - 1, i):
        if 0 <= j < len(sorted_frames):
            d = abs(sorted_frames[j] - frame)
            best = d if best is None else min(best, d)
    return best


def read_csv_rows(path: Path) -> list[dict]:
    with path.open(newline="", encoding="utf-8") as stream:
        return list(csv.DictReader(stream))


def write_csv_rows(path: Path, rows: list[dict], fields: list[str]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    with tmp.open("w", newline="", encoding="utf-8") as stream:
        writer = csv.DictWriter(stream, fieldnames=fields, extrasaction="ignore")
        writer.writeheader()
        for row in rows:
            writer.writerow({k: ("" if row.get(k) is None else row.get(k)) for k in fields})
    tmp.replace(path)


def assign_role(row: dict) -> tuple[str, float | None, float | None]:
    """Mirror train_native_crop_v2.mine_live_run_diag's candidate rules.

    Returns (role, label_x, label_y). Roles: bracket, arrow, redbar_neg, idle_neg, none.
    Bracket coordinates are the rule-measured box centre; arrows are snapped from pixels at train time.
    """
    if to_bool(row.get("neural")):
        return "none", None, None  # YOLO-supplied positions would be circular pseudo-labels
    cue, ring = row.get("cue", ""), row.get("ring", "")
    sx, sy, tx, ty = (to_int(row.get(k)) for k in ("sx", "sy", "tx", "ty"))
    if row.get("category") == "jump":
        # A large stick step between two box readings: often a misread box, so not a trustworthy label.
        return "none", None, None
    if cue == "Brackets" and sx is not None and tx is not None and sy is not None and ty is not None:
        gx, gy = 960 + sx + tx, 540 + sy + ty
        if 40 <= gx <= WIDTH - 40 and 40 <= gy <= HEIGHT - 40:
            return "bracket", float(gx), float(gy)
        return "none", None, None
    if cue == "DirectionArrow" and sx is not None and sy is not None and sy < 150:
        # The arrow is snapped to the ring radius for the sight scale; without the scale it can snap to clutter.
        if to_float(row.get("scale")) is not None and to_float(row.get("ux")) is not None and to_float(row.get("uy")) is not None:
            return "arrow", None, None
        return "none", None, None
    if sx is not None and sy is not None and sy >= 170 and cue != "Brackets":
        return "redbar_neg", float(960 + sx), float(540 + sy)
    if ring == "Idle" and cue == "None":
        return "idle_neg", None, None
    return "none", None, None


def stratum_key(row: dict, role: str) -> str:
    color = row.get("color") or "unknown"
    return f"{role}|{row.get('category', '?')}|{scale_bucket(to_float(row.get('scale')))}|{color}"


def priority(row: dict) -> float:
    score = CATEGORY_WEIGHT.get(row.get("category", ""), 1.0)
    near = to_int(row.get("near_neural"))
    if near is not None and near <= NEAR_NEURAL_FRAMES:
        score += 1.5  # the rules reader needed YOLO within a few frames: a hard neighbourhood
    if to_bool(row.get("limit")):
        score += 1.0
    if to_bool(row.get("temporal_box")) or to_bool(row.get("continued_box")):
        score += 1.0
    if to_bool(row.get("panel_confirmed_box")):
        score += 0.5
    if to_bool(row.get("disagreement")):
        score += 2.0
    return round(score, 2)


def arrow_bearing_deg(x: float, y: float) -> float:
    return math.degrees(math.atan2(y - HEIGHT / 2, x - WIDTH / 2))
