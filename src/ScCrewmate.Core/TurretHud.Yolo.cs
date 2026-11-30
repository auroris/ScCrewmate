using System.Diagnostics;

namespace ScCrewmate.Core;

public sealed partial class TurretHud
{
    // Calibrated on the validation split for native 1:1 512x512 YOLO11n v3:
    // higher bar for cold-start acquisition outside expected locality, lower bar inside predicted locality.
    private const double NeuralBracketAcquireConfidence = 0.60;
    private const double NeuralBracketContinueConfidence = 0.24;
    private const double NeuralArrowAcquireConfidence = 0.20;
    private const double NeuralArrowContinueConfidence = 0.08;
    private const double FullSweepCooldownMs = 60.0;
    // While a locality coasts after a crop miss, sweep about every third 60 Hz capture (three frames are 50 ms,
    // so a little under that). The crop still runs every frame.
    private const double TrackingSweepCooldownMs = 45.0;
    private const double NeuralRetryDelayMs = 30_000.0;

    private long _lastFullSweepAt;
    private readonly List<TargetCandidate> _neuralCandidates = new(16);
    private long _neuralDisabledAt;
    private bool _neuralRetryFailed;

    /// <summary>
    /// Raised once each time the neural detector throws and is switched off. The reader then uses the rule-based
    /// HUD reader alone, tries the detector once more after 30 seconds, and stays on rules if that attempt fails too.
    /// </summary>
    public event Action<Exception>? NeuralDetectorFailed;

    /// <summary>True while a detector failure has switched neural detection off.</summary>
    public bool NeuralDisabled { get; private set; }

    private MarkerReading? ReadNeural(ReadOnlySpan<int> frame, Viewport viewport, ReadOnlySpan<int> sightPixels, Point c, TurretSight sight,
        MarkerReading? last, long? capturedAt)
    {
        if (neuralDetector is null || detectionMode == HudDetectionMode.RulesOnly) return null;

        long now = capturedAt ?? Stopwatch.GetTimestamp();
        if (!NeuralAvailable(now)) return null;
        TrackLocality? searchLocality = capturedAt.HasValue ? _trackFilter.PredictSearchLocality(now) : null;

        if (searchLocality is { } loc)
        {
            // Fast path: single native 1:1 512x512 moving crop centered on motion-predicted locality (~3.8 ms on DirectML).
            if (DetectCrop(frame, viewport, loc.PredictedX, loc.PredictedY, now) is not { } cropDets) return null;
            bool plausible = HasPlausibleNeuralMatch(cropDets, loc, sight.GreenRing);
            if (plausible)
            {
                var cropHit = EvaluateNeuralDetections(frame, viewport, sightPixels, c, sight, last, cropDets, now, capturedAt.HasValue);
                if (cropHit is not null) return cropHit;
            }

            // Moving crop missed. A full-screen tile sweep can find the target elsewhere, but repeating one on every
            // coasting frame cost a 12-tile batch per capture. Between sweeps, the crop's detections update the track.
            if (!CanRunFullSweep(now, TrackingSweepCooldownMs))
                return plausible ? null : EvaluateNeuralDetections(frame, viewport, sightPixels, c, sight, last, cropDets, now, capturedAt.HasValue);
            _lastFullSweepAt = now;
            if (DetectFullScreen(frame, viewport, now) is not { } sweepDets) return null;
            // The track filter evaluates a repeated update at the same timestamp from the frame's starting state.
            return EvaluateNeuralDetections(frame, viewport, sightPixels, c, sight, last, sweepDets, now, capturedAt.HasValue);
        }

        // Cold start (no active track): throttle full-screen tile sweep to keep idle 60 Hz polling lightweight.
        if (!CanRunFullSweep(now, FullSweepCooldownMs)) return null;
        _lastFullSweepAt = now;
        if (DetectFullScreen(frame, viewport, now) is not { } coldDets) return null;
        return EvaluateNeuralDetections(frame, viewport, sightPixels, c, sight, last, coldDets, now, capturedAt.HasValue);
    }

    // A detector failure (a DirectML device removal, a driver reset, a bad model) must never stop the HUD reader.
    private bool NeuralAvailable(long now) =>
        !NeuralDisabled ||
        (!_neuralRetryFailed && (now < _neuralDisabledAt ||
            Stopwatch.GetElapsedTime(_neuralDisabledAt, now).TotalMilliseconds >= NeuralRetryDelayMs));

