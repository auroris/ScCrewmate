"""Offline test of cross-frame bracket geometry in Star Citizen loss captures."""

import argparse
import csv
import json
import math
import subprocess
from collections import Counter
from dataclasses import dataclass
from itertools import combinations, pairwise
from pathlib import Path

REPLAY = Path(__file__).resolve().parent / "Replay/bin/Release/net11.0-windows/HudReplay.dll"
MAX_AGE_MS = 150
CENTER_TOLERANCE = 24


@dataclass(frozen=True)
class Diagonal:
    center: complex
    arm: complex
    # Other possible corner offsets around this midpoint, excluding the two ends of this diagonal.
    other: tuple


def diagonals(anchor, marks):
    result = []
    for a, b in combinations(marks, 2):
        center, arm = (a + b) / 2, (b - a) / 2
        radius = abs(arm)
        if abs(center - anchor) > 14 or not 14 <= radius <= 140:
            continue
        others = []
        for p in marks:
            offset = p - center
            if abs(abs(offset) - radius) > max(4, 0.12 * radius):
                continue
            # A second diagonal must cross the first at a distinct angle, as in ShipTargetBox.
            if abs((offset / arm).real) < 0.92 * abs(offset / arm):
                others.append(offset)
        result.append(Diagonal(center, arm, tuple(others)))
    return result


def opposing(points, tolerance):
    return any(abs(a + b) <= tolerance for a, b in combinations(points, 2))


def resolve(candidates, anchor):
    if not candidates or any(abs(p - q) > 10 for (p, _), (q, _) in combinations(candidates, 2)):
        return None, ""
    center = min((p for p, _ in candidates), key=lambda p: abs(p - anchor))
    # Prefer the strongest current-frame explanation among equivalent centers.
    for source in ("current_four", "prior_four", "split_corners"):
        if any(s == source and abs(p - center) <= 2 for p, s in candidates):
            return center, source


def similar(alignment):
    return 0.80 <= abs(alignment) <= 1.25 and abs(math.atan2(alignment.imag, alignment.real)) <= math.radians(
        20
    )


def match(previous, current, elapsed, expected, uncertainty, anchor):
    candidates = []
    for now in current:
        if expected is not None and abs(now.center - expected) > uncertainty:
            continue
        tolerance = max(4.5, 0.12 * abs(now.arm))
        for old in previous:
            if abs(now.center - old.center) > 10 + min(140, 1.8 * elapsed):
                continue
            alignment = now.arm / old.arm
            # The order of the two diagonal endpoints can reverse between screenshots.
            if alignment.real < 0:
                alignment = -alignment
            if not similar(alignment):
                continue
            prior = tuple(p * alignment for p in old.other)
            current_four = opposing(now.other, tolerance)
            prior_four = opposing(prior, tolerance)
            complementary = any(abs(a + b) <= tolerance for a in prior for b in now.other)
            if current_four or prior_four or complementary:
                support = "current_four" if current_four else "prior_four" if prior_four else "split_corners"
                candidates.append((now.center, support))
    return resolve(candidates, anchor)


def match_edges(prior, marks, anchor, elapsed, expected, uncertainty):
    # Three earlier glyphs define a rectangle. Match a side against two current glyphs.
    # If the fourth corner was hidden earlier, it must be observed now.
    candidates = []
    for old in prior:
        radius = abs(old.arm)
        nearby = [p for p in marks if abs(abs(p - anchor) - radius) <= 15 + 0.25 * radius]
        for third in old.other:
            offsets = (old.arm, -old.arm, third, -third)
            prior_four = any(abs(third + p) <= max(4.5, 0.12 * radius) for p in old.other)
            for p, q in combinations(nearby, 2):
                for a in offsets[:2]:
                    for b in offsets[2:]:
                        for start, end in ((p, q), (q, p)):
                            alignment = (end - start) / (b - a)
                            if not similar(alignment):
                                continue
                            center = start - a * alignment
                            if abs(center - anchor) > 14 or abs(center - old.center) > 10 + min(
                                140, 1.8 * elapsed
                            ):
                                continue
                            if expected is not None and abs(center - expected) > uncertainty:
                                continue
                            tolerance = max(4.5, 0.12 * radius * abs(alignment))
                            # Each offset needs a distinct glyph. Count a crowded or ambiguous match as unknown.
                            assigned = [
                                min(nearby, key=lambda m: abs(m - (center + v * alignment))) for v in offsets
                            ]
                            seen = [
                                m if abs(m - (center + v * alignment)) <= tolerance else None
                                for v, m in zip(offsets, assigned, strict=True)
                            ]
                            hits = [m for m in seen if m is not None]
                            if len(set(hits)) != len(hits) or (not prior_four and seen[3] is None):
                                continue
                            source = (
                                "current_four"
                                if len(hits) == 4
                                else "prior_four"
                                if prior_four
                                else "split_corners"
                            )
                            candidates.append((center, source))
    point, source = resolve(candidates, anchor)
    return point, "edge_" + source if source else ""


