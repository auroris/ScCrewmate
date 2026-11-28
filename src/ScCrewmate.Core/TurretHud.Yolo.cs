using System.Diagnostics;

namespace ScCrewmate.Core;

public sealed partial class TurretHud
{
    // Calibrated on the validation split for native 1:1 512x512 YOLO11n:
    // higher bar for cold-start acquisition outside expected locality, lower bar inside predicted locality.
    private const double NeuralBracketAcquireConfidence = 0.50;
    private const double NeuralBracketContinueConfidence = 0.21;
    private const double NeuralArrowAcquireConfidence = 0.12;
    private const double NeuralArrowContinueConfidence = 0.08;
    private const double FullSweepCooldownMs = 60.0;

    private long _lastFullSweepAt;
    private readonly List<TargetCandidate> _neuralCandidates = new(16);

    private MarkerReading? ReadNeural(ReadOnlySpan<int> frame, Viewport viewport, Point c, TurretSight sight,
        MarkerReading? last, long? capturedAt)
    {
        if (neuralDetector is null || detectionMode == HudDetectionMode.RulesOnly) return null;

        long now = capturedAt ?? Stopwatch.GetTimestamp();
        TrackLocality? searchLocality = capturedAt.HasValue ? _trackFilter.PredictSearchLocality(now) : null;

        IReadOnlyList<NeuralHudDetection> detections;

        if (searchLocality is { } loc)
        {
            // Fast path: single native 1:1 512x512 moving crop centered on motion-predicted locality (works anywhere on screen).
            detections = neuralDetector.DetectCrop(frame, viewport.Width, viewport.Height, loc.PredictedX, loc.PredictedY);
            var cropHit = EvaluateNeuralDetections(frame, viewport, c, sight, last, detections, now, capturedAt.HasValue);
            if (cropHit is not null) return cropHit;

            // Moving crop missed: allow one immediate full-screen sweep (respecting cooldown) to re-acquire elsewhere on screen.
            if (CanRunFullSweep(now))
            {
                _lastFullSweepAt = now;
                detections = neuralDetector.DetectFullScreen(frame, viewport.Width, viewport.Height);
                return EvaluateNeuralDetections(frame, viewport, c, sight, last, detections, now, capturedAt.HasValue);
            }
            return null;
        }

        // Cold start (no active track): throttle full-screen tile sweep to keep idle 60 Hz polling lightweight.
        if (!CanRunFullSweep(now)) return null;
        _lastFullSweepAt = now;
        detections = neuralDetector.DetectFullScreen(frame, viewport.Width, viewport.Height);
        return EvaluateNeuralDetections(frame, viewport, c, sight, last, detections, now, capturedAt.HasValue);
    }

    private bool CanRunFullSweep(long now) =>
        _lastFullSweepAt == 0 ||
        now < _lastFullSweepAt ||
        Stopwatch.GetElapsedTime(_lastFullSweepAt, now).TotalMilliseconds >= FullSweepCooldownMs;

    private MarkerReading? EvaluateNeuralDetections(
        ReadOnlySpan<int> frame,
        Viewport viewport,
        Point c,
        TurretSight sight,
        MarkerReading? last,
        IReadOnlyList<NeuralHudDetection> detections,
        long now,
        bool hasTimestamp)
    {
        _neuralCandidates.Clear();
        bool hasStrongBrackets = false;
        foreach (var d in detections)
        {
            if (d.Cue == TargetCue.Brackets && d.Confidence >= NeuralBracketAcquireConfidence)
            {
                hasStrongBrackets = true;
                break;
            }
        }

        foreach (var d in detections)
        {
            // A green firing ring places the target at the sight; never treat an outer mark as an off-screen bearing arrow.
            if (d.Cue == TargetCue.DirectionArrow && (sight.GreenRing || hasStrongBrackets)) continue;

            // If marker color is explicitly pinned, skip detections that clearly belong to an opposing-color named ship.
            var inferredColor = selectedColor ?? InferMarkerColor(frame, viewport.Width, viewport.Height, d);
            if (selectedColor is { } pinned && d.Cue == TargetCue.Brackets &&
                IsOpposingColorBracket(frame, viewport.Width, viewport.Height, d, pinned))
                continue;

            _neuralCandidates.Add(new TargetCandidate(
                d.X,
                d.Y,
                d.Cue,
                d.Confidence,
                inferredColor,
                d.Cue == TargetCue.Brackets && d.SizePx > 0 ? d.SizePx : null,
                ImmediateConfirm: !hasTimestamp));
        }

        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_neuralCandidates);
        var decision = _trackFilter.Update(span, now);
        if (!decision.IsConfirmed || decision.Selected is not { } selected)
            return null;

        var target = viewport.ToSight((int)Math.Round(selected.X), (int)Math.Round(selected.Y));
        var color = selected.Color ?? selectedColor ?? _lastColor;
        var baseSight = sight with { MarkerColor = color, NeuralDetection = true };

        if (selected.Cue == TargetCue.DirectionArrow)
        {
            int dx = target.X - Middle, dy = target.Y - Middle;
            if (dx == 0 && dy == 0) return null;
            return FollowArrow(target, baseSight);
        }

        var aim = target;
        BoxReading? measurement = null;
        if (sight.CapturedAt is { } time)
        {
            var prior = last?.Measurement is { } prev && Recent(prev.Time, time) ? prev : _lastBox;
            var current = new BoxReading(target, selected.Size ?? prior?.Diagonal, prior?.NameOffset, time);
            aim = Project(prior, current);
            measurement = current;
        }
        var trackedSight = FollowBrackets(target, aim, c, baseSight);
        return new MarkerReading(trackedSight, target, measurement);
    }

    private static TargetMarkerColor? InferMarkerColor(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d)
    {
        int radius = Math.Clamp((int)Math.Round(d.SizePx * 0.5), 10, 48);
        int x0 = Math.Max(0, (int)Math.Round(d.X) - radius);
        int x1 = Math.Min(width - 1, (int)Math.Round(d.X) + radius);
        int y0 = Math.Max(0, (int)Math.Round(d.Y) - radius);
        int y1 = Math.Min(height - 1, (int)Math.Round(d.Y) + radius);
        int red = 0, white = 0;
        for (int y = y0; y <= y1; y += 2)
        {
            int row = y * width;
            for (int x = x0; x <= x1; x += 2)
            {
                int px = frame[row + x];
                if (IsTargetPixel(px, TargetMarkerColor.Red)) red++;
                else if (IsTargetPixel(px, TargetMarkerColor.White)) white++;
            }
        }
        if (red >= 8 && red >= white * 2) return TargetMarkerColor.Red;
        if (white >= 12 && white >= red * 2) return TargetMarkerColor.White;
        return null;
    }

    private static bool IsOpposingColorBracket(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d, TargetMarkerColor pinned)
    {
        var inferred = InferMarkerColor(frame, width, height, d);
        return inferred.HasValue && inferred.Value != pinned;
    }
}