    private IReadOnlyList<NeuralHudDetection>? DetectCrop(ReadOnlySpan<int> frame, Viewport viewport, double x, double y, long now)
    {
        try { return NeuralSucceeded(neuralDetector!.DetectCrop(frame, viewport.Width, viewport.Height, x, y)); }
        catch (Exception error) { NeuralFailed(error, now); return null; }
    }

    private IReadOnlyList<NeuralHudDetection>? DetectFullScreen(ReadOnlySpan<int> frame, Viewport viewport, long now)
    {
        try { return NeuralSucceeded(neuralDetector!.DetectFullScreen(frame, viewport.Width, viewport.Height)); }
        catch (Exception error) { NeuralFailed(error, now); return null; }
    }

    private IReadOnlyList<NeuralHudDetection> NeuralSucceeded(IReadOnlyList<NeuralHudDetection> detections)
    {
        // A successful retry switches neural detection back on.
        NeuralDisabled = false;
        return detections;
    }

    private void NeuralFailed(Exception error, long now)
    {
        if (NeuralDisabled)
        {
            // The one retry failed as well: stay on the rule reader.
            _neuralRetryFailed = true;
            return;
        }
        NeuralDisabled = true;
        _neuralRetryFailed = false;
        _neuralDisabledAt = now;
        NeuralDetectorFailed?.Invoke(error);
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

    private bool CanRunFullSweep(long now, double cooldownMs) =>
        _lastFullSweepAt == 0 ||
        now < _lastFullSweepAt ||
        Stopwatch.GetElapsedTime(_lastFullSweepAt, now).TotalMilliseconds >= cooldownMs;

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
        var (minArrowR, maxArrowR) = YoloCropHelper.ArrowOrbitRadius(viewport.Scale);

        bool recentCentralShip = sight.CapturedAt is { } nowTime && _lastBox is { } recentShip &&
            Stopwatch.GetElapsedTime(recentShip.Time, nowTime).TotalMilliseconds <= MaxPredictionAgeMs &&
            DistanceSquared(recentShip.Center, new Point(Middle, Middle)) <= 120 * 120;
        bool redSightBars = sight.SightLimitReached;
        var nativeSightCenter = viewport.ToFrame(c);
        double redArrowRejectR2 = (82.0 * viewport.Scale) * (82.0 * viewport.Scale);
        double redBracketRejectR2 = (34.0 * viewport.Scale) * (34.0 * viewport.Scale);
        double greenBracketMaxR2 = (140.0 * viewport.Scale) * (140.0 * viewport.Scale);
        TrackLocality? confirmedLocality = hasTimestamp ? _trackFilter.PredictLocality(now) : null;
        bool checkNameplates = detectionMode == HudDetectionMode.Hybrid;

        foreach (var d in detections)
        {
            double sdx = d.X - nativeSightCenter.X, sdy = d.Y - nativeSightCenter.Y;
            double sd2 = sdx * sdx + sdy * sdy;
            if (redSightBars)
            {
                // Reject false bearing arrows sitting on our own red traversal-limit crosshair bars,
                // and reject 45-deg red X crosshair bars mistaken for centered brackets while not green-locked.
                if (d.Cue == TargetCue.DirectionArrow && sd2 <= redArrowRejectR2) continue;
                if (d.Cue == TargetCue.Brackets && !sight.GreenRing && sd2 <= redBracketRejectR2) continue;
            }
            if (d.Cue == TargetCue.Brackets)
            {
                // While the auto-gimbal ring is bright green, the real target is near the sight;
                // never snap across the screen to a side-panel hologram or distant distractor.
                if (sight.GreenRing && sd2 > greenBracketMaxR2) continue;
                // Never cold-acquire cockpit HUD panels (left canopy ammo readout or right contact hologram);
                // an already-confirmed moving track may still pass through those screen edges.
                if (ShipTargetBox.InInstrumentPanel((int)Math.Round(d.X), (int)Math.Round(d.Y), viewport.Width, viewport.Height))
                {
                    bool continuingInLocality = confirmedLocality is { } cl &&
                        (d.X - cl.PredictedX) * (d.X - cl.PredictedX) + (d.Y - cl.PredictedY) * (d.Y - cl.PredictedY) <= cl.Radius * cl.Radius;
                    if (!continuingInLocality) continue;
                }
                // Reject neural bracket hits centered directly on a ship's two-line red nameplate text.
                if (checkNameplates && _shipBox.IsOnNameplate(d.X, d.Y)) continue;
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
        // Read the color over the selected detection's own extent: a fixed small window sat on a large ship's hull.
        double selectedSize = 40;
        foreach (var d in detections)
        {
            if (d.X == selected.X && d.Y == selected.Y && d.Cue == selected.Cue)
            {
                selectedSize = d.SizePx;
                break;
            }
        }
        var displayColor = selectedColor
            ?? InferMarkerColor(frame, viewport.Width, viewport.Height,
                new NeuralHudDetection(selected.X, selected.Y, selected.Cue, selected.Confidence, selectedSize))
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
            // YOLO never sees the nameplate. Carry the offset the rule reader measured only while that sighting is recent.
            var nameOffset = _nameplateSeenAt is { } seen && Recent(seen, time) ? prior?.NameOffset : null;
            var current = new BoxReading(target, selected.Size ?? prior?.Diagonal, nameOffset, time);
            aim = Project(prior, current);
            measurement = current;
        }
        var trackedSight = FollowBrackets(target, aim, c, baseSight);
        return new MarkerReading(trackedSight, target, measurement);
    }

    // Up to this half-width the whole square around a ship box is sampled. Beyond it only a band inside the
    // square's edge is, where the four corner glyphs sit, so a large ship's hull cannot outvote its marker color.
    private const int MarkerSquareMaxRadius = 48;
    private const int MarkerBandMaxRadius = 180;

    /// <param name="maxRadius">
    /// <see cref="MarkerSquareMaxRadius"/> keeps the plain square that the pinned-color thresholds were tuned on;
    /// <see cref="MarkerBandMaxRadius"/> switches large boxes to the corner band.
    /// </param>
    private static (int Red, int PureRed, int Orange, int White) CountMarkerPixels(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d, int step,
        int maxRadius = MarkerSquareMaxRadius)
    {
        int radius = d.Cue == TargetCue.DirectionArrow
            ? 16
            : Math.Clamp((int)Math.Round(d.SizePx * 0.55), 14, maxRadius);
        // The band is read at every pixel: the one-pixel corner strokes slip between a coarser grid.
        int inner = 0;
        if (radius > MarkerSquareMaxRadius)
        {
            inner = radius - Math.Max(14, radius / 4);
            step = 1;
        }
        int cx = (int)Math.Round(d.X), cy = (int)Math.Round(d.Y);
        int x0 = Math.Max(0, cx - radius);
        int x1 = Math.Min(width - 1, cx + radius);
        int y0 = Math.Max(0, cy - radius);
        int y1 = Math.Min(height - 1, cy + radius);
        int red = 0, pureRed = 0, orange = 0, white = 0;
        for (int y = y0; y <= y1; y += step)
        {
            int row = y * width;
            bool innerRow = Math.Abs(y - cy) < inner;
            for (int x = x0; x <= x1; x += step)
            {
                if (innerRow && Math.Abs(x - cx) < inner) continue;
                int px = frame[row + x];
                if (IsTargetPixel(px, TargetMarkerColor.Red))
                {
                    red++;
                    var (r, g, b) = Channels(px);
                    if (RedMarkerStrength(r, g, b) >= RedArrowCore) pureRed++;
                    else if (r >= 120 && g > b + 24) orange++;
                }
                else if (IsTargetPixel(px, TargetMarkerColor.White))
                {
                    white++;
                }
            }
        }
        return (red, pureRed, orange, white);
    }

    private static bool MatchesPinnedColor(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d, TargetMarkerColor pinned)
    {
        // Dense 1x1 scan for tiny 1-px bearing arrows; 2x2 scan is plenty for larger ship brackets.
        int step = d.Cue == TargetCue.DirectionArrow ? 1 : 2;
        var (red, pureRed, orange, white) = CountMarkerPixels(frame, width, height, d, step);
        if (d.Cue == TargetCue.DirectionArrow)
        {
            // A 1.0x red arrow contains pure HUD-red strokes (not orange asteroid highlights where G >> B)
            // and is compact (unlike a solid orange rock face filling hundreds of pixels).
            return pinned == TargetMarkerColor.Red
                ? pureRed >= 5
                : white >= 10 && pureRed < 5;
        }

        // For ship brackets, reject when opposing color dominates or a bright orange explosion fills the box
        // without pure HUD-red bracket strokes.
        return pinned == TargetMarkerColor.Red
            ? !(red < 4 && white >= 16) && !(orange >= 35 && pureRed < 8)
            : !(white < 6 && red >= 10);
    }

    private static TargetMarkerColor? InferMarkerColor(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d)
    {
        var (red, pureRed, _, white) = CountMarkerPixels(frame, width, height, d, step: d.Cue == TargetCue.DirectionArrow ? 1 : 2,
            maxRadius: MarkerBandMaxRadius);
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
