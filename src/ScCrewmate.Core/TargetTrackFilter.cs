using System.Diagnostics;

namespace ScCrewmate.Core;

public readonly record struct TargetCandidate(
    double X,
    double Y,
    TargetCue Cue,
    double Confidence = 1.0,
    TargetMarkerColor? Color = null,
    double? Size = null,
    bool ImmediateConfirm = false);

public readonly record struct TrackLocality(
    double PredictedX,
    double PredictedY,
    double VelocityX,
    double VelocityY,
    double Radius,
    TargetCue Cue,
    TargetMarkerColor? Color,
    bool Confirmed);

public readonly record struct TrackDecision(
    TargetCandidate? Selected,
    TrackLocality? Locality,
    bool IsConfirmed,
    bool RejectedSpurious);

/// <summary>
/// Temporal target tracker with constant-velocity (alpha-beta) motion prediction, dynamic search locality,
/// nearest-to-predicted disambiguation, confidence hysteresis (lower bar inside predicted locality for
/// partial occlusions, higher bar outside to reject spurious flashes), and two-frame confirmation.
/// Shared by both the rule-based HUD reader and neural (YOLO/ONNX) HUD detectors.
/// </summary>
public sealed class TargetTrackFilter(
    double acquireConfidence = 0.45,
    double continueConfidence = 0.15,
    double? arrowAcquireConfidence = null,
    double? arrowContinueConfidence = null)
{
    private const double Alpha = 0.65;
    private const double Beta = 0.30;
    private const double MaxCoastSec = 0.25;
    private const double MaxConfirmGapSec = 0.16;
    private const double MaxVelocityPxPerSec = 1800.0;
    private const double VelocityDecayPerSec = 3.5;

    private const double ShipBaseRadiusPx = 48.0;
    private const double ShipGrowthPxPerSec = 420.0;
    private const double ShipMaxRadiusPx = 220.0;

    private const double ArrowBaseRadiusPx = 36.0;
    private const double ArrowGrowthPxPerSec = 260.0;
    private const double ArrowMaxRadiusPx = 140.0;

    private const double ConfirmRadiusShipPx = 44.0;
    private const double ConfirmRadiusArrowPx = 36.0;

    private readonly double _acquireConfidence = acquireConfidence;
    private readonly double _continueConfidence = Math.Min(continueConfidence, acquireConfidence);
    private readonly double _arrowAcquireConfidence = arrowAcquireConfidence ?? acquireConfidence;
    private readonly double _arrowContinueConfidence = Math.Min(arrowContinueConfidence ?? continueConfidence, arrowAcquireConfidence ?? acquireConfidence);

    private double AcquireThreshold(TargetCue cue) => cue == TargetCue.DirectionArrow ? _arrowAcquireConfidence : _acquireConfidence;
    private double ContinueThreshold(TargetCue cue) => cue == TargetCue.DirectionArrow ? _arrowContinueConfidence : _continueConfidence;

    private sealed class TrackState
    {
        public double X, Y, Vx, Vy;
        public TargetCue Cue;
        public TargetMarkerColor? Color;
        public double? Size;
        public long LastSeenAt;
        public int Hits;
    }

    private TrackState? _confirmed;
    private TrackState? _tentative;

    public bool HasConfirmedTrack => _confirmed is not null;

    public void Reset()
    {
        _confirmed = null;
        _tentative = null;
    }

    /// <summary>Returns the current motion-predicted locality where the tracked target is expected at <paramref name="now"/>.</summary>
    public TrackLocality? PredictLocality(long now)
    {
        if (_confirmed is not { } track) return null;
        double dt = ElapsedSeconds(track.LastSeenAt, now);
        if (dt < 0 || dt > MaxCoastSec) return null;
        return BuildLocality(track, dt, confirmed: true);
    }

    /// <summary>
    /// Returns the motion-predicted locality of either the active confirmed track or an in-flight tentative track,
    /// used to position a moving native-resolution neural crop before cold-start confirmation completes.
    /// </summary>
    public TrackLocality? PredictSearchLocality(long now)
    {
        if (PredictLocality(now) is { } confirmed) return confirmed;
        if (_tentative is not { } tentative) return null;
        double dt = ElapsedSeconds(tentative.LastSeenAt, now);
        if (dt < 0 || dt > MaxConfirmGapSec) return null;
        return BuildLocality(tentative, dt, confirmed: false);
    }

    /// <summary>
    /// Evaluates frame candidates against the active track's predicted locality and tentative confirmation state.
    /// Prefers candidates nearest the predicted position and rejects single-frame spurious jumps/flashes.
    /// </summary>
    public TrackDecision Update(ReadOnlySpan<TargetCandidate> candidates, long now)
    {
        if (_confirmed is { } expired && ElapsedSeconds(expired.LastSeenAt, now) > MaxCoastSec)
            _confirmed = null;
        if (_tentative is { } oldTentative && ElapsedSeconds(oldTentative.LastSeenAt, now) > MaxConfirmGapSec)
            _tentative = null;

        if (_confirmed is { } active)
        {
            double dt = Math.Max(0, ElapsedSeconds(active.LastSeenAt, now));
            var locality = BuildLocality(active, dt, confirmed: true);

            // 1. Prefer the candidate inside the predicted locality nearest to the predicted position.
            //    Accept lower confidence here because partial occlusions drop raw score at the expected location.
            TargetCandidate? matched = SelectBestInLocality(candidates, locality, active.Size);
            if (matched is { } hit)
            {
                UpdateTrack(active, hit, now, dt);
                _tentative = null;
                return new(hit, BuildLocality(active, 0, confirmed: true), IsConfirmed: true, RejectedSpurious: false);
            }

            // 2. Smooth arrow -> on-screen ship handoff when an immediate-confirm ship box appears.
            if (active.Cue == TargetCue.DirectionArrow)
            {
                TargetCandidate? immediateShip = SelectStrongestImmediateShip(candidates, active.Color);
                if (immediateShip is { } ship)
                {
                    _confirmed = CreateTrack(ship, now, hits: 2);
                    _tentative = null;
                    return new(ship, BuildLocality(_confirmed, 0, confirmed: true), IsConfirmed: true, RejectedSpurious: false);
                }
            }

            // 3. Distant candidates outside locality must clear the higher acquisition bar AND confirm over two frames.
            if (candidates.Length > 0)
            {
                if (TryConfirmTentative(candidates, now) is { } switched)
                {
                    _confirmed = switched;
                    _tentative = null;
                    return new(BestCandidateNear(candidates, switched.X, switched.Y, switched.Cue),
                        BuildLocality(switched, 0, confirmed: true), IsConfirmed: true, RejectedSpurious: false);
                }
                bool seeded = SeedTentative(candidates, now);
                return new(null, locality, IsConfirmed: false, RejectedSpurious: seeded);
            }

            return new(null, locality, IsConfirmed: false, RejectedSpurious: false);
        }

        // No active confirmed track (cold start).
        if (candidates.Length == 0) return new(null, null, IsConfirmed: false, RejectedSpurious: false);

        if (TryConfirmTentative(candidates, now) is { } promoted)
        {
            _confirmed = promoted;
            _tentative = null;
            return new(BestCandidateNear(candidates, promoted.X, promoted.Y, promoted.Cue),
                BuildLocality(promoted, 0, confirmed: true), IsConfirmed: true, RejectedSpurious: false);
        }

        var bestImmediate = SelectUniqueImmediate(candidates);
        if (bestImmediate is { } instant)
        {
            _confirmed = CreateTrack(instant, now, hits: 2);
            _tentative = null;
            return new(instant, BuildLocality(_confirmed, 0, confirmed: true), IsConfirmed: true, RejectedSpurious: false);
        }

        bool hasTentative = SeedTentative(candidates, now);
        var tentativeLoc = _tentative is { } t ? BuildLocality(t, 0, confirmed: false) : (TrackLocality?)null;
        return new(null, tentativeLoc, IsConfirmed: false, RejectedSpurious: hasTentative);
    }

    private static bool CompatibleCue(TargetCue a, TargetCue b)
    {
        if (a == b) return true;
        bool aShip = a is TargetCue.Brackets or TargetCue.LockReticle or TargetCue.Predicted;
        bool bShip = b is TargetCue.Brackets or TargetCue.LockReticle or TargetCue.Predicted;
        return aShip && bShip;
    }

    private static bool CompatibleColor(TargetMarkerColor? trackColor, TargetMarkerColor? candidateColor) =>
        !trackColor.HasValue || !candidateColor.HasValue || trackColor == candidateColor;

    private TargetCandidate? SelectBestInLocality(ReadOnlySpan<TargetCandidate> candidates, TrackLocality locality,
        double? previousSize)
    {
        TargetCandidate? best = null;
        double bestCost = double.MaxValue;
        double r2 = locality.Radius * locality.Radius;

        foreach (var c in candidates)
        {
            if (c.Confidence < ContinueThreshold(c.Cue)) continue;
            if (!CompatibleCue(locality.Cue, c.Cue) || !CompatibleColor(locality.Color, c.Color)) continue;
            if (previousSize is { } prevSize && c.Size is { } curSize && Math.Abs(curSize - prevSize) > prevSize * 0.45) continue;

            double dx = c.X - locality.PredictedX;
            double dy = c.Y - locality.PredictedY;
            double d2 = dx * dx + dy * dy;
            if (d2 > r2) continue;

            double normalizedDist = Math.Sqrt(d2) / Math.Max(1.0, locality.Radius);
            // Strongly prefer proximity to the motion-predicted point; use confidence as a gentle tiebreaker.
            double cost = normalizedDist - 0.20 * Math.Clamp(c.Confidence, 0, 1);
            if (cost < bestCost)
            {
                bestCost = cost;
                best = c;
            }
        }
        return best;
    }

    private TargetCandidate? SelectStrongestImmediateShip(ReadOnlySpan<TargetCandidate> candidates, TargetMarkerColor? color)
    {
        TargetCandidate? best = null;
        foreach (var c in candidates)
        {
            if (!c.ImmediateConfirm || c.Confidence < AcquireThreshold(c.Cue) || c.Cue is not (TargetCue.Brackets or TargetCue.LockReticle)) continue;
            if (!CompatibleColor(color, c.Color)) continue;
            if (best is null || c.Confidence > best.Value.Confidence) best = c;
        }
        return best;
    }

    private TargetCandidate? SelectUniqueImmediate(ReadOnlySpan<TargetCandidate> candidates)
    {
        TargetCandidate? best = null;
        int immediateCount = 0;
        foreach (var c in candidates)
        {
            if (!c.ImmediateConfirm || c.Confidence < AcquireThreshold(c.Cue)) continue;
            immediateCount++;
            if (best is null || c.Confidence > best.Value.Confidence) best = c;
        }
        return immediateCount == 1 ? best : null;
    }

    private TrackState? TryConfirmTentative(ReadOnlySpan<TargetCandidate> candidates, long now)
    {
        if (_tentative is not { } pending) return null;
        double dt = ElapsedSeconds(pending.LastSeenAt, now);
        if (dt <= 0 || dt > MaxConfirmGapSec) return null;

        double confirmRadius = pending.Cue == TargetCue.DirectionArrow ? ConfirmRadiusArrowPx : ConfirmRadiusShipPx;
        TargetCandidate? match = null;
        double bestDist = confirmRadius * confirmRadius;
        foreach (var c in candidates)
        {
            if (c.Confidence < AcquireThreshold(c.Cue)) continue;
            if (!CompatibleCue(pending.Cue, c.Cue) || !CompatibleColor(pending.Color, c.Color)) continue;
            if (pending.Size is { } s0 && c.Size is { } s1 && Math.Abs(s1 - s0) > s0 * 0.35) continue;
            double dx = c.X - pending.X, dy = c.Y - pending.Y;
            double d2 = dx * dx + dy * dy;
            if (d2 <= bestDist)
            {
                bestDist = d2;
                match = c;
            }
        }
        if (match is not { } confirmedHit) return null;

        double vx = Math.Clamp((confirmedHit.X - pending.X) / dt, -MaxVelocityPxPerSec, MaxVelocityPxPerSec);
        double vy = Math.Clamp((confirmedHit.Y - pending.Y) / dt, -MaxVelocityPxPerSec, MaxVelocityPxPerSec);
        return new TrackState
        {
            X = confirmedHit.X,
            Y = confirmedHit.Y,
            Vx = vx * 0.5, // Damped initial velocity to avoid noisy 2-frame velocity spikes.
            Vy = vy * 0.5,
            Cue = confirmedHit.Cue,
            Color = confirmedHit.Color ?? pending.Color,
            Size = confirmedHit.Size ?? pending.Size,
            LastSeenAt = now,
            Hits = pending.Hits + 1,
        };
    }

    private bool SeedTentative(ReadOnlySpan<TargetCandidate> candidates, long now)
    {
        TargetCandidate? best = null;
        double bestMargin = -1;
        foreach (var c in candidates)
        {
            double threshold = AcquireThreshold(c.Cue);
            if (c.Confidence < threshold) continue;
            // Prefer brackets over direction arrows when both are present at cold start, and compare margin above threshold.
            double margin = (c.Cue == TargetCue.Brackets ? 1.0 : 0.0) + (c.Confidence - threshold);
            if (best is null || margin > bestMargin)
            {
                bestMargin = margin;
                best = c;
            }
        }
        _tentative = best is { } b ? CreateTrack(b, now, hits: 1) : null;
        return _tentative is not null;
    }

    private static TargetCandidate? BestCandidateNear(ReadOnlySpan<TargetCandidate> candidates, double x, double y, TargetCue cue)
    {
        TargetCandidate? best = null;
        double bestD2 = double.MaxValue;
        foreach (var c in candidates)
        {
            if (!CompatibleCue(cue, c.Cue)) continue;
            double dx = c.X - x, dy = c.Y - y, d2 = dx * dx + dy * dy;
            if (d2 < bestD2) { bestD2 = d2; best = c; }
        }
        return best;
    }

    private static TrackState CreateTrack(TargetCandidate c, long now, int hits) => new()
    {
        X = c.X,
        Y = c.Y,
        Cue = c.Cue,
        Color = c.Color,
        Size = c.Size,
        LastSeenAt = now,
        Hits = hits,
    };

    private static void UpdateTrack(TrackState track, TargetCandidate hit, long now, double dt)
    {
        if (dt > 0.002)
        {
            double predX = track.X + track.Vx * dt;
            double predY = track.Y + track.Vy * dt;
            double rx = hit.X - predX;
            double ry = hit.Y - predY;
            track.X = predX + Alpha * rx;
            track.Y = predY + Alpha * ry;
            track.Vx = Math.Clamp(track.Vx + (Beta / dt) * rx, -MaxVelocityPxPerSec, MaxVelocityPxPerSec);
            track.Vy = Math.Clamp(track.Vy + (Beta / dt) * ry, -MaxVelocityPxPerSec, MaxVelocityPxPerSec);
        }
        else
        {
            track.X = hit.X;
            track.Y = hit.Y;
        }
        track.Cue = hit.Cue;
        track.Color = hit.Color ?? track.Color;
        track.Size = hit.Size ?? track.Size;
        track.LastSeenAt = now;
        track.Hits++;
    }

    private static TrackLocality BuildLocality(TrackState track, double dt, bool confirmed)
    {
        // Decay extrapolated velocity gently when coasting across missed frames so prediction doesn't run away.
        double decay = dt > 0 ? Math.Exp(-VelocityDecayPerSec * dt) : 1.0;
        double effectiveDt = dt > 0 ? (1.0 - decay) / VelocityDecayPerSec : 0.0;
        double predX = track.X + track.Vx * effectiveDt;
        double predY = track.Y + track.Vy * effectiveDt;
        double speed = Math.Sqrt(track.Vx * track.Vx + track.Vy * track.Vy);

        bool arrow = track.Cue == TargetCue.DirectionArrow;
        double baseR = arrow ? ArrowBaseRadiusPx : ShipBaseRadiusPx;
        double growth = arrow ? ArrowGrowthPxPerSec : ShipGrowthPxPerSec;
        double maxR = arrow ? ArrowMaxRadiusPx : ShipMaxRadiusPx;
        double radius = Math.Min(maxR, baseR + growth * dt + 0.35 * speed * dt);

        return new TrackLocality(predX, predY, track.Vx * decay, track.Vy * decay, radius, track.Cue, track.Color, confirmed);
    }

    private static double ElapsedSeconds(long earlier, long current) =>
        Stopwatch.GetElapsedTime(earlier, current).TotalSeconds;
}
