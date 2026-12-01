namespace StarCitizen.Crewmate.Core;

public enum UnreachableReason
{
    None,
    TraverseLimit,
    StuckSlew,
}

/// <summary>
/// Detects when the selected hostile cannot be reached by the turret — either because the HUD's crosshair
/// bars turned red/45° at a mechanical or hull obstruction limit, or because strong sustained stick input
/// produces no closing progress toward the target.
/// </summary>
public sealed class UnreachableTargetDetector
{
    public static readonly TimeSpan MaxCaptureGap = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan FlickerGrace = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan TraverseLimitDuration = TimeSpan.FromMilliseconds(1200);
    public static readonly TimeSpan StuckBracketsDuration = TimeSpan.FromMilliseconds(2000);
    public static readonly TimeSpan StuckVerticalArrowDuration = TimeSpan.FromMilliseconds(2500);
    public static readonly TimeSpan StuckHorizontalArrowDuration = TimeSpan.FromMilliseconds(4000);
    public static readonly TimeSpan CycleCooldown = TimeSpan.FromMilliseconds(2500);

    private const double StrongStickThreshold = 0.45;
    private const double LimitStickThreshold = 0.25;
    private const double BaseRingRadiusPx = 57.0;
    private const double BracketOutsideRingFactor = 1.35;
    private const double BracketProgressPx = 25.0;
    private const double LimitBracketProgressPx = 40.0;
    private const double VerticalArrowMinAbsY = 0.70;
    // cos(18.2 deg) ~= 0.95: bearing arrow staying inside an 18 deg cone means no directional progress.
    private const double ArrowSameBearingCos = 0.95;

    private TimeSpan? _lastHud;
    private TimeSpan? _lastCycleAt;

    private TimeSpan? _limitSince;
    private TimeSpan? _lastLimitSeen;
    private double? _limitBestBracketDist;

    private TimeSpan? _stuckSince;
    private TimeSpan? _lastStuckSeen;
    private TargetCue _stuckCue;
    private double? _stuckBestBracketDist;
    private (double X, double Y)? _stuckArrowDir;

    public UnreachableReason Update(TurretSample sample, TimeSpan now, bool manualActivity)
    {
        var sight = sample.Sight;
        if (manualActivity)
        {
            ClearProgress();
            return UnreachableReason.None;
        }

        if (_lastHud is { } prevHud && now - prevHud > MaxCaptureGap)
            ClearProgress();

        if (!sight.CapturedAt.HasValue)
            return UnreachableReason.None;

        _lastHud = now;

        if (sight.Ring != AimRing.Idle)
        {
            ClearProgress();
            return UnreachableReason.None;
        }

        if (_lastCycleAt is { } lastCycle && now - lastCycle < CycleCooldown)
        {
            ClearProgress();
            return UnreachableReason.None;
        }

        double stickMag = Math.Sqrt(sample.StickX * sample.StickX + sample.StickY * sample.StickY);
        double scale = sight.SightScale > 0.1 ? sight.SightScale : 1.0;

        var limitTrigger = UpdateTraverseLimit(sight, stickMag, scale, now);
        if (limitTrigger != UnreachableReason.None)
        {
            _lastCycleAt = now;
            ClearProgress();
            return limitTrigger;
        }

        var stuckTrigger = UpdateStuckSlew(sight, stickMag, scale, now);
        if (stuckTrigger != UnreachableReason.None)
        {
            _lastCycleAt = now;
            ClearProgress();
            return stuckTrigger;
        }

        return UnreachableReason.None;
    }

    public void Reset()
    {
        _lastHud = null;
        ClearProgress();
    }

    private UnreachableReason UpdateTraverseLimit(TurretSight sight, double stickMag, double scale, TimeSpan now)
    {
        bool activeLimit = sight.SightLimitReached &&
            (sight.HasTarget || sight.SelectedContactVisible || stickMag >= LimitStickThreshold);
        if (!activeLimit)
        {
            if (_lastLimitSeen is { } seen && now - seen > FlickerGrace)
                ClearLimit();
            return UnreachableReason.None;
        }

        _lastLimitSeen = now;
        if (sight.Cue is TargetCue.Brackets or TargetCue.LockReticle && sight.TargetOffset is { } off)
        {
            double dist = Math.Sqrt((double)off.X * off.X + (double)off.Y * off.Y);
            if (_limitBestBracketDist is not { } best)
            {
                _limitBestBracketDist = dist;
            }
            else if (dist <= best - LimitBracketProgressPx * scale)
            {
                // Target is closing meaningfully across a brief hull strut; restart the limit timer.
                _limitBestBracketDist = dist;
                _limitSince = now;
            }
        }

        _limitSince ??= now;
        return now - _limitSince.Value >= TraverseLimitDuration
            ? UnreachableReason.TraverseLimit
            : UnreachableReason.None;
    }

