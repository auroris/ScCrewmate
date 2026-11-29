using System.Diagnostics;

namespace ScCrewmate.Core;

public enum TrackingMode { Production, Debug }
public enum SteeringState { Neutral, Tracking, HoldingTurn, Decaying }

public readonly record struct TurretSample(TurretSight Sight, double StickX, double StickY, bool Firing)
{
    public SteeringState Steering { get; init; }
}

/// <summary>The sole owner of the turret axes and fire button. Every press requires a fresh HUD reading.</summary>
public sealed class TurretGunner(IJoystickOutput joystick, Func<TurretSight> readSight, Func<bool> gameFocused,
    TrackingMode mode = TrackingMode.Production, TurretKeyboardControls? keyboardControls = null)
{
    private readonly Lock _sync = new();
    private readonly TurretController _controller = new();
    private bool _track, _autoFire, _attention;
    private bool _engagedByButton, _paused, _firing, _followingBrackets;
    private double _x, _y;
    private TurretSight _sight;
    private (long At, double X, double Y)? _lostTurn;
    private long? _greenFadedAt;

    public (TargetCue Cue, bool Firing, bool Paused) Status
    {
        get { lock (_sync) return (_sight.Cue, _firing, _paused); }
    }

    public void SetModes(bool track, bool autoFire, bool attention)
    {
        lock (_sync)
        {
            (_track, _autoFire, _attention) = (track, autoFire, attention);
            if (!attention) _engagedByButton = _paused = false;
            bool disabled = !track && !autoFire && !attention;
            if (disabled) _sight = default;
            // Turning a mode off releases its output immediately. Enabling one waits for the next frame.
            bool keepAxes = !_paused && (_track || _engagedByButton);
            if (!keepAxes) ResetTracking();
            try { Apply(keepAxes ? _x : 0, keepAxes ? _y : 0, _firing && !_paused && (_autoFire || _engagedByButton)); }
            finally { if (disabled) keyboardControls?.Reset(); }
        }
    }

    public TurretSample Update()
    {
        lock (_sync)
        {
            try { return UpdateTurret(); }
            catch
            {
                _sight = default;
                _engagedByButton = false;
                ResetTracking();
                try { Apply(0, 0, false); }
                finally { keyboardControls?.Reset(); }
                throw;
            }
        }
    }

    private TurretSample UpdateTurret()
    {
        bool active = _track || _autoFire || _attention;
        bool wasGreen = _sight.GreenRing;
        bool hadCapture = _sight.CapturedAt.HasValue;
        bool focused = active && gameFocused();
        _sight = focused ? readSight() : default;
        // The previous poll must have supplied a fresh frame, so a second missed capture always releases.
        bool singleMiss = _sight.CapturedAt is null && _sight.Ring == AimRing.Unseen && focused && gameFocused();
        bool holdThroughMiss = _firing && wasGreen && singleMiss;
        bool holdSteeringThroughMiss = mode == TrackingMode.Production && hadCapture && singleMiss && (_x != 0 || _y != 0);
        bool predicting = _followingBrackets && _sight.Cue == TargetCue.Predicted;
        bool hasPosition = _sight.HasTarget || predicting;
        bool settlingCycle = !_sight.GreenRing && (keyboardControls?.IsSettlingAfterCycle ?? false);
        bool steer = !_paused && !settlingCycle && (_track || _engagedByButton);
        if (wasGreen && !_sight.GreenRing && _sight.CapturedAt.HasValue) _greenFadedAt = _sight.CapturedAt;

        double x = 0, y = 0;
        var state = SteeringState.Neutral;
        if (steer && hasPosition)
        {
            if (_sight.Cue == TargetCue.DirectionArrow)
            {
                _controller.Reset();
                (x, y) = (_sight.X, _sight.Y);
                _followingBrackets = false;
            }
            else
            {
                var offset = _sight.TargetOffset ?? _sight.AimOffset;
                if (offset is { } error)
                {
                    var sightOffset = _sight.SightOffset ?? (0, 0);
                    (x, y) = _controller.Update(
                        error.X,
                        error.Y,
                        _sight.SightScale,
                        _sight.CapturedAt,
                        allowIntegral: _sight.Cue != TargetCue.Predicted,
                        sightOffsetX: sightOffset.X,
                        sightOffsetY: sightOffset.Y);
                }
                else
                {
                    // Synthetic unit-test sights without pixel offsets supply stick deflections directly.
                    bool hold = _followingBrackets && (_sight.TargetCentered || (predicting && _sight.GreenRing));
                    (x, y) = hold ? (_x, _y) : (_sight.X, _sight.Y);
                }
                _followingBrackets = true;
            }
            _lostTurn = null;
            state = SteeringState.Tracking;
        }
        else if (steer && holdSteeringThroughMiss)
        {
            (x, y, state) = (_x, _y, SteeringState.HoldingTurn);
        }
        else if (steer && mode == TrackingMode.Production && _sight.CapturedAt is { } time && (_x != 0 || _y != 0))
        {
            (x, y, state) = ContinueLostTurn(time);
        }
        if (state == SteeringState.Neutral) ResetTracking();
        bool keepTrigger = _sight.GreenRing || holdThroughMiss;
        if (!hasPosition && !keepTrigger && state == SteeringState.Neutral) _engagedByButton = false;
        bool fire = keepTrigger && !_paused && (_autoFire || _engagedByButton);
        Apply(x, y, fire);
        var sample = new TurretSample(_sight, _x, _y == 0 ? 0 : -_y, _firing) { Steering = state };
        if (focused && !_paused) keyboardControls?.Update(sample);
        else keyboardControls?.Reset();
        return sample;
    }

    private (double X, double Y, SteeringState State) ContinueLostTurn(long now)
    {
        // Green confirms the applied turn is working even without a new bearing.
        if (_sight.GreenRing)
        {
            _lostTurn = (now, _x, _y);
            _greenFadedAt = null;
            return (_x, _y, SteeringState.HoldingTurn);
        }
        var loss = _lostTurn ??= (now, _x, _y);
        double decayMs = Stopwatch.GetElapsedTime(loss.At, now).TotalMilliseconds;
        if (_greenFadedAt is { } faded)
            decayMs = Math.Min(decayMs, Stopwatch.GetElapsedTime(faded, now).TotalMilliseconds - 150);
        if (decayMs < 0) return (loss.X, loss.Y, SteeringState.HoldingTurn);
        if (decayMs >= 200) return (0, 0, SteeringState.Neutral);
        double scale = 1 - decayMs / 200;
        return (loss.X * scale, loss.Y * scale, SteeringState.Decaying);
    }

    private void ResetTracking()
    {
        _followingBrackets = false;
        _lostTurn = null;
        _greenFadedAt = null;
        _controller.Reset();
    }

    public AttentionResult Attention()
    {
        lock (_sync)
        {
            if (!_attention) return AttentionResult.Inactive;
            if (_engagedByButton || _firing || (_autoFire && !_paused && (_sight.HasTarget || _sight.GreenRing || _lostTurn.HasValue)))
            {
                _engagedByButton = false;
                _paused = true;
                ResetTracking();
                Apply(0, 0, false);
                return AttentionResult.Stopped;
            }
            if (!gameFocused()) return AttentionResult.GameNotFocused;
            if (!_sight.HasTarget && !_sight.GreenRing) return AttentionResult.NoTarget;
            _paused = false;
            _engagedByButton = true;
            return AttentionResult.Engaged;
        }
    }

    private void Apply(double x, double y, bool fire)
    {
        if (_firing && !fire) SetFire(false);
        if (x != _x)
        {
            joystick.SetAxis(JoystickAxis.X, x);
            _x = x;
        }
        if (y != _y)
        {
            // Screen Y increases downward. Positive turret pitch raises the sight.
            joystick.SetAxis(JoystickAxis.Y, y == 0 ? 0 : -y);
            _y = y;
        }
        if (!_firing && fire) SetFire(true);
    }

    private void SetFire(bool fire)
    {
        joystick.SetButton(ControlMap.Fire.Button!.Value, fire);
        _firing = fire;
    }
}
