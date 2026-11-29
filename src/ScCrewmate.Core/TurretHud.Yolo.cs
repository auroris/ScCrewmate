using System.Diagnostics;

namespace ScCrewmate.Core;

public sealed partial class TurretHud
{
    // Calibrated on the validation split for native 1:1 512x512 YOLO11n v2:
    // higher bar for cold-start acquisition outside expected locality, lower bar inside predicted locality.
    private const double NeuralBracketAcquireConfidence = 0.40;
    private const double NeuralBracketContinueConfidence = 0.16;
    private const double NeuralArrowAcquireConfidence = 0.20;
    private const double NeuralArrowContinueConfidence = 0.08;
    private const double FullSweepCooldownMs = 60.0;

    private long _lastFullSweepAt;
    private readonly List<TargetCandidate> _neuralCandidates = new(16);

    private MarkerReading? ReadNeural(ReadOnlySpan<int> frame, Viewport viewport, ReadOnlySpan<int> sightPixels, Point c, TurretSight sight,
        MarkerReading? last, long? capturedAt)
    {
        if (neuralDetector is null || detectionMode == HudDetectionMode.RulesOnly) return null;

        long now = capturedAt ?? Stopwatch.GetTimestamp();
        TrackLocality? searchLocality = capturedAt.HasValue ? _trackFilter.PredictSearchLocality(now) : null;

        if (searchLocality is { } loc)
        {
            // Fast path: single native 1:1 512x512 moving crop centered on motion-predicted locality (~3.8 ms on DirectML).
            var cropDets = neuralDetector.DetectCrop(frame, viewport.Width, viewport.Height, loc.PredictedX, loc.PredictedY);
            if (HasPlausibleNeuralMatch(cropDets, loc, sight.GreenRing))
            {
                var cropHit = EvaluateNeuralDetections(frame, viewport, sightPixels, c, sight, last, cropDets, now, capturedAt.HasValue);
                if (cropHit is not null) return cropHit;
            }

            // Moving crop missed: fall back immediately to full-screen native tile sweep before updating/clearing the track.
            _lastFullSweepAt = now;
            var sweepDets = neuralDetector.DetectFullScreen(frame, viewport.Width, viewport.Height);
            return EvaluateNeuralDetections(frame, viewport, sightPixels, c, sight, last, sweepDets, now, capturedAt.HasValue);
        }

        // Cold start (no active track): throttle full-screen tile sweep to keep idle 60 Hz polling lightweight.
        if (!CanRunFullSweep(now)) return null;
        _lastFullSweepAt = now;
        var coldDets = neuralDetector.DetectFullScreen(frame, viewport.Width, viewport.Height);
        return EvaluateNeuralDetections(frame, viewport, sightPixels, c, sight, last, coldDets, now, capturedAt.HasValue);
    }

    private static bool HasPlausibleNeuralMatch(IReadOnlyList<NeuralHudDetection> detections, TrackLocality locality, bool greenRing)
    {
        double maxR = locality.Confirmed ? locality.Radius : 48.0;
        double maxR2 = maxR * maxR;
        foreach (var d in detections)
        {
            if (greenRing && d.Cue == TargetCue.DirectionArrow) continue;
            double minConf = d.Cue == TargetCue.DirectionArrow ? NeuralArrowContinueConfidence : NeuralBracketContinueConfidence;
            if (d.Confidence < minConf) continue;
            double dx = d.X - locality.PredictedX, dy = d.Y - locality.PredictedY;
            if (dx * dx + dy * dy <= maxR2) return true;
        }
        return false;
    }

    private bool CanRunFullSweep(long now) =>
        _lastFullSweepAt == 0 ||
        now < _lastFullSweepAt ||
        Stopwatch.GetElapsedTime(_lastFullSweepAt, now).TotalMilliseconds >= FullSweepCooldownMs;

