namespace ScCrewmate.Core;

/// <summary>Schedules the turret's recenter hold and nearest-hostile tap from the gunner loop.</summary>
public sealed class TurretKeyboardControls(IKeyboardOutput keyboard, Func<bool> readManualActivity,
    Func<bool> gameAcceptsKeys, TimeProvider? clock = null)
{
    private static readonly TimeSpan RecenterInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RecenterHold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ContactLossDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TargetRetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxCaptureGap = TimeSpan.FromMilliseconds(150);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private TimeSpan? _idleSince, _recenterDown;
    private TimeSpan? _targetMissingSince, _targetDown, _lastTargetTap, _lastHud;
    private bool _gunnerWasActive;

    public void Update(TurretSample sample)
    {
        if (!gameAcceptsKeys())
        {
            Reset();
            return;
        }
        var now = _clock.GetElapsedTime(0);
        UpdateRecenter(sample, now);
        UpdateTarget(sample.Sight, now);
    }

    private void UpdateRecenter(TurretSample sample, TimeSpan now)
    {
        bool gunnerActive = sample.StickX != 0 || sample.StickY != 0 || sample.Firing;
        bool activity = readManualActivity() || gunnerActive || _gunnerWasActive;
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

    private void UpdateTarget(TurretSight sight, TimeSpan now)
    {
        if (_targetDown is { } tapped && now - tapped >= KeyMirrorReceiver.TapLength)
            Release(ScanCodes.D5, ref _targetDown);

        // A missed poll can bridge adjacent game frames. A menu or a long capture gap breaks the observation.
        if (_lastHud is null || now - _lastHud > MaxCaptureGap) _targetMissingSince = null;
        if (!sight.CapturedAt.HasValue) return;
        _lastHud = now;
        if (sight.Ring != AimRing.Idle || sight.Cue != TargetCue.None || sight.SelectedContactVisible)
        {
            _targetMissingSince = null;
            return;
        }
        _targetMissingSince ??= now;
        if (now - _targetMissingSince.Value >= ContactLossDelay &&
            (_lastTargetTap is null || now - _lastTargetTap >= TargetRetryInterval))
        {
            keyboard.KeyDown(ScanCodes.D5);
            _targetDown = _lastTargetTap = now;
        }
    }

    public void Reset()
    {
        _gunnerWasActive = false;
        _idleSince = _targetMissingSince = _lastHud = null;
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