    private UnreachableReason UpdateStuckSlew(TurretSight sight, double stickMag, double scale, TimeSpan now)
    {
        if (stickMag < StrongStickThreshold)
        {
            if (_lastStuckSeen is { } seen && now - seen > FlickerGrace)
                ClearStuck();
            return UnreachableReason.None;
        }

        if (sight.Cue == TargetCue.Brackets && sight.TargetOffset is { } offset)
        {
            double dist = Math.Sqrt((double)offset.X * offset.X + (double)offset.Y * offset.Y);
            double outsideThreshold = BaseRingRadiusPx * BracketOutsideRingFactor * scale;
            if (dist <= outsideThreshold)
            {
                // Target is near/inside the aim ring, not pinned out of traverse.
                ClearStuck();
                return UnreachableReason.None;
            }

            if (_stuckCue != TargetCue.Brackets)
            {
                // Transitioning from DirectionArrow -> Brackets is real acquisition progress; restart timer.
                ClearStuck();
                _stuckCue = TargetCue.Brackets;
                _stuckBestBracketDist = dist;
                _stuckSince = _lastStuckSeen = now;
                return UnreachableReason.None;
            }

            _lastStuckSeen = now;
            if (_stuckBestBracketDist is not { } best || dist <= best - BracketProgressPx * scale)
            {
                _stuckBestBracketDist = dist;
                _stuckSince = now;
                return UnreachableReason.None;
            }

            _stuckSince ??= now;
            return now - _stuckSince.Value >= StuckBracketsDuration
                ? UnreachableReason.StuckSlew
                : UnreachableReason.None;
        }

        if (sight.Cue == TargetCue.DirectionArrow)
        {
            double len = Math.Sqrt(sight.X * sight.X + sight.Y * sight.Y);
            if (len < 0.1)
            {
                if (_lastStuckSeen is { } seen && now - seen > FlickerGrace)
                    ClearStuck();
                return UnreachableReason.None;
            }

            double ux = sight.X / len, uy = sight.Y / len;
            if (_stuckCue != TargetCue.DirectionArrow || _stuckArrowDir is not { } anchor)
            {
                ClearStuck();
                _stuckCue = TargetCue.DirectionArrow;
                _stuckArrowDir = (ux, uy);
                _stuckSince = _lastStuckSeen = now;
                return UnreachableReason.None;
            }

            _lastStuckSeen = now;
            double dot = ux * anchor.X + uy * anchor.Y;
            if (dot < ArrowSameBearingCos)
            {
                // Bearing rotated meaningfully — turret is turning relative to the target.
                _stuckArrowDir = (ux, uy);
                _stuckSince = now;
                return UnreachableReason.None;
            }

            _stuckSince ??= now;
            // Pitch limits are tighter (~90 deg max travel) than a 360-deg turret's 180-deg yaw sweep.
            var required = Math.Abs(uy) >= VerticalArrowMinAbsY
                ? StuckVerticalArrowDuration
                : StuckHorizontalArrowDuration;
            return now - _stuckSince.Value >= required
                ? UnreachableReason.StuckSlew
                : UnreachableReason.None;
        }

        if (_lastStuckSeen is { } lastSeen && now - lastSeen > FlickerGrace)
            ClearStuck();
        return UnreachableReason.None;
    }

    private void ClearProgress()
    {
        ClearLimit();
        ClearStuck();
    }

    private void ClearLimit()
    {
        _limitSince = _lastLimitSeen = null;
        _limitBestBracketDist = null;
    }

    private void ClearStuck()
    {
        _stuckSince = _lastStuckSeen = null;
        _stuckCue = TargetCue.None;
        _stuckBestBracketDist = null;
        _stuckArrowDir = null;
    }
}