def project(history, now):
    if not history:
        return None, 0
    t, last = history[-1]
    age = now - t
    if age > MAX_AGE_MS:
        return None, 0
    if len(history) < 2:
        return last, 10 + 1.8 * age
    t0, prior = history[-2]
    velocity = (last - prior) / (t - t0)
    return last + velocity * age, 16 + 0.55 * age


def track(frames, include_edges=False, use_motion=False):
    history, prior, previous_time = [], [], None
    for f in frames:
        time = f["TimeMs"]
        if not f["Adjacent"]:
            history, prior, previous_time = [], [], None
        baseline = complex(f["X"], f["Y"]) if f["Cue"] == "Brackets" and f["X"] is not None else None
        anchor = complex(f["AnchorX"], f["AnchorY"])
        marks = [complex(*xy) for xy in f["Corners"]]
        current = [] if f["Ring"] == "Unseen" else diagonals(anchor, marks)
        point, reason = baseline, "measured" if baseline is not None else ""
        if point is None and prior and f["Ring"] != "Unseen":
            expected, uncertainty = project(history, time)
            regions = [(anchor, marks, current, "")]
            if use_motion and (crop := f["Projected"]) is not None:
                center = complex(crop["X"], crop["Y"])
                nearby = [complex(*xy) for xy in crop["Corners"]]
                regions.insert(0, (center, nearby, diagonals(center, nearby), "motion_"))
            for center, nearby, geometry, prefix in regions:
                elapsed = time - previous_time
                point, reason = match(prior, geometry, elapsed, expected, uncertainty, center)
                if point is None and include_edges:
                    point, reason = match_edges(prior, nearby, center, elapsed, expected, uncertainty)
                if point is not None:
                    reason, current = prefix + reason, geometry
                    break
        history = [(t, p) for t, p in history if time - t <= MAX_AGE_MS]
        if f["Ring"] == "Unseen":
            history = []
        if point is not None:
            history = (history + [(time, point)])[-2:]
        prior, previous_time = current, time
        yield f, baseline, point, reason


def read_csv(path):
    with path.open(newline="") as stream:
        return list(csv.DictReader(stream))


def outcome(label, point):
    if label is None:
        return "unreviewed"
    if label["state"] == "absent":
        return "absent" if point is None else "false_alarm"
    if point is None:
        return "miss"
    actual = complex(int(label["x"]), int(label["y"]))
    return "found" if abs(point - actual) <= CENTER_TOLERANCE else "wrong_location"


def visible_windows(rows):
    window = []
    for row in rows:
        visible = row["state"] == "present"
        if not visible or not row["adjacent"]:
            if window:
                yield window
            window = []
        if visible:
            window.append(row)
    if window:
        yield window


def events(rows):
    result = []
    for window in visible_windows(rows):
        for i, row in enumerate(window):
            if row["hud"] == "found" or (i and window[i - 1]["hud"] != "found"):
                continue
            event = {
                "path": row["path"],
                "frame": row["frame"],
                "type": "loss_after_lock" if i else "initial_miss",
                "observed_ms": round(window[-1]["ms"] - row["ms"], 3),
            }
            for method in ("hud", "temporal"):
                first = next((r for r in window[i:] if r[method] == "found"), None)
                event[method + "_ms"] = round(first["ms"] - row["ms"], 3) if first else None
            result.append(event)
    return result


