using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Windows;

/// <summary>Keeps the configured vJoy device available across disconnects.</summary>
public sealed class VJoyConnection : IJoystickOutput, IDisposable
{
    private readonly IVJoyInterface _api;
    private readonly uint _id;
    private IReadOnlyList<JoystickAxis> _axes;
    private int _buttons;
    private readonly Lock _sync = new();
    private volatile bool _disposed;
    private volatile VJoyDevice? _device;
    private readonly Func<bool>? _driverEnabled;
    private bool _paused;
    public uint Id => _id;
    public VJoyDevice? Current => _device is { Failure: null, Disconnected.IsCompleted: false } device ? device : null;

    // In automatic mode the controls use whichever capabilities the selected device provides.
    public VJoyConnection(uint id) : this(new VJoyInterface(), id, [], 0,
        () => VJoyDriver.Inspect().Any(node => !node.Disabled)) { }

    public VJoyConnection(uint id, IReadOnlyList<JoystickAxis> axes, int buttons)
        : this(new VJoyInterface(), id, axes, buttons) { }

    internal VJoyConnection(IVJoyInterface api, uint id, IReadOnlyList<JoystickAxis> axes, int buttons, Func<bool>? driverEnabled = null)
    {
        (_api, _id, _axes, _buttons) = (api, id, axes, buttons);
        _driverEnabled = driverEnabled;
        if (driverEnabled is not null) TryOpen();
        else _device = Open();
    }

    // A binding pulse stays with the device on which its countdown started.
    public VJoyDevice Device => _device ?? throw new InvalidOperationException("No vJoy device is connected.");
    public bool Connected => Current is not null && !_disposed;

    public void PauseAcquisition()
    {
        lock (_sync)
        {
            _paused = true;
            var device = _device;
            _device = null;
            device?.Dispose();
        }
    }

    public void ResumeAcquisition()
    {
        lock (_sync)
        {
            _paused = false;
            if (!_disposed && Current is null) TryOpen();
        }
    }

    private void TryOpen()
    {
        try { _device = Open(); }
        catch (Exception error) when (Unavailable(error)) { _device = null; }
    }

    private static bool Unavailable(Exception error) =>
        error is InvalidOperationException or IOException or System.Runtime.InteropServices.ExternalException
            or BadImageFormatException or EntryPointNotFoundException;

    public void SaveMapping(ControlBindings profile, string path, bool debug)
    {
        lock (_sync)
        {
            var axes = profile.RequiredVJoyAxes();
            int buttons = profile.RequiredVJoyButtonCount();
            if (_driverEnabled is null && (Current is not { } device || axes.Except(device.Axes).Any() || buttons > device.ButtonCount))
                throw new InvalidOperationException($"Check the axes and buttons available on vJoy device {_id}.");
            profile.SaveOutputs(path, debug);
            if (_driverEnabled is null) (_axes, _buttons) = (axes, buttons);
        }
    }

    private VJoyDevice Open()
    {
        if (_driverEnabled?.Invoke() == false)
            throw new InvalidOperationException("vJoy is disabled or not installed.");
        return new(_api, _id, _axes, _buttons);
    }

    // Once a session has failed, its neutral report has already been attempted.
    // Let controllers clear their held-output state without issuing another release.
    public void SetAxis(JoystickAxis axis, double value)
    {
        if (Current is { } device) device.SetAxis(axis, value);
        else if (value != 0) throw new VJoyOutputException("vJoy disconnected.");
    }

    public void SetButton(int button, bool pressed)
    {
        if (Current is { } device) device.SetButton(button, pressed);
        else if (pressed) throw new VJoyOutputException("vJoy disconnected.");
    }

    public void Reset() => Current?.Reset();

    public Task MonitorAsync(Action suspend, Action resume, Action<string> report, CancellationToken stop) =>
        MonitorAsync(suspend, resume, report, stop, Task.Delay, TimeSpan.FromSeconds(2));

    internal async Task MonitorAsync(Action suspend, Action resume, Action<string> report,
        CancellationToken stop, Func<TimeSpan, CancellationToken, Task> delay, TimeSpan ownershipInterval)
    {
        try
        {
            while (!_disposed && !stop.IsCancellationRequested)
            {
                var device = _device;
                if (device is not null) await device.WaitForDisconnectAsync(ownershipInterval, stop).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                if (_disposed) return;
                if (device is not null) suspend();
                string waiting = $"Waiting for vJoy device {_id}.";
                string? lastReason = device?.Failure;
                if (lastReason is not null) report($"{waiting} {lastReason}");
                int seconds = 1;
                while (true)
                {
                    await delay(TimeSpan.FromSeconds(seconds), stop).ConfigureAwait(false);
                    try
                    {
                        lock (_sync)
                        {
                            if (_disposed || stop.IsCancellationRequested) return;
                            if (_paused) continue;
                            var replacement = Current ?? Open();
                            if (stop.IsCancellationRequested)
                            {
                                replacement.Dispose();
                                return;
                            }
                            _device = replacement;
                        }
                    }
                    catch (Exception error) when (Unavailable(error))
                    {
                        if (error.Message != lastReason) report($"{waiting} {error.Message}");
                        lastReason = error.Message;
                        seconds = Math.Min(seconds * 2, 5);
                        continue;
                    }
                    stop.ThrowIfCancellationRequested();
                    resume();
                    report($"Connected to vJoy device {_id}.");
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _device?.Dispose();
        }
    }
}
