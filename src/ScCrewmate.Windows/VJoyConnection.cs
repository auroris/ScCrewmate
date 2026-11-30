using ScCrewmate.Core;

namespace ScCrewmate.Windows;

/// <summary>Keeps the configured vJoy device available across disconnects.</summary>
public sealed class VJoyConnection : IJoystickOutput, IDisposable
{
    private readonly IVJoyInterface _api;
    private readonly uint _id;
    private IReadOnlyList<JoystickAxis> _axes;
    private int _buttons;
    private readonly Lock _sync = new();
    private volatile bool _disposed;
    private volatile VJoyDevice _device;

    public VJoyConnection(uint id, IReadOnlyList<JoystickAxis> axes, int buttons)
        : this(new VJoyInterface(), id, axes, buttons) { }

    internal VJoyConnection(IVJoyInterface api, uint id, IReadOnlyList<JoystickAxis> axes, int buttons)
    {
        (_api, _id, _axes, _buttons) = (api, id, axes, buttons);
        _device = Open();
    }

    // A binding pulse stays with the device on which its countdown started.
    public VJoyDevice Device => _device;
    public bool Connected => _device.Failure is null && !_disposed;

    public void SaveMapping(ControlBindings profile, string path, bool debug)
    {
        lock (_sync)
        {
            var axes = profile.RequiredVJoyAxes();
            int buttons = profile.RequiredVJoyButtonCount();
            if (!Connected || axes.Except(_device.Axes).Any() || buttons > _device.ButtonCount)
                throw new InvalidOperationException($"Check the axes and buttons available on vJoy device {_id}.");
            profile.SaveOutputs(path, debug);
            _axes = axes;
            _buttons = buttons;
        }
    }

    private VJoyDevice Open() => new(_api, _id, _axes, _buttons);

    // Once a session has failed, its neutral report has already been attempted.
    // Let controllers clear their held-output state without issuing another release.
    public void SetAxis(JoystickAxis axis, double value)
    {
        var device = _device;
        if (value != 0 || device.Failure is null) device.SetAxis(axis, value);
    }

    public void SetButton(int button, bool pressed)
    {
        var device = _device;
        if (pressed || device.Failure is null) device.SetButton(button, pressed);
    }

    public void Reset() => _device.Reset();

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
                await device.WaitForDisconnectAsync(ownershipInterval, stop).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                if (_disposed) return;
                suspend();
                string waiting = $"Waiting for vJoy device {_id}.";
                string? lastReason = device.Failure;
                report($"{waiting} {lastReason}");
                int seconds = 1;
                while (true)
                {
                    await delay(TimeSpan.FromSeconds(seconds), stop).ConfigureAwait(false);
                    try
                    {
                        lock (_sync)
                        {
                            if (_disposed || stop.IsCancellationRequested) return;
                            var replacement = Open();
                            if (stop.IsCancellationRequested)
                            {
                                replacement.Dispose();
                                return;
                            }
                            _device = replacement;
                        }
                    }
                    catch (Exception error) when (error is InvalidOperationException or IOException or System.Runtime.InteropServices.ExternalException)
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
            _device.Dispose();
        }
    }
}