    private MarkerReading? EvaluateNeuralDetections(
        ReadOnlySpan<int> frame,
        Viewport viewport,
        ReadOnlySpan<int> sightPixels,
        Point c,
        TurretSight sight,
        MarkerReading? last,
        IReadOnlyList<NeuralHudDetection> detections,
        long now,
        bool hasTimestamp)
    {
        _neuralCandidates.Clear();
        bool hasStrongBrackets = false;
        double halfW = viewport.Width * 0.5;
        double halfH = viewport.Height * 0.5;
        double minArrowR = 108.0 * viewport.Scale;
        double maxArrowR = 156.0 * viewport.Scale;

        bool recentCentralShip = sight.CapturedAt is { } nowTime && _lastBox is { } recentShip &&
            Stopwatch.GetElapsedTime(recentShip.Time, nowTime).TotalMilliseconds <= MaxPredictionAgeMs &&
            DistanceSquared(recentShip.Center, new Point(Middle, Middle)) <= 120 * 120;
        bool redSightBars = HasRedSightBars(sightPixels, c);
        var nativeSightCenter = viewport.ToFrame(c);
        double redArrowRejectR2 = (82.0 * viewport.Scale) * (82.0 * viewport.Scale);
        double redBracketRejectR2 = (34.0 * viewport.Scale) * (34.0 * viewport.Scale);

        foreach (var d in detections)
        {
            if (redSightBars)
            {
                double sdx = d.X - nativeSightCenter.X, sdy = d.Y - nativeSightCenter.Y;
                double sd2 = sdx * sdx + sdy * sdy;
                // Reject false bearing arrows sitting on our own red traversal-limit crosshair bars,
                // and reject 45-deg red X crosshair bars mistaken for centered brackets while not green-locked.
                if (d.Cue == TargetCue.DirectionArrow && sd2 <= redArrowRejectR2) continue;
                if (d.Cue == TargetCue.Brackets && !sight.GreenRing && sd2 <= redBracketRejectR2) continue;
            }
            if (d.Cue == TargetCue.DirectionArrow)
            {
                if (sight.GreenRing || recentCentralShip) continue;
                // Enforce the exact physical bearing-ring radius for the active sight scale
                // (108-156 px at 1.0x, 173-250 px at 1.6x Starfarer), rejecting distant orange asteroids.
                double rx = d.X - halfW, ry = d.Y - halfH;
                double rad = Math.Sqrt(rx * rx + ry * ry);
                if (rad < minArrowR || rad > maxArrowR) continue;
            }

            // When marker color is pinned (--target-color red/white), check a 1x1 pixel patch (not 2x2 subsampled,
            // because a 1.0x bearing arrow has only ~18-25 colored pixels total) using pure HUD red strength so
            // orange asteroids are rejected while thin red arrows beside bright HUD text are preserved.
            if (selectedColor is { } pinned && !MatchesPinnedColor(frame, viewport.Width, viewport.Height, d, pinned))
                continue;

            if (d.Cue == TargetCue.Brackets && d.Confidence >= NeuralBracketAcquireConfidence)
                hasStrongBrackets = true;

            // Keep Color null unless explicitly pinned (a bright planet behind a red bracket can flip pixel-inferred color
            // between adjacent frames!) and leave Size null so rule-based corner diagonals hand off cleanly to YOLO boxes.
            _neuralCandidates.Add(new TargetCandidate(
                d.X,
                d.Y,
                d.Cue,
                d.Confidence,
                selectedColor,
                Size: null,
                ImmediateConfirm: !hasTimestamp));
        }
        if (hasStrongBrackets)
            _neuralCandidates.RemoveAll(static candidate => candidate.Cue == TargetCue.DirectionArrow);

        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_neuralCandidates);
        var decision = _trackFilter.Update(span, now);
        if (!decision.IsConfirmed || decision.Selected is not { } selected)
            return null;

        var target = viewport.ToSight((int)Math.Round(selected.X), (int)Math.Round(selected.Y));
        var displayColor = selectedColor
            ?? InferMarkerColor(frame, viewport.Width, viewport.Height, new NeuralHudDetection(selected.X, selected.Y, selected.Cue, selected.Confidence, 40))
            ?? _lastColor;
        var baseSight = sight with { MarkerColor = displayColor, NeuralDetection = true };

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

    private static (int Red, int PureRed, int White) CountMarkerPixels(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d, int step)
    {
        int radius = d.Cue == TargetCue.DirectionArrow
            ? 16
            : Math.Clamp((int)Math.Round(d.SizePx * 0.55), 14, 48);
        int x0 = Math.Max(0, (int)Math.Round(d.X) - radius);
        int x1 = Math.Min(width - 1, (int)Math.Round(d.X) + radius);
        int y0 = Math.Max(0, (int)Math.Round(d.Y) - radius);
        int y1 = Math.Min(height - 1, (int)Math.Round(d.Y) + radius);
        int red = 0, pureRed = 0, white = 0;
        for (int y = y0; y <= y1; y += step)
        {
            int row = y * width;
            for (int x = x0; x <= x1; x += step)
            {
                int px = frame[row + x];
                if (IsTargetPixel(px, TargetMarkerColor.Red))
                {
                    red++;
                    var (r, g, b) = Channels(px);
                    if (RedMarkerStrength(r, g, b) >= RedArrowCore) pureRed++;
                }
                else if (IsTargetPixel(px, TargetMarkerColor.White))
                {
                    white++;
                }
            }
        }
        return (red, pureRed, white);
    }

    private static bool MatchesPinnedColor(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d, TargetMarkerColor pinned)
    {
        // Dense 1x1 scan for tiny 1-px bearing arrows; 2x2 scan is plenty for larger ship brackets.
        int step = d.Cue == TargetCue.DirectionArrow ? 1 : 2;
        var (red, pureRed, white) = CountMarkerPixels(frame, width, height, d, step);
        if (d.Cue == TargetCue.DirectionArrow)
        {
            // A 1.0x red arrow contains pure HUD-red strokes (not orange asteroid highlights where G >> B)
            // and is compact (unlike a solid orange rock face filling hundreds of pixels).
            return pinned == TargetMarkerColor.Red
                ? pureRed >= 5
                : white >= 10 && pureRed < 5;
        }

        // For ship brackets, reject only when opposing color clearly dominates with negligible pinned-color pixels.
        return pinned == TargetMarkerColor.Red
            ? !(red < 4 && white >= 16)
            : !(white < 6 && red >= 10);
    }

    private static TargetMarkerColor? InferMarkerColor(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d)
    {
        var (red, pureRed, white) = CountMarkerPixels(frame, width, height, d, step: d.Cue == TargetCue.DirectionArrow ? 1 : 2);
        if (d.Cue == TargetCue.DirectionArrow)
        {
            if (pureRed >= 6) return TargetMarkerColor.Red;
            if (white >= 12 && pureRed < 4) return TargetMarkerColor.White;
            return null;
        }
        if (red >= 8 && red >= white * 2) return TargetMarkerColor.Red;
        if (white >= 12 && white >= red * 2) return TargetMarkerColor.White;
        return null;
    }

}