def write_csv(path, rows):
    with path.open("w", newline="") as stream:
        writer = csv.DictWriter(stream, fieldnames=rows[0])
        writer.writeheader()
        writer.writerows(rows)


def score(archive, phase, include_edges=False, use_motion=False):
    base = archive / "hud-detector/comparison"
    out = archive / "hud-detector/temporal"
    if phase == "continuous":
        reviewed = read_csv(out / "continuous-labels.csv")
    else:
        source = "development-labels.csv" if phase == "validation" else "final-labels.csv"
        reviewed = [r for r in read_csv(base / source) if r["cue"] == "brackets" and r["split"] == phase]
    labels = {(r["path"], int(r["frame"])): r for r in reviewed}
    if phase == "test":
        for r in read_csv(out / "additional-brackets.csv"):
            key = (r["path"], int(r["frame"]))
            if key in labels:
                raise ValueError("Supplementary annotations overlap the original labels")
            labels[key] = r
    rows = []
    with (out / (phase + "-corners.jsonl")).open() as stream:
        for f, baseline, point, source in track((json.loads(line) for line in stream), include_edges, use_motion):
            label = labels.get((f["Path"], f["Frame"]))
            rows.append(
                {
                    "path": f["Path"],
                    "frame": f["Frame"],
                    "ms": round(f["TimeMs"], 3),
                    "color": f["Color"],
                    "adjacent": f["Adjacent"],
                    "state": label["state"] if label else "unreviewed",
                    "hud": outcome(label, baseline),
                    "temporal": outcome(label, point),
                    "source": source,
                    "x": point.real if point is not None else None,
                    "y": point.imag if point is not None else None,
                }
            )
    if not labels.keys() <= {(r["path"], r["frame"]) for r in rows}:
        raise ValueError("Missing labeled frames in replay")
    name = phase + ("-motion" if use_motion else "-edges" if include_edges else "")
    write_csv(out / (name + "-frames.csv"), rows)
    episodes = events(rows)
    if episodes:
        write_csv(out / (name + "-events.csv"), episodes)
    report = {"replayed": len(rows), "labeled": len(labels), "methods": {}, "events": episodes}
    for method in ("hud", "temporal"):
        opportunities = [
            now
            for prev, now in pairwise(rows)
            if now["adjacent"] and prev[method] == "found" and now["state"] != "unreviewed"
        ]
        report["methods"][method] = {
            "outcomes": dict(Counter(r[method] for r in rows if r["state"] != "unreviewed")),
            "followed_by_reviewed_frame": len(opportunities),
            "jumps_after_correct_position": sum(
                r[method] in ("false_alarm", "wrong_location") for r in opportunities
            ),
        }
    report["added"] = dict(
        Counter(r["source"] + "/" + r["temporal"] for r in rows if r["source"] not in ("", "measured"))
    )
    (out / (name + "-results.json")).write_text(json.dumps(report, indent=2) + "\n")
    print(name, report["methods"], report["added"], flush=True)
    return report


def run(archive):
    base = archive / "hud-detector/comparison"
    out = archive / "hud-detector/temporal"
    out.mkdir(exist_ok=True)
    for phase in ("validation", "test", "continuous"):
        request = base / (phase + "-input.jsonl")
        if phase == "continuous":
            from compare import observations

            request = base / "continuous-temporal-input.jsonl"
            observations(archive, base, read_csv(out / "continuous-labels.csv"), "continuous-temporal")
        subprocess.run(
            [
                "dotnet",
                str(REPLAY),
                str(archive),
                str(request),
                str(out / (phase + "-corners.jsonl")),
                "--corners",
                "--detector", "rules",
            ],
            check=True,
        )
        score(archive, phase)
        score(archive, phase, include_edges=True)
        score(archive, phase, include_edges=True, use_motion=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=Path("captures"))
    run(parser.parse_args().archive)
