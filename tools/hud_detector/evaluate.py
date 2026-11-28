"""Export the frozen HUD model, score held-out runs in ONNX Runtime and time the pipeline."""
import argparse
import csv
import json
import math
import time
from itertools import groupby
from pathlib import Path

import numpy as np
import onnx
import torch
import onnxruntime as ort

from data import CUES, HEIGHT, WIDTH, ImageCache, image_features, read_image, read_labels, selected_channels
from detector import HudDetector, candidates, metrics, outcome, predict, pytorch_inference


def recording_comparison(archive, predictions, thresholds, run):
    comparison = {}
    for path in sorted({r["path"] for r in predictions if r["path"].endswith(".bgr")}):
        # The archived heuristic was replayed sequentially, retaining its tracker history.
        reference = archive / (path + ".final.csv")
        if not reference.exists():
            continue
        with reference.open(newline="") as stream:
            baseline = {int(r["frame"]): r for r in csv.DictReader(stream)}
        checked = [r for r in predictions if r["path"] == path and r["cue"] == "arrow" and r["state"] == "present"]
        counts = dict(found=0, wrong_location=0, miss=0)
        for truth in checked:
            row = baseline[truth["frame"]]
            if row["cue"] != "DirectionArrow":
                counts["miss"] += 1
                continue
            # The .final.csv replay stores sight coordinates with positive Y down.
            bearing = math.degrees(math.atan2(float(row["y"]), float(row["x"])))
            expected = math.degrees(math.atan2(truth["y"] - HEIGHT / 2, truth["x"] - WIDTH / 2))
            error = abs((bearing - expected + 180) % 360 - 180)
            counts["found" if error <= 12 else "wrong_location"] += 1
        if not checked:
            continue
        reported = []
        color = checked[0]["color"]
        with (archive / "hud-detector" / (Path(path).stem + "-predictions.csv")).open("w", newline="") as stream:
            writer = csv.writer(stream)
            writer.writerow(("frame", "arrow_score", "x", "y", "reported"))
            for frame in sorted(baseline):
                image = read_image(archive, dict(path=path, frame=frame))
                score, x, y = candidates(run(selected_channels(image_features(image), color)))["arrow"]
                reported.append(score >= thresholds["arrow"])
                writer.writerow((frame, score, x, y, reported[-1]))

        def coverage(values):
            gaps = [sum(1 for _ in group) for visible, group in groupby(values) if not visible]
            return dict(frames=len(values), reported=sum(values), longest_gap_frames=max(gaps, default=0))

        comparison[path] = dict(reviewed_frames=len(checked), archived_heuristic=counts,
                                model=metrics(checked, thresholds["arrow"]),
                                coverage=dict(model=coverage(reported), archived_heuristic=coverage(
                                    [baseline[i]["cue"] == "DirectionArrow" for i in sorted(baseline)])))
    return comparison


def benchmark(archive, rows, run):
    # Use different in-memory RGB frames, excluding disk decoding, capture and the controller.
    sample = rows[::max(1, len(rows) // 20)][:20]
    images = [(read_image(archive, r), r["color"]) for r in sample]
    times = []
    for index in range(4 + 3 * len(images)):
        image, color = images[index % len(images)]
        start = time.perf_counter_ns()
        planes = selected_channels(image_features(image), color)
        parsed = time.perf_counter_ns()
        outputs = run(planes)
        inferred = time.perf_counter_ns()
        candidates(outputs)
        end = time.perf_counter_ns()
        if index >= 4:
            times.append((parsed-start, inferred-parsed, end-start))
    quantiles = np.percentile(np.array(times) / 1e6, (50, 95), axis=0)
    return {name: dict(p50=round(float(median), 2), p95=round(float(high), 2))
            for name, median, high in zip(("features_ms", "onnx_with_transfers_ms", "rgb_to_points_ms"), *quantiles)}


def evaluate(archive):
    directory = archive / "hud-detector"
    checkpoint = torch.load(directory / "hud-markers.pt", map_location="cpu", weights_only=True)
    thresholds = checkpoint["thresholds"]
    model = HudDetector().eval()
    model.load_state_dict(checkpoint["weights"])
    torch.set_num_threads(4)
    interchange = directory / "hud-markers.onnx"
    example = torch.zeros(1, 2, HEIGHT // 2, WIDTH // 2)
    torch.onnx.export(model, example, str(interchange), input_names=["hud"], output_names=["point_logits"],
                      opset_version=17, dynamo=False)
    onnx.checker.check_model(str(interchange))

    preferred = ["CPUExecutionProvider"]
    if torch.cuda.is_available() and "CUDAExecutionProvider" in ort.get_available_providers():
        preferred.insert(0, ("CUDAExecutionProvider", {"use_tf32": "0"}))
    options = ort.SessionOptions()
    options.intra_op_num_threads = 4
    session = ort.InferenceSession(str(interchange), sess_options=options, providers=preferred)

    def run(planes):
        array = np.ascontiguousarray(planes[np.newaxis], dtype=np.float32) / 255
        return session.run(["point_logits"], {"hud": array})[0][0]

    cache = ImageCache(archive)
    labels = read_labels(archive)
    validation = [r for r in labels if r["split"] == "validation"]
    reference = pytorch_inference(model, "cpu")
    errors = []
    for row in validation[::max(1, len(validation) // 5)]:
        planes = selected_channels(cache.get(row["path"], row["frame"]), row["color"])
        expected, actual = reference(planes), run(planes)
        errors.append(float(np.abs(expected-actual).max()))
        np.testing.assert_allclose(actual, expected, atol=0.002, rtol=0.001)
    test = [r for r in labels if r["split"] == "test"]
    results = predict(run, cache, test)
    by_style = {}
    for style in sorted({r["style"] for r in results}):
        by_style[style] = {}
        for cue in CUES:
            subset = [r for r in results if (r["style"], r["cue"]) == (style, cue)]
            if subset:
                by_style[style][cue] = metrics(subset, thresholds[cue])
    for row in results:
        row["outcome"] = outcome(row, thresholds[row["cue"]])
    with (directory / "predictions.csv").open("w", newline="") as stream:
        writer = csv.DictWriter(stream, fieldnames=results[0])
        writer.writeheader()
        writer.writerows(results)

    splits = {}
    for split in ("train", "validation", "test"):
        subset = [r for r in labels if r["split"] == split]
        frames = {(r["path"], r["frame"]) for r in subset}
        groups = {p if p.endswith(".bgr") else str(Path(p).parent) for p, _ in frames}
        splits[split] = dict(runs_or_sources=len(groups), frames=len(frames), cue_labels=len(subset))
    report = dict(checkpoint_step=checkpoint["step"], seed=checkpoint["seed"], thresholds=thresholds,
                  splits=splits, onnx_bytes=interchange.stat().st_size, onnxruntime=ort.__version__,
                  execution_providers=session.get_providers(),
                  device=torch.cuda.get_device_name() if session.get_providers()[0] == "CUDAExecutionProvider" else "CPU",
                  maximum_export_logit_difference=max(errors),
                  limits=dict(arrow_degrees=12, arrow_radial_px=36, brackets_center_px=24),
                  test={cue: metrics([r for r in results if r["cue"] == cue], thresholds[cue]) for cue in CUES},
                  by_style=by_style, recording_comparison=recording_comparison(archive, results, thresholds, run),
                  timing=benchmark(archive, test, run))
    (directory / "results.json").write_text(json.dumps(report, indent=2) + "\n")
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=Path("captures"))
    evaluate(parser.parse_args().archive)
