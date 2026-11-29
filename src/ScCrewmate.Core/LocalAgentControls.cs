namespace ScCrewmate.Core;

/// <summary>Local game hotkeys and the operator console share one set of switches.</summary>
public sealed class LocalAgentControls
{
    public ManualSeatGate Seat { get; } = new();
    public Feature Fire { get; } = new("auto-fire", '1', "Fire while the auto-aim ring is green", requiresTurret: true, implemented: true);
    public Feature Track { get; } = new("track", '2', "Follow the selected target", requiresTurret: true, implemented: true);
    public Feature CycleUnreachable { get; } = new("cycle-unreachable", '3', "Cycle hostile (5) when target is out of turret traverse", requiresTurret: true, implemented: true);
    public Feature Walk { get; } = new("walk", '↑', "Walk forward (local Up Arrow)", implemented: true);
    public Feature DumpClip { get; } = new("dump-clip", '→', "Dump 10s of raw video + detailed logs (local Right Arrow)", implemented: true);
    public FeatureSet Features { get; }

    /// <summary>Raised when the operator presses Right Arrow while the game is focused.</summary>
    public event Action? ClipDumpRequested;

    private readonly Func<bool> _focused;
    private readonly Func<bool> _keepRunning;
    private readonly ChatTracker? _chat;
    private readonly Lock _sync = new();
    private bool _upDown, _leftDown, _rightDown, _walking, _stopped;

    public LocalAgentControls(IJoystickOutput joystick, TurretGunner gunner, Func<bool> focused,
        TurretKeyboardControls? keyboardControls = null, Func<bool>? keepRunning = null, ChatTracker? chat = null)
    {
        _focused = focused;
        _keepRunning = keepRunning ?? focused;
        _chat = chat;
        Features = new FeatureSet([Fire, Track, CycleUnreachable, Walk, DumpClip], Seat);
        Features.ActiveChanged += (_, _) => Apply();
        Seat.Changed += Apply;

        void Apply()
        {
            lock (_sync)
            {
                if (Walk.Enabled && (Seat.InTurret || _stopped || !_keepRunning()))
                {
                    Features.SetEnabled(Walk, false);
                    return;
                }
                // Walking and turret pitch share Y. Release it before the gunner takes over.
                if (_walking && !Walk.Enabled)
                {
                    joystick.SetAxis(JoystickAxis.Y, 0);
                    _walking = false;
                }
                if (keyboardControls is not null)
                    keyboardControls.CycleUnreachableEnabled = Features.IsActive(CycleUnreachable);
                gunner.SetModes(Features.IsActive(Track), Features.IsActive(Fire), attention: false);
                if (!_walking && Walk.Enabled)
                {
                    joystick.SetAxis(JoystickAxis.Y, 1);
                    _walking = true;
                }
            }
        }
    }

    public void OnKey(KeyEvent key)
    {
        _chat?.OnKey(key);
        if (key.IsDown && key.VirtualKey is (VirtualKeys.W or VirtualKeys.A or VirtualKeys.S or VirtualKeys.D))
        {
            lock (_sync)
                if (Walk.Enabled && _focused() && _chat?.IsOpenInForeground != true) Features.SetEnabled(Walk, false);
            return;
        }
        if (key.VirtualKey is not (VirtualKeys.Up or VirtualKeys.Left or VirtualKeys.Right)) return;
        bool triggerClip = false;
        lock (_sync)
        {
            ref bool down = ref (key.VirtualKey == VirtualKeys.Up ? ref _upDown :
                ref (key.VirtualKey == VirtualKeys.Left ? ref _leftDown : ref _rightDown));
            if (down == key.IsDown) return;
            down = key.IsDown;
            if (_stopped || !down || !_focused()) return;

            if (key.VirtualKey == VirtualKeys.Up)
            {
                if (!Seat.InTurret) Features.Toggle(Walk);
                return;
            }

            if (key.VirtualKey == VirtualKeys.Right)
            {
                Features.SetEnabled(DumpClip, true);
                triggerClip = true;
            }
            else
            {
                bool enableGunner = !(Features.IsActive(Track) || Features.IsActive(Fire));
                if (!enableGunner) Seat.Set(false);
                Features.SetEnabled(Track, enableGunner);
                Features.SetEnabled(Fire, enableGunner);
                Features.SetEnabled(CycleUnreachable, enableGunner);
                if (enableGunner) Seat.Set(true);
            }
        }
        if (triggerClip) ClipDumpRequested?.Invoke();
    }

    public void Tick()
    {
        lock (_sync)
            if (Walk.Enabled && !_keepRunning()) Features.SetEnabled(Walk, false);
    }

    public void Stop()
    {
        lock (_sync)
        {
            _stopped = true;
            Features.DisableAll();
        }
    }
}
