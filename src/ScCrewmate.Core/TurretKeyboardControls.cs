namespace ScCrewmate.Core;

/// <summary>Schedules the turret's recenter hold, nearest-hostile acquisition, and unreachable-target cycling from the gunner loop.</summary>
public sealed class TurretKeyboardControls(IKeyboardOutput keyboard, Func<bool> readManualActivity,
    Func<bool> gameAcceptsKeys, TimeProvider? clock = null, IJoystickOutput? joystick = null,
    OutputBindings? outputs = null, Func<bool>? vjoyOutputAllowed = null)
{
    /// <summary>How long a tapped control stays active.</summary>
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
    private readonly ActionOutput _output = new(joystick, keyboard);
    private readonly ActionBinding _targetBinding = (outputs ?? ControlBindings.Default.Outputs).TargetHostile;
    private readonly ActionBinding _recenterBinding = (outputs ?? ControlBindings.Default.Outputs).RecenterTurret;
    private readonly Func<bool> _vjoyAllowed = vjoyOutputAllowed ?? (() => true);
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

    private bool CanSend(ActionBinding binding) => binding.IsKeyboard ? gameAcceptsKeys() : _vjoyAllowed();

    public void Update(TurretSample sample)
    {
        bool canRecenter = CanSend(_recenterBinding);
        bool canTarget = CanSend(_targetBinding);
        if (!canRecenter && !canTarget)
        {
            Reset();
            return;
        }
        var now = _clock.GetElapsedTime(0);
        bool manualActivity = readManualActivity();
        if (canRecenter)
        {
            UpdateRecenter(sample, now, manualActivity);
        }
        else
        {
            _idleSince = null;
            Release(_recenterBinding, ref _recenterDown);
        }

        if (canTarget)
        {
            UpdateTarget(sample, now, manualActivity);
        }
        else
        {
            _targetMissingSince = _lastHud = _cycleSettleUntil = null;
            _unreachable.Reset();
            Release(_targetBinding, ref _targetDown);
        }
    }

    private void UpdateRecenter(TurretSample sample, TimeSpan now, bool manualActivity)
    {
        bool gunnerActive = sample.StickX != 0 || sample.StickY != 0 || sample.Firing;
        bool activity = manualActivity || gunnerActive || _gunnerWasActive;
        _gunnerWasActive = gunnerActive;
        if (activity) _idleSince = now;
        _idleSince ??= now;
        if (_recenterDown is { } started && (activity || now - started >= RecenterHold))
            Release(_recenterBinding, ref _recenterDown);
        else if (_recenterDown is null && now - _idleSince.Value >= RecenterInterval)
        {
            _output.Set(_recenterBinding, true);
            _recenterDown = _idleSince = now;
        }
    }

    private void UpdateTarget(TurretSample sample, TimeSpan now, bool manualActivity)
    {
        if (_targetDown is { } tapped && now - tapped >= TapLength)
            Release(_targetBinding, ref _targetDown);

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
                _output.Set(_targetBinding, true);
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
            // In Star Citizen, target nearest hostile also cycles to the next hostile when a target is selected.
            _output.Set(_targetBinding, true);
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
        try { Release(_recenterBinding, ref _recenterDown); }
        finally { Release(_targetBinding, ref _targetDown); }
    }

    private void Release(ActionBinding binding, ref TimeSpan? pressedAt)
    {
        if (!pressedAt.HasValue) return;
        _output.Set(binding, false);
        pressedAt = null;
    }
}
