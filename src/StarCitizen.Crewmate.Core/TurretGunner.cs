using System.Diagnostics;

namespace StarCitizen.Crewmate.Core;

public enum TrackingMode { Production, Debug }
public enum SteeringState { Neutral, Tracking, HoldingTurn, Decaying }

public readonly record struct TurretSample(TurretSight Sight, double StickX, double StickY, bool Firing)
{
    public SteeringState Steering { get; init; }
}

/// <summary>The sole owner of the turret axes and fire button. Every press requires a fresh HUD reading.</summary>
public sealed class TurretGunner(IJoystickOutput joystick, Func<TurretSight> readSight, Func<bool> gameFocused,
    TrackingMode mode = TrackingMode.Production, TurretKeyboardControls? keyboardControls = null,
    OutputBindings? outputs = null, IKeyboardOutput? keyboard = null, Func<bool>? keyboardFireAllowed = null, bool mouseAim = false)
{
    private readonly Lock _sync = new();
    private readonly TurretController _controller = new();
    private OutputBindings _outputs = outputs ?? ControlBindings.Default.Outputs;
    private readonly ActionOutput _actionOutput = new(joystick, keyboard);
    private bool _mouseAim = mouseAim;
    private readonly IMouseOutput? _mouse = keyboard as IMouseOutput;
    private long? _lastMouseFrame;
    private double _mouseRemainderX, _mouseRemainderY;
    private bool _track, _autoFire;
    private bool _firing, _followingBrackets;
    private double _x, _y;
    private TurretSight _sight;
    private (long At, double X, double Y)? _lostTurn;
    private long? _greenFadedAt;

    public (TargetCue Cue, bool Firing) Status
    {
        get { lock (_sync) return (_sight.Cue, _firing); }
    }

    public void SetModes(bool track, bool autoFire)
    {
        lock (_sync)
        {
            (_track, _autoFire) = (track, autoFire);
            bool disabled = !track && !autoFire;
            if (disabled) _sight = default;
            // Turning a mode off releases its output immediately. Enabling one waits for the next frame.
            bool keepAxes = _track;
            if (!keepAxes) ResetTracking();
            try { Apply(keepAxes ? _x : 0, keepAxes ? _y : 0, _firing && _autoFire); }
            finally { if (disabled) keyboardControls?.Reset(); }
        }
    }

    internal void ChangeOutputs(OutputBindings outputs, bool useMouse = false)
    {
        lock (_sync)
        {
            _outputs = outputs;
            _mouseAim = useMouse;
            keyboardControls?.ChangeOutputs(outputs);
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
                ResetTracking();
                try { Apply(0, 0, false); }
                finally { keyboardControls?.Reset(); }
                throw;
            }
        }
    }

    private TurretSample UpdateTurret()
    {
        bool active = _track || _autoFire;
        bool wasGreen = _sight.GreenRing;
        bool hadCapture = _sight.CapturedAt.HasValue;
        bool focused = active && gameFocused() && (!_mouseAim || (keyboardFireAllowed?.Invoke() ?? true));
        _sight = focused ? readSight() : default;
        // The previous poll must have supplied a fresh frame, so a second missed capture always releases.
        bool singleMiss = _sight.CapturedAt is null && _sight.Ring == AimRing.Unseen && focused && gameFocused();
        bool holdThroughMiss = _firing && wasGreen && singleMiss;
        bool holdSteeringThroughMiss = mode == TrackingMode.Production && hadCapture && singleMiss && (_x != 0 || _y != 0);
        bool predicting = _followingBrackets && _sight.Cue == TargetCue.Predicted;
        bool hasPosition = _sight.HasTarget || predicting;
        bool settlingCycle = !_sight.GreenRing && (keyboardControls?.IsSettlingAfterCycle ?? false);
        bool steer = !settlingCycle && _track;
        if (wasGreen && !_sight.GreenRing && _sight.CapturedAt.HasValue) _greenFadedAt = _sight.CapturedAt;

        double x = 0, y = 0;
        var state = SteeringState.Neutral;
        if (steer && hasPosition)
        {
            if (_mouseAim)
            {
                (x, y) = MoveMouse();
                _followingBrackets = _sight.Cue != TargetCue.DirectionArrow;
            }
            else if (_sight.Cue == TargetCue.DirectionArrow)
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
        else if (!_mouseAim && steer && holdSteeringThroughMiss)
        {
            (x, y, state) = (_x, _y, SteeringState.HoldingTurn);
        }
        else if (!_mouseAim && steer && mode == TrackingMode.Production && _sight.CapturedAt is { } time && (_x != 0 || _y != 0))
        {
            (x, y, state) = ContinueLostTurn(time);
        }
        if (state == SteeringState.Neutral) ResetTracking();
        bool keepTrigger = _sight.GreenRing || holdThroughMiss;
        bool fireChannelAllowed = _outputs.Fire.Kind != ActionOutputKind.Unavailable &&
            (_outputs.Fire.IsVJoy || (keyboardFireAllowed?.Invoke() ?? true));
        bool fire = keepTrigger && _autoFire && fireChannelAllowed;
        Apply(x, y, fire);
        var sample = new TurretSample(_sight, _x, _y == 0 ? 0 : -_y, _firing) { Steering = state };
        if (focused) keyboardControls?.Update(sample);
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

    // Mouse motion is consumed once per game frame. A held joystick deflection is not.
    private (double X, double Y) MoveMouse()
    {
        if (_sight.CapturedAt is not { } now || _lastMouseFrame == now) return (0, 0);
        double dt = _lastMouseFrame is { } previous
            ? Math.Clamp(Stopwatch.GetElapsedTime(previous, now).TotalSeconds, 0, 0.05)
            : 1.0 / 60;
        _lastMouseFrame = now;
        var error = _sight.TargetOffset ?? _sight.AimOffset;
        double x = error?.X ?? _sight.X * 120;
        double y = error?.Y ?? _sight.Y * 120;
        // Use the HUD error directly, with bounded travel and a small dead zone for jitter.
        int Step(double pixels, ref double remainder)
        {
            double travel = Math.Abs(pixels) <= 2 ? 0 : Math.Clamp(pixels * 12, -900, 900) * dt + remainder;
            int step = (int)Math.Round(travel);
            remainder = travel - step;
            return step;
        }
        int dx = Step(x, ref _mouseRemainderX), dy = Step(y, ref _mouseRemainderY);
        if ((dx != 0 || dy != 0) && (keyboardFireAllowed?.Invoke() ?? true))
            (_mouse ?? throw new InvalidOperationException("Mouse input is unavailable.")).MoveRelative(dx, dy);
        return (Math.Clamp(x / 120, -1, 1), Math.Clamp(y / 120, -1, 1));
    }

    private void ResetTracking()
    {
        _lastMouseFrame = null;
        _mouseRemainderX = _mouseRemainderY = 0;
        _followingBrackets = false;
        _lostTurn = null;
        _greenFadedAt = null;
        _controller.Reset();
    }

    private void Apply(double x, double y, bool fire)
    {
        if (_firing && !fire) SetFire(false);
        if (x != _x)
        {
            if (!_mouseAim) joystick.SetAxis(_outputs.TurretYaw.Axis, _outputs.TurretYaw.Apply(x));
            _x = x;
        }
        if (y != _y)
        {
            // Screen Y increases downward. Positive turret pitch raises the sight.
            double pitch = y == 0 ? 0 : -y;
            if (!_mouseAim) joystick.SetAxis(_outputs.TurretPitch.Axis, _outputs.TurretPitch.Apply(pitch));
            _y = y;
        }
        if (!_firing && fire) SetFire(true);
    }

    private void SetFire(bool fire)
    {
        _actionOutput.Set(_outputs.Fire, fire);
        _firing = fire;
    }
}
