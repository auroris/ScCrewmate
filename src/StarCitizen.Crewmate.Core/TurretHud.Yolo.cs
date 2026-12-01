using System.Diagnostics;

namespace StarCitizen.Crewmate.Core;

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
        var expectedColor = EffectiveTargetColor;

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

            // Require physical HUD marker pixel evidence in the predicted box/arrow extent.
            // When target color is pinned (--target-color) or already latched for the active engagement,
            // enforce that exact color; on cold start in auto mode, require genuine red or white evidence
            // so empty crosshairs, kill-feed text, and bare space/asteroids can never self-lock.
            bool centeredLargeOnIdleSight = d.Cue == TargetCue.Brackets && !sight.GreenRing &&
                d.SizePx >= 140.0 * viewport.Scale && sd2 <= (24.0 * viewport.Scale) * (24.0 * viewport.Scale);
            double excludeSightRadius = centeredLargeOnIdleSight ? 64.0 * viewport.Scale : 0.0;
            if (expectedColor is { } requiredColor)
            {
                if (!HasMarkerEvidence(frame, viewport.Width, viewport.Height, d, requiredColor, nativeSightCenter, excludeSightRadius))
                    continue;
            }
            else if (!HasMarkerEvidence(frame, viewport.Width, viewport.Height, d, TargetMarkerColor.Red, nativeSightCenter, 0.0) &&
                     !HasMarkerEvidence(frame, viewport.Width, viewport.Height, d, TargetMarkerColor.White, nativeSightCenter, excludeSightRadius))
            {
                continue;
            }

            if (d.Cue == TargetCue.Brackets && d.Confidence >= NeuralBracketAcquireConfidence)
                hasStrongBrackets = true;

            // Keep Color null unless pinned or latched, and leave Size null so rule-based corner diagonals
            // hand off cleanly to YOLO boxes.
            _neuralCandidates.Add(new TargetCandidate(
                d.X,
                d.Y,
                d.Cue,
                d.Confidence,
                expectedColor,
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
        var displayColor = expectedColor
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
    private const int MarkerSquareMaxRadius = 56;
    private const int MarkerBandMaxRadius = 220;

    private static (int Red, int PureRed, int Orange, int White) CountMarkerPixels(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d, int step,
        int maxRadius = MarkerBandMaxRadius)
    {
        int radius = d.Cue == TargetCue.DirectionArrow
            ? 16
            : Math.Clamp((int)Math.Round(d.SizePx * 0.58), 16, maxRadius);
        // The band is read at every pixel: the one-pixel corner strokes slip between a coarser grid.
        int inner = 0;
        if (radius > MarkerSquareMaxRadius)
        {
            inner = radius - Math.Max(20, radius / 3);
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
                else if (IsTargetPixel(px, TargetMarkerColor.White, whiteMinimum: 165))
                {
                    white++;
                }
            }
        }
        return (red, pureRed, orange, white);
    }

    /// <summary>
    /// Verifies physical HUD marker pixel evidence inside the predicted detection box.
    /// For bearing arrows, checks compact pure HUD-red or crisp white arrow strokes.
    /// For ship brackets, scans the full predicted extent (or corner band for large ships up to 440 px)
    /// and requires genuine bracket strokes in both upper and lower halves across at least two quadrants,
    /// eliminating empty-crosshair, kill-feed-below-crosshair, and orange-fireball false locks on any ship.
    /// </summary>
    private static bool HasMarkerEvidence(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d,
        TargetMarkerColor color, Point sightCenter, double excludeSightRadius)
    {
        if (d.Cue == TargetCue.DirectionArrow)
        {
            var (_, arrowPureRed, _, arrowWhite) = CountMarkerPixels(frame, width, height, d, step: 1, maxRadius: 16);
            return color == TargetMarkerColor.Red
                ? arrowPureRed >= 5
                : arrowWhite >= 10 && arrowPureRed < 5;
        }

        // Scan the full predicted box (no inner blind hole) so oversized YOLO boxes that include a ship's
        // nameplate below a compact fighter still observe all four corners inside the central region.
        // When checking white evidence on a huge box centered directly on our idle crosshair, exclude our own
        // crosshair reticle disc so our own white/cyan crosshair bars cannot masquerade as white ship brackets.
        int radius = Math.Clamp((int)Math.Round(d.SizePx * 0.58), 16, MarkerBandMaxRadius);
        double excludeR2 = color == TargetMarkerColor.White && excludeSightRadius > 0
            ? excludeSightRadius * excludeSightRadius
            : 0.0;
        int cx = (int)Math.Round(d.X), cy = (int)Math.Round(d.Y);
        int x0 = Math.Max(0, cx - radius);
        int x1 = Math.Min(width - 1, cx + radius);
        int y0 = Math.Max(0, cy - radius);
        int y1 = Math.Min(height - 1, cy + radius);

        int pureRed = 0, orange = 0, white = 0;
        int up = 0, down = 0, q0 = 0, q1 = 0, q2 = 0, q3 = 0;
        bool wantRed = color == TargetMarkerColor.Red;

        for (int y = y0; y <= y1; y++)
        {
            int row = y * width;
            bool isUp = y <= cy + 3;
            bool isDown = y >= cy - 3;
            double sdy = y - sightCenter.Y;
            double sdy2 = sdy * sdy;
            for (int x = x0; x <= x1; x++)
            {
                if (excludeR2 > 0)
                {
                    double sdx = x - sightCenter.X;
                    if (sdx * sdx + sdy2 <= excludeR2) continue;
                }
                int px = frame[row + x];
                var (r, g, b) = Channels(px);
                bool matched = false;
                if (r > 58 && r > g + 30 && r > b + 25)
                {
                    if (RedMarkerStrength(r, g, b) >= RedArrowCore)
                    {
                        pureRed++;
                        matched = wantRed;
                    }
                    else if (r >= 120 && g > b + 24)
                    {
                        orange++;
                    }
                }
                else
                {
                    int min = Math.Min(r, Math.Min(g, b));
                    int max = Math.Max(r, Math.Max(g, b));
                    if (min >= 165 && max - min <= 42)
                    {
                        white++;
                        matched = !wantRed;
                    }
                }
                if (!matched) continue;
                if (isUp)
                {
                    up++;
                    if (x <= cx + 3) q0++;
                    if (x >= cx - 3) q1++;
                }
                if (isDown)
                {
                    down++;
                    if (x <= cx + 3) q2++;
                    if (x >= cx - 3) q3++;
                }
            }
        }

        int quads = (q0 > 0 ? 1 : 0) + (q1 > 0 ? 1 : 0) + (q2 > 0 ? 1 : 0) + (q3 > 0 ? 1 : 0);
        if (wantRed)
        {
            return pureRed >= 4 && up >= 1 && down >= 1 && quads >= 2 &&
                !(pureRed < 6 && white >= 24 && white >= pureRed * 4) &&
                !(orange >= 60 && pureRed < 8);
        }
        return white >= 6 && up >= 1 && down >= 1 && quads >= 2 &&
            !(white < 12 && pureRed >= 10);
    }

    private static TargetMarkerColor? InferMarkerColor(ReadOnlySpan<int> frame, int width, int height, NeuralHudDetection d)
    {
        var (red, pureRed, _, white) = CountMarkerPixels(frame, width, height, d, step: 1, maxRadius: MarkerBandMaxRadius);
        if (d.Cue == TargetCue.DirectionArrow)
        {
            if (pureRed >= 5) return TargetMarkerColor.Red;
            if (white >= 10 && pureRed < 5) return TargetMarkerColor.White;
            return null;
        }
        if (pureRed >= 4 && pureRed >= white * 2) return TargetMarkerColor.Red;
        if (white >= 8 && white >= pureRed * 2 && white >= red) return TargetMarkerColor.White;
        if (red >= 8 && red >= white * 2) return TargetMarkerColor.Red;
        if (white >= 12 && white >= red * 2) return TargetMarkerColor.White;
        return null;
    }

}
