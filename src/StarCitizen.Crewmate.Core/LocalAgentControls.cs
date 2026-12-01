namespace StarCitizen.Crewmate.Core;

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
    private bool _stopped, _suspended, _choosingDevice;
    private Action? _cancelPulse;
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
                if (_walking && DirectedAtGame(key)) EndWalk();
                return;
            }
            if (key.VirtualKey != _inputs.ToggleWalk && key.VirtualKey != _inputs.ToggleGunner &&
                key.VirtualKey != _inputs.DumpClip) return;
            if (!key.IsDown) { _down.Remove(key.VirtualKey); return; }
            if (!_down.Add(key.VirtualKey) || _stopped || _suspended || _choosingDevice ||
                key.CapturedAt < _enabledAt || !_connected() || !DirectedAtGame(key)) return;

            if (key.VirtualKey == _inputs.ToggleWalk)
            {
                _cancelPulse?.Invoke();
                if (_walking) EndWalk();
                else if (!_gunnerEnabled && WalkAllowed())
                {
                    _output.Set(_walkOutput, true);
                    _walking = true;
                }
            }
            else if (key.VirtualKey == _inputs.ToggleGunner)
            {
                _cancelPulse?.Invoke();
                EndWalk();
                bool enable = !_gunnerEnabled;
                _gunner.SetModes(enable, enable);
                _gunnerEnabled = enable;
            }
            else ClipDumpRequested?.Invoke();
        }
    }

    private bool DirectedAtGame(KeyEvent key) => key.GameFocusedAtCapture ?? _focused();
    private bool WalkAllowed() => !_walkOutput.IsVJoy ? _focused() : _keepRunning();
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
            _cancelPulse?.Invoke();
            _gunnerEnabled = false;
            try { EndWalk(); }
            finally { _gunner.SetModes(false, false); }
        }
    }

    public void SetChoosingDevice(bool choosing)
    {
        lock (_sync)
        {
            if (_choosingDevice == choosing) return;
            _choosingDevice = choosing;
            Disarm();
        }
    }

    public async Task SendBindingPulseAsync(BindingHelper helper, GameControl control, CancellationTokenSource cancellation)
    {
        void CancelPulse()
        {
            cancellation.Cancel();
            helper.Release(); // Finish the neutral report before a game hotkey writes new output.
        }

        lock (_sync)
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if (_stopped || _suspended || _choosingDevice || !_connected())
            {
                cancellation.Cancel();
                return;
            }
            Disarm();
            _cancelPulse = CancelPulse;
        }
        try { await helper.PulseAsync(control, cancellation.Token).ConfigureAwait(false); }
        finally
        {
            lock (_sync) { if (_cancelPulse == CancelPulse) _cancelPulse = null; }
        }
    }

    public void ChangeOutputs(OutputBindings outputs, Action? save = null, bool mouseAim = false)
    {
        lock (_sync)
        {
            Disarm();
            save?.Invoke();
            _gunner.ChangeOutputs(outputs, mouseAim);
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
