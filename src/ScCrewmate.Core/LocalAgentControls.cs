namespace ScCrewmate.Core;

/// <summary>Operates walking and the turret from the configured game hotkeys.</summary>
public sealed class LocalAgentControls
{
    private readonly Lock _sync = new();
    private readonly InputBindings _inputs;
    private readonly HashSet<int> _cancelKeys;
    private readonly HashSet<int> _down = [];
    private readonly TurretGunner _gunner;
    private readonly ActionOutput _output;
    private readonly Func<bool> _focused, _keepRunning, _connected;
    private ActionBinding _walkOutput;
    private volatile bool _walking, _gunnerEnabled;
    private bool _stopped, _suspended, _binding;
    private long _enabledAt;

    public bool Walking => _walking;
    public bool GunnerEnabled => _gunnerEnabled;
    public event Action? ClipDumpRequested;

    public LocalAgentControls(IJoystickOutput joystick, TurretGunner gunner, Func<bool> focused,
        Func<bool>? keepRunning = null, ControlBindings? bindings = null, IKeyboardOutput? keyboard = null,
        Func<bool>? connected = null)
    {
        bindings ??= ControlBindings.Default;
        _inputs = bindings.Inputs;
        _cancelKeys = [.. _inputs.MovementKeys];
        _walkOutput = bindings.Outputs.WalkForward;
        _output = new ActionOutput(joystick, keyboard);
        _gunner = gunner;
        _focused = focused;
        _keepRunning = keepRunning ?? focused;
        _connected = connected ?? (() => true);
    }

    public void OnKey(KeyEvent key)
    {
        lock (_sync)
        {
            if (key.IsDown && _cancelKeys.Contains(key.VirtualKey))
            {
                EndWalk();
                return;
            }
            if (key.VirtualKey != _inputs.ToggleWalk && key.VirtualKey != _inputs.ToggleGunner &&
                key.VirtualKey != _inputs.DumpClip) return;
            if (!key.IsDown) { _down.Remove(key.VirtualKey); return; }
            if (!_down.Add(key.VirtualKey) || _stopped || _suspended || _binding ||
                key.CapturedAt < _enabledAt || !_connected() || !_focused()) return;

            if (key.VirtualKey == _inputs.ToggleWalk)
            {
                if (_walking) EndWalk();
                else if (!_gunnerEnabled && WalkAllowed())
                {
                    _output.Set(_walkOutput, true);
                    _walking = true;
                }
            }
            else if (key.VirtualKey == _inputs.ToggleGunner)
            {
                EndWalk();
                bool enable = !_gunnerEnabled;
                _gunner.SetModes(enable, enable);
                _gunnerEnabled = enable;
            }
            else ClipDumpRequested?.Invoke();
        }
    }

    private bool WalkAllowed() => _walkOutput.IsKeyboard ? _focused() : _keepRunning();
    private void EndWalk()
    {
        if (!_walking) return;
        try { _output.Set(_walkOutput, false); }
        finally { _walking = false; }
    }

    public void Tick()
    {
        lock (_sync) { if (_walking && !WalkAllowed()) EndWalk(); }
    }

    public void Disarm()
    {
        lock (_sync)
        {
            _enabledAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _gunnerEnabled = false;
            try { EndWalk(); }
            finally { _gunner.SetModes(false, false); }
        }
    }

    public void SetBindingMode(bool binding)
    {
        lock (_sync)
        {
            if (_binding == binding) return;
            _binding = binding;
            Disarm();
        }
    }

    public void ChangeOutputs(OutputBindings outputs, Action? save = null)
    {
        lock (_sync)
        {
            Disarm();
            save?.Invoke();
            _gunner.ChangeOutputs(outputs);
            _walkOutput = outputs.WalkForward;
        }
    }

    public void Stop() { lock (_sync) { _stopped = true; Disarm(); } }
    public void Suspend() { lock (_sync) { _suspended = true; Disarm(); } }
    public void Resume()
    {
        lock (_sync)
        {
            _enabledAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _suspended = false;
        }
    }
}
