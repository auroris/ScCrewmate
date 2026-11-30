namespace ScCrewmate.Core;

/// <summary>Schedules the turret's recenter hold, nearest-hostile acquisition, and unreachable-target cycling from the gunner loop.</summary>
public sealed class TurretKeyboardControls(IKeyboardOutput keyboard, Func<bool> readManualActivity,
    Func<bool> gameAcceptsKeys, TimeProvider? clock = null)
{
    /// <summary>How long a tapped key stays down.</summary>
    public static readonly TimeSpan TapLength = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan RecenterInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RecenterHold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ContactLossDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TargetRetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxCaptureGap = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan CycleSettleDuration = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan CycleNoticeDuration = TimeSpan.FromMilliseconds(1500);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly UnreachableTargetDetector _unreachable = new();
    private TimeSpan? _idleSince, _recenterDown;
    private TimeSpan? _targetMissingSince, _targetDown, _lastTargetTap, _lastHud;
    private TimeSpan? _cycleSettleUntil, _lastUnreachableCycleAt;
    private bool _gunnerWasActive;
    private volatile bool _cycleUnreachableEnabled = true;

    public bool CycleUnreachableEnabled
    {
        get => _cycleUnreachableEnabled;
        set => _cycleUnreachableEnabled = value;
    }

    public int UnreachableCycleCount { get; private set; }
    public UnreachableReason LastCycleReason { get; private set; }

    /// <summary>True briefly after cycling an unreachable target so the turret can lift off its traverse stop.</summary>
    public bool IsSettlingAfterCycle =>
        _cycleSettleUntil is { } until && _clock.GetElapsedTime(0) < until;

    /// <summary>Recent unreachable-cycle reason for operator status display (clears after 1.5 s).</summary>
    public UnreachableReason RecentCycleReason =>
        _lastUnreachableCycleAt is { } at && _clock.GetElapsedTime(0) - at < CycleNoticeDuration
            ? LastCycleReason
            : UnreachableReason.None;

    public void Update(TurretSample sample)
    {
        if (!gameAcceptsKeys())
        {
            Reset();
            return;
        }
        var now = _clock.GetElapsedTime(0);
        bool manualActivity = readManualActivity();
        UpdateRecenter(sample, now, manualActivity);
        UpdateTarget(sample, now, manualActivity);
    }

    private void UpdateRecenter(TurretSample sample, TimeSpan now, bool manualActivity)
    {
        bool gunnerActive = sample.StickX != 0 || sample.StickY != 0 || sample.Firing;
        bool activity = manualActivity || gunnerActive || _gunnerWasActive;
        _gunnerWasActive = gunnerActive;
        if (activity) _idleSince = now;
        _idleSince ??= now;
        if (_recenterDown is { } started && (activity || now - started >= RecenterHold))
            Release(ScanCodes.C, ref _recenterDown);
        else if (_recenterDown is null && now - _idleSince.Value >= RecenterInterval)
        {
            keyboard.KeyDown(ScanCodes.C);
            _recenterDown = _idleSince = now;
        }
    }

    private void UpdateTarget(TurretSample sample, TimeSpan now, bool manualActivity)
    {
        if (_targetDown is { } tapped && now - tapped >= TapLength)
            Release(ScanCodes.D5, ref _targetDown);

        var sight = sample.Sight;
        // A missed poll can bridge adjacent game frames. A menu or a long capture gap breaks the observation.
        if (_lastHud is null || now - _lastHud > MaxCaptureGap) _targetMissingSince = null;
        if (!sight.CapturedAt.HasValue) return;
        _lastHud = now;

        bool missingContact = sight.Ring == AimRing.Idle && sight.Cue == TargetCue.None && !sight.SelectedContactVisible;
        if (missingContact)
        {
            if (_cycleUnreachableEnabled) _unreachable.Update(sample, now, manualActivity);
            else _unreachable.Reset();
            _targetMissingSince ??= now;
            if (now - _targetMissingSince.Value >= ContactLossDelay &&
                (_lastTargetTap is null || now - _lastTargetTap >= TargetRetryInterval))
            {
                keyboard.KeyDown(ScanCodes.D5);
                _targetDown = _lastTargetTap = now;
            }
            return;
        }

        _targetMissingSince = null;
        if (!_cycleUnreachableEnabled)
        {
            _unreachable.Reset();
            return;
        }

        var reason = _unreachable.Update(sample, now, manualActivity);
        if (reason != UnreachableReason.None && _targetDown is null)
        {
            // In Star Citizen, key 5 cycles to the next hostile when a target is already selected.
            keyboard.KeyDown(ScanCodes.D5);
            _targetDown = _lastTargetTap = _lastUnreachableCycleAt = now;
            _cycleSettleUntil = now + CycleSettleDuration;
            LastCycleReason = reason;
            UnreachableCycleCount++;
        }
    }

    public void Reset()
    {
        _gunnerWasActive = false;
        _idleSince = _targetMissingSince = _lastHud = _cycleSettleUntil = null;
        _unreachable.Reset();
        try { Release(ScanCodes.C, ref _recenterDown); }
        finally { Release(ScanCodes.D5, ref _targetDown); }
    }

    private void Release(ushort scanCode, ref TimeSpan? pressedAt)
    {
        if (!pressedAt.HasValue) return;
        keyboard.KeyUp(scanCode);
        pressedAt = null;
    }
}
