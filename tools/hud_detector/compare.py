"""Compare the model, live HUD reader and their combination on separate Star Citizen capture runs."""

import argparse
import csv
import hashlib
import json
import math
import subprocess
from collections import Counter, defaultdict
from pathlib import Path

import numpy as np
import onnxruntime as ort
import torch
from data import CUES, HEIGHT, WIDTH, ImageCache, read_labels, selected_channels
from detector import HudDetector, candidates

HERE = Path(__file__).resolve().parent
REPLAY = HERE / "Replay" / "bin" / "Release" / "net11.0-windows" / "HudReplay.dll"
METHODS = ("heuristic", "model", "hybrid")


def read_csv(path):
    with path.open(newline="") as stream:
        return list(csv.DictReader(stream))


def group(path):
    p = Path(path)
    return p.name if p.suffix == ".bgr" else p.parent.name


def frame_list(archive, labels):
    groups = defaultdict(list)
    for row in labels:
        groups[group(row["path"])].append(row)
    for run, rows in sorted(groups.items()):
        colors = {r["color"] for r in rows}
        if len(colors) != 1:
            raise ValueError(f"Expected one manually selected color in {run}")
        color = colors.pop()
        path = Path(rows[0]["path"])
        if path.suffix == ".bgr":
            size = 16 + WIDTH * HEIGHT * 4
            length = (archive / path).stat().st_size
            if length % size:
                raise ValueError(f"Incomplete recording {path}")
            for index in range(length // size):
                yield {"path": path.as_posix(), "frame": index + 1, "color": color, "elapsed_ms": 0, "run": run}
        elif path.parts[0] == "runs":
            directory = archive / path.parent
            times = {
                int(r["frame"]): float(r["elapsed_ms"])
                for r in read_csv(directory.with_suffix(".csv"))
                if r["frame"]
            }
            for p in sorted(directory.glob("frame-*.png")):
                index = int(p.stem.split("-")[1])
                yield {
                    "path": p.relative_to(archive).as_posix(),
                    "frame": index,
                    "color": color,
                    "elapsed_ms": times[index],
                    "run": run,
                }
        else:
            for path, index in sorted({(r["path"], r["frame"]) for r in rows}):
                yield {"path": path, "frame": index, "color": color, "elapsed_ms": 0, "run": run}


def observations(archive, directory, labels, phase):
    model_path = directory / "hud-markers.onnx"
    if phase == "validation":
        saved = torch.load(directory / "hud-markers.pt", map_location="cpu", weights_only=True)
        model = HudDetector().eval()
        model.load_state_dict(saved["weights"])
        torch.onnx.export(
            model,
            torch.zeros(1, 2, HEIGHT // 2, WIDTH // 2),
            str(model_path),
            opset_version=17,
            input_names=["hud"],
            output_names=["point_logits"],
            dynamo=False,
        )
    providers = ["CPUExecutionProvider"]
    if torch.cuda.is_available() and "CUDAExecutionProvider" in ort.get_available_providers():
        providers.insert(0, ("CUDAExecutionProvider", {"use_tf32": "0"}))
    options = ort.SessionOptions()
    options.intra_op_num_threads = 4
    session = ort.InferenceSession(str(model_path), sess_options=options, providers=providers)
    cache = ImageCache(archive)
    frames = list(frame_list(archive, labels))
    request, response = (directory / f"{phase}-{tag}.jsonl" for tag in ("input", "replay"))
    with request.open("w") as writer:
        for row in frames:
            planes = selected_channels(cache.get(row["path"], row["frame"]), row["color"])
            input_tensor = planes[None].astype(np.float32) / 255
            row["model"] = candidates(session.run(None, {"hud": input_tensor})[0][0])
            _, x, y = row["model"]["brackets"]
            writer.write(
                json.dumps(
                    {
                        "Path": row["path"],
                        "Frame": row["frame"],
                        "Color": row["color"],
                        "ElapsedMs": row["elapsed_ms"],
                        "ModelX": x,
                        "ModelY": y,
                    }
                )
                + "\n"
            )
    subprocess.run(
        ["dotnet", str(REPLAY), str(archive.resolve()), str(request.resolve()), str(response.resolve()), "--detector", "rules"],
        check=True,
    )
    with response.open() as stream:
        for row, line in zip(frames, stream, strict=True):
            facts = json.loads(line)
            assert (facts["Path"], facts["Frame"]) == (row["path"], row["frame"])
            row["hud"] = facts
    return frames


def fuse_frames(frames, thresholds, geometry_floor, *, allow_model_box=True):
    previous = None
    predictions = {}
    for row in frames:
        hud, model = row["hud"], row["model"]
        if not hud["Adjacent"]:
            previous = None
        rule = dict.fromkeys(CUES)
        if hud["Cue"] in ("DirectionArrow", "Brackets"):
            key = "arrow" if hud["Cue"] == "DirectionArrow" else "brackets"
            if hud["X"] is not None:
                rule[key] = (hud["X"], hud["Y"])
        raw = {cue: reading[1:] if reading[0] >= thresholds[cue] else None for cue, reading in model.items()}
        combined = dict.fromkeys(CUES)
        reason = "none"
        score, mx, my = model["brackets"]
        support = None if hud["BoxX"] is None else (hud["BoxX"], hud["BoxY"])
        if rule["brackets"]:
            combined["brackets"], reason = rule["brackets"], "measured_box"
        elif score >= geometry_floor and support and math.dist((mx, my), support) <= 24:
            combined["brackets"], reason = support, "local_four_corners"
        elif allow_model_box and raw["brackets"] and hud["Scale"] and not rule["arrow"]:
            combined["brackets"], reason = raw["brackets"], "model_box"
        if combined["brackets"] or hud["Ring"] == "Green":
            previous = None
        elif rule["arrow"]:
            combined["arrow"], reason = rule["arrow"], "confirmed_hud_arrow"
            previous = rule["arrow"]
        elif raw["arrow"]:
            point = raw["arrow"]
            radius = math.dist(point, (WIDTH / 2, HEIGHT / 2))
            possible = [
                scale
                for scale in ([hud["Scale"]] if hud["Scale"] else [1.0, 1.6])
                if 117 * scale <= radius <= 145 * scale
            ]
            if possible and previous and math.dist(point, previous) <= 24 * possible[0]:
                combined["arrow"], reason = point, "repeated_model_arrow"
            previous = point if possible else None
        else:
            previous = None
        predictions[(row["path"], row["frame"])] = {
            "heuristic": rule,
            "model": raw,
            "hybrid": combined,
            "reason": reason,
            "adjacent": hud["Adjacent"],
        }
    return predictions


def classify(row, point):
    if point is None:
        return "miss" if row["state"] == "present" else "absent"
    if row["state"] == "absent":
        return "false_alarm"
    x, y = point
    tx, ty = row["x"], row["y"]
    if row["cue"] == "brackets":
        correct = math.hypot(x - tx, y - ty) <= 24
    else:
        dx, dy = x - WIDTH / 2, y - HEIGHT / 2
        gx, gy = tx - WIDTH / 2, ty - HEIGHT / 2
        angle = abs((math.degrees(math.atan2(dy, dx) - math.atan2(gy, gx)) + 180) % 360 - 180)
        correct = angle <= 12 and abs(math.hypot(dx, dy) - math.hypot(gx, gy)) <= 36
    return "found" if correct else "wrong_location"


def counts(outcomes):
    c = Counter(outcomes)
    found, wrong, missed, false, absent = (
        c[k] for k in ("found", "wrong_location", "miss", "false_alarm", "absent")
    )
    return {
        "found": found,
        "present": found + wrong + missed,
        "wrong_location": wrong,
        "miss": missed,
        "false_alarm": false,
        "reviewed_absent": false + absent,
        "precision": found / max(1, found + wrong + false),
        "recall": found / max(1, found + wrong + missed),
    }


def weighted_f1(rows, outcomes):
    # Give each calibration run equal total weight, including runs containing only absent examples.
    sizes = Counter(group(r["path"]) for r in rows)
    weighted = Counter()
    for row, result in zip(rows, outcomes, strict=True):
        weighted[result] += 1 / sizes[group(row["path"])]
    tp = weighted["found"]
    return (
        2
        * tp
        / max(1e-12, 2 * tp + 2 * weighted["wrong_location"] + weighted["miss"] + weighted["false_alarm"])
    )


def pick(options):
    best = max(score for _, score in options)
    tied = [value for value, score in options if abs(score - best) < 1e-10]
    return tied[(len(tied) - 1) // 2]


def calibrate(frames, labels):
    frame_by_key = {(f["path"], f["frame"]): f for f in frames}
    thresholds = {}
    for cue in CUES:
        rows = [r for r in labels if r["cue"] == cue]
        options = []
        for t in (i / 100 for i in range(5, 96)):
            outcomes = []
            for row in rows:
                reading = frame_by_key[row["path"], row["frame"]]["model"][cue]
                outcomes.append(classify(row, reading[1:] if reading[0] >= t else None))
            options.append((t, weighted_f1(rows, outcomes)))
        thresholds[cue] = pick(options)
    rows = [r for r in labels if r["cue"] == "brackets"]
    options = []
    for t in (i / 100 for i in range(5, round(100 * thresholds["brackets"]) + 1)):
        outputs = fuse_frames(frames, thresholds, t)
        outcomes = [classify(r, outputs[r["path"], r["frame"]]["hybrid"]["brackets"]) for r in rows]
        options.append((t, weighted_f1(rows, outcomes)))
    return thresholds, pick(options)


def score(frames, labels, thresholds, geometry_floor, directory, phase):
    decisions = fuse_frames(frames, thresholds, geometry_floor)
    with (directory / f"{phase}-frames.csv").open("w", newline="") as stream:
        writer = csv.writer(stream)
        writer.writerow(
            (
                "path",
                "frame",
                "adjacent",
                "ring",
                "detected_scale",
                "arrow_score",
                "arrow_x",
                "arrow_y",
                "bracket_score",
                "bracket_x",
                "bracket_y",
                "nearby_box_x",
                "nearby_box_y",
                "hybrid_source",
            )
        )
        for frame in frames:
            hud = frame["hud"]
            decision = decisions[frame["path"], frame["frame"]]
            writer.writerow(
                (
                    frame["path"],
                    frame["frame"],
                    hud["Adjacent"],
                    hud["Ring"],
                    hud["Scale"],
                    *frame["model"]["arrow"],
                    *frame["model"]["brackets"],
                    hud["BoxX"],
                    hud["BoxY"],
                    decision["reason"],
                )
            )
    evidence = []
    for row in labels:
        d = decisions[row["path"], row["frame"]]
        for method in METHODS:
            point = d[method][row["cue"]]
            evidence.append(
                dict(
                    **row,
                    run=group(row["path"]),
                    method=method,
                    adjacent=d["adjacent"],
                    source=d["reason"] if method == "hybrid" else method,
                    output_x=point[0] if point else "",
                    output_y=point[1] if point else "",
                    outcome=classify(row, point),
                )
            )
    with (directory / f"{phase}-predictions.csv").open("w", newline="") as stream:
        writer = csv.DictWriter(stream, fieldnames=evidence[0])
        writer.writeheader()
        writer.writerows(evidence)

    def summarize(rows):
        return {
            m: {cue: counts(r["outcome"] for r in rows if r["method"] == m and r["cue"] == cue) for cue in CUES}
            for m in METHODS
        }

    report = {
        "replayed_frames": len(frames),
        "reviewed_frames": len({(r["path"], r["frame"]) for r in labels}),
        "cue_labels": len(labels),
        "overall": summarize(evidence),
        "after_adjacent_frame": summarize([r for r in evidence if r["adjacent"]]),
        "cold_start": summarize([r for r in evidence if not r["adjacent"]]),
        "by_run": {
            run: summarize([r for r in evidence if r["run"] == run])
            for run in sorted({r["run"] for r in evidence})
        },
    }
    if phase == "sequence":
        from itertools import groupby

        report["arrow_coverage"] = {}
        for method in METHODS:
            visible = [bool(v[method]["arrow"]) for v in decisions.values()]
            gaps = [sum(1 for _ in g) for printed, g in groupby(visible) if not printed]
            report["arrow_coverage"][method] = {
                "reported": sum(visible),
                "frames": len(visible),
                "longest_gap": max(gaps, default=0),
            }
    (directory / f"{phase}-results.json").write_text(json.dumps(report, indent=2) + "\n")
    if phase == "test":
        # Post-hoc on the disclosed holdout. Keep the prespecified comparison above intact.
        strict = fuse_frames(frames, thresholds, geometry_floor, allow_model_box=False)
        subset = {cue: [] for cue in CUES}
        for row in labels:
            point = strict[row["path"], row["frame"]]["hybrid"][row["cue"]]
            subset[row["cue"]].append(classify(row, point))
        ablation = {
            "exploratory": True,
            "change": "Require four-corner support for neural bracket proposals at every score.",
            "results": {cue: counts(values) for cue, values in subset.items()},
        }
        (directory / "test-strict-brackets.json").write_text(json.dumps(ablation, indent=2) + "\n")
    print(
        phase,
        len(frames),
        "replayed",
        report["reviewed_frames"],
        "reviewed",
        json.dumps(report["overall"]),
        flush=True,
    )


def run(archive, phase):
    directory = archive / "hud-detector" / "comparison"
    protocol = json.loads((directory / "protocol.json").read_text())
    final = set(protocol["final_unopened"])
    manifest = directory / ("final-labels.csv" if phase == "test" else "development-labels.csv")
    reviewed = read_labels(archive, manifest)
    labels = [r for r in reviewed if r["split"] == phase]
    if not labels:
        raise ValueError(f"No labels for {phase}")
    groups = {group(r["path"]) for r in labels}
    if phase == "test" and groups != final:
        raise ValueError("Test labels must cover exactly the reserved runs")
    if phase != "test" and any(group(r["path"]) in final for r in reviewed):
        raise ValueError("Whole-run split violation")
    lock = directory / "frozen.json"
    model_path = directory / "hud-markers.onnx"
    if phase != "validation":
        settings = json.loads(lock.read_text())
        if set(settings["final_runs"]) != final:
            raise ValueError("Reserved runs have changed since calibration")
        if hashlib.sha256(model_path.read_bytes()).hexdigest() != settings["model_sha256"]:
            raise ValueError("Frozen model has changed")
    frames = observations(archive, directory, labels, phase)
    if phase == "validation":
        thresholds, floor = calibrate(frames, labels)
        settings = {
            "thresholds": thresholds,
            "geometry_floor": floor,
            "calibration_runs": sorted(groups),
            "final_runs": sorted(final),
            "model_sha256": hashlib.sha256(model_path.read_bytes()).hexdigest(),
        }
        lock.write_text(json.dumps(settings, indent=2) + "\n")
        print("Frozen", settings, flush=True)
    score(frames, labels, settings["thresholds"], settings["geometry_floor"], directory, phase)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("phase", choices=("validation", "test", "sequence"))
    parser.add_argument("--archive", type=Path, default=Path("captures"))
    args = parser.parse_args()
    run(args.archive, args.phase)
