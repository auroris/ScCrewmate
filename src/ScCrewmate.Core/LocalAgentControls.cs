namespace ScCrewmate.Core;

/// <summary>Local game hotkeys and the operator console share one set of switches.</summary>
public sealed class LocalAgentControls
{
    public ManualSeatGate Seat { get; } = new();
    public Feature Fire { get; }
    public Feature Track { get; }
    public Feature CycleUnreachable { get; }
    public Feature Walk { get; }
    public Feature DumpClip { get; }
    public FeatureSet Features { get; }

    /// <summary>Raised when the operator presses the configured diagnostic clip hotkey while the game is focused.</summary>
    public event Action? ClipDumpRequested;

    private readonly ControlBindings _bindings;
    private readonly ActionOutput _actionOutput;
    private readonly HashSet<int> _walkCancelKeys;
    private readonly Func<bool> _focused;
    private readonly Func<bool> _keepRunning;
    private readonly ChatTracker? _chat;
    private readonly Func<bool> _connected;
    private readonly Action _apply;
    private readonly Lock _sync = new();
    private bool _walkKeyDown, _gunnerKeyDown, _dumpClipKeyDown, _walking, _stopped;
    private bool _suspended;
    private long _resumedAt;

    public LocalAgentControls(IJoystickOutput joystick, TurretGunner gunner, Func<bool> focused,
        TurretKeyboardControls? keyboardControls = null, Func<bool>? keepRunning = null, ChatTracker? chat = null,
        ControlBindings? bindings = null, IKeyboardOutput? keyboard = null, Func<bool>? connected = null)
    {
        _bindings = bindings ?? ControlBindings.Default;
        _actionOutput = new ActionOutput(joystick, keyboard);
        _walkCancelKeys = [.. _bindings.Inputs.WalkCancel];
        _focused = focused;
        _keepRunning = keepRunning ?? focused;
        _chat = chat;
        _connected = connected ?? (() => true);

        Fire = new("auto-fire", _bindings.Console.Fire, "Fire while the auto-aim ring is green", requiresTurret: true, implemented: true);
        Track = new("track", _bindings.Console.Track, "Follow the selected target", requiresTurret: true, implemented: true);
        CycleUnreachable = new("cycle-unreachable", _bindings.Console.Cycle,
            $"Cycle hostile ({_bindings.Outputs.TargetHostile.Describe()}) when target is out of turret traverse",
            requiresTurret: true, implemented: true);
        var walkKeyLabel = _bindings.Inputs.ToggleWalk is { } wk ? KeyCatalog.FormatVirtualKey(wk) : "unassigned";
        Walk = new("walk", null, $"Walk forward ({walkKeyLabel})", implemented: true);
        var clipKeyLabel = _bindings.Inputs.DumpClip is { } ck ? KeyCatalog.FormatVirtualKey(ck) : "disabled";
        DumpClip = new("dump-clip", null, $"Dump 10s of raw video + detailed logs ({clipKeyLabel})", implemented: true);

        List<Feature> activeFeatures = [Fire, Track, CycleUnreachable, Walk];
        if (_bindings.Inputs.DumpClip.HasValue)
            activeFeatures.Add(DumpClip);
        Features = new FeatureSet(activeFeatures, Seat);
        _apply = Apply;
        Features.ActiveChanged += (_, _) => Apply();
        Seat.Changed += Apply;

        bool WalkChannelAllowed() => _bindings.Outputs.WalkForward.IsKeyboard
            ? _focused() && _chat?.IsOpenInForeground != true
            : _keepRunning();

        void Apply()
        {
            lock (_sync)
            {
                if (Walk.Enabled && (Seat.InTurret || _stopped || !WalkChannelAllowed()))
                {
                    Features.SetEnabled(Walk, false);
                    return;
                }
                // Release walking before the gunner takes over (they may share a vJoy axis such as Y).
                if (_walking && !Walk.Enabled)
                {
                    _actionOutput.Set(_bindings.Outputs.WalkForward, false);
                    _walking = false;
                }
                if (keyboardControls is not null)
                    keyboardControls.CycleUnreachableEnabled = Features.IsActive(CycleUnreachable);
                gunner.SetModes(Features.IsActive(Track), Features.IsActive(Fire));
                if (!_walking && Walk.Enabled)
                {
                    _actionOutput.Set(_bindings.Outputs.WalkForward, true);
                    _walking = true;
                }
            }
        }
    }

    public void OnKey(KeyEvent key)
    {
        _chat?.OnKey(key);
        if (key.IsDown && _walkCancelKeys.Contains(key.VirtualKey))
        {
            lock (_sync)
                if (Walk.Enabled && _focused() && _chat?.IsOpenInForeground != true) Features.SetEnabled(Walk, false);
            return;
        }

        bool isWalk = _bindings.Inputs.ToggleWalk is { } wk && key.VirtualKey == wk;
        bool isGunner = _bindings.Inputs.ToggleGunner is { } gk && key.VirtualKey == gk;
        bool isDumpClip = _bindings.Inputs.DumpClip is { } ck && key.VirtualKey == ck;
        if (!isWalk && !isGunner && !isDumpClip) return;

        bool triggerClip = false;
        lock (_sync)
        {
            ref bool down = ref (isWalk ? ref _walkKeyDown :
                ref (isGunner ? ref _gunnerKeyDown : ref _dumpClipKeyDown));
            if (down == key.IsDown) return;
            down = key.IsDown;
            if (_stopped || _suspended || !_connected() || !down || key.CapturedAt < _resumedAt || !_focused()) return;

            if (isWalk)
            {
                if (!Seat.InTurret) Features.Toggle(Walk);
                return;
            }

            if (isDumpClip)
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
        {
            bool walkAllowed = _bindings.Outputs.WalkForward.IsKeyboard
                ? _focused() && _chat?.IsOpenInForeground != true
                : _keepRunning();
            if (Walk.Enabled && !walkAllowed) Features.SetEnabled(Walk, false);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _stopped = true;
            Features.DisableAll();
        }
    }

    public void Suspend()
    {
        lock (_sync)
        {
            _suspended = true;
            Features.DisableAll();
            Seat.Set(false);
            foreach (var feature in Features.Features) Features.SetStatus(feature, null);
            // A failed release can leave a held output cached after its feature was switched off.
            _apply();
        }
    }

    public void Resume()
    {
        lock (_sync)
        {
            _resumedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _suspended = false;
        }
    }

    public bool HandleConsoleKey(FeatureConsole console, char key, long pressedAt)
    {
        lock (_sync)
        {
            if (_suspended || _stopped || !_connected() || pressedAt < _resumedAt)
                return char.ToUpperInvariant(key) != char.ToUpperInvariant(_bindings.Console.Quit);
            return console.HandleKey(key);
        }
    }
}
