using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Windows;

/// <summary>A failed vJoy output ended ownership of the device.</summary>
public sealed class VJoyOutputException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

/// <summary>
/// Feeds one vJoy virtual joystick. The vJoy driver must be installed, and the device must
/// provide the axes and buttons assigned in the control profile. Set
/// those with the "Configure vJoy" program that the driver installs.
/// </summary>
public sealed class VJoyDevice : IJoystickOutput, IDisposable
{
    private const int StatusOwned = 0;
    private const int StatusFree = 1;
    private const int StatusBusy = 2;
    private const int StatusMissing = 3;

    private readonly IVJoyInterface _api;
    private readonly uint _id;
    private readonly Dictionary<JoystickAxis, (int Min, int Max)> _axes = [];
    private readonly int _buttonCount;
    private VJoyPosition _neutral;
    private readonly Lock _sync = new();
    private bool _released;
    private volatile string? _failure;
    private readonly TaskCompletionSource _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyCollection<JoystickAxis> Axes => _axes.Keys;
    public int ButtonCount => _buttonCount;
    public uint Id => _id;

    public string? Failure => _failure;
    /// <summary>Completes when this particular acquisition ends, including disposal.</summary>
    public Task Disconnected => _disconnected.Task;

    /// <param name="deviceId">The vJoy device number, from 1 to 16.</param>
    /// <param name="requiredAxes">Axes that must exist on the device (defaults to <see cref="ControlMap"/> axes).</param>
    /// <param name="requiredButtonCount">Minimum buttons that must exist on the device (defaults to <see cref="ControlMap.ButtonCount"/>).</param>
    public VJoyDevice(uint deviceId, IReadOnlyList<JoystickAxis>? requiredAxes = null, int? requiredButtonCount = null)
        : this(new VJoyInterface(), deviceId, requiredAxes, requiredButtonCount) { }

    internal VJoyDevice(IVJoyInterface api, uint deviceId = 1, IReadOnlyList<JoystickAxis>? requiredAxes = null,
        int? requiredButtonCount = null)
    {
        _api = api;
        if (deviceId is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(deviceId), "Choose a vJoy device number from 1 to 16.");
        _id = deviceId;

        try
        {
            if (!_api.Enabled())
            {
                throw new InvalidOperationException("The vJoy driver is installed but disabled. Enable it in \"Configure vJoy\".");
            }
        }
        catch (DllNotFoundException)
        {
            throw new InvalidOperationException(
                "vJoy is not installed on this PC. Install the vJoy driver, then run this again.");
        }

        var status = _api.Status(_id);
        switch (status)
        {
            case StatusOwned:
                throw new InvalidOperationException($"vJoy device {_id} is already owned by this process.");
            case StatusFree:
                if (!_api.Acquire(_id))
                {
                    throw new InvalidOperationException($"vJoy device {_id} could not be acquired.");
                }

                break;
            case StatusBusy:
                throw new InvalidOperationException($"vJoy device {_id} is in use by another program.");
            case StatusMissing:
                throw new InvalidOperationException($"vJoy device {_id} is not set up. Add it in \"Configure vJoy\".");
            default:
                throw new InvalidOperationException($"vJoy device {_id} reported status {status}.");
        }

        try
        {
            _neutral = new VJoyPosition
            {
                Device = (byte)_id,
                Hats = uint.MaxValue, HatsEx1 = uint.MaxValue, HatsEx2 = uint.MaxValue, HatsEx3 = uint.MaxValue,
            };
            for (int slot = 0; slot < VJoyPosition.AxisUsages.Length; slot++)
            {
                uint usage = VJoyPosition.AxisUsages[slot];
                // vJoy 2.2.2 returns a negative capability error for an absent axis.
                if (_api.AxisExists(_id, usage) != 1) continue;
                if (!_api.TryGetRange(_id, usage, out var min, out var max) || min > max)
                    throw new InvalidOperationException($"Cannot read the range of vJoy device {_id} axis 0x{usage:X}.");

                _neutral.Axes[slot] = JoystickMath.ToRaw(0, min, max);
                if (usage is >= 0x30 and <= 0x37)
                    _axes[(JoystickAxis)(usage - 0x30)] = (min, max);
            }
            _buttonCount = _api.ButtonCount(_id);
            var expectedAxes = requiredAxes
                ?? [.. ControlMap.All.Where(c => c.Axis is not null).Select(c => c.Axis!.Value).Distinct()];
            var expectedButtons = requiredButtonCount ?? ControlMap.ButtonCount;

            var missingAxes = expectedAxes
                .Where(axis => !_axes.ContainsKey(axis))
                .Select(axis => axis.ToString())
                .ToList();
            if (missingAxes.Count > 0 || _buttonCount < expectedButtons)
            {
                throw new InvalidOperationException(
                    $"vJoy device {_id} needs the {string.Join(", ", expectedAxes)} axes " +
                    $"and at least {expectedButtons} button(s). It has {_buttonCount} button(s)" +
                    (missingAxes.Count > 0 ? $" and lacks the {string.Join(", ", missingAxes)} axis." : ".") +
                    " Change it in \"Configure vJoy\".");
            }

            Reset();
        }
        catch
        {
            Relinquish();
            throw;
        }
    }

    public void SetAxis(JoystickAxis axis, double value)
    {
        lock (_sync)
        {
            CheckWritable();
            if (!_axes.TryGetValue(axis, out var range))
                throw new InvalidOperationException($"vJoy device {_id} has no {axis} axis.");

            Exception? cause = null;
            try
            {
                if (_api.WriteAxis(_id, 0x30 + (uint)axis, JoystickMath.ToRaw(value, range.Min, range.Max))) return;
            }
            catch (Exception error) { cause = error; }
            throw StopAfterWriteFailure($"the {axis} axis update", cause);
        }
    }

    public void SetButton(int button, bool pressed)
    {
        lock (_sync)
        {
            CheckWritable();
            if (button < 1 || button > _buttonCount)
                throw new ArgumentOutOfRangeException(nameof(button), $"vJoy device {_id} has buttons 1 to {_buttonCount}.");

            Exception? cause = null;
            try
            {
                if (_api.WriteButton(_id, (byte)button, pressed)) return;
            }
            catch (Exception error) { cause = error; }
            throw StopAfterWriteFailure($"the button {button} update", cause);
        }
    }

    private void CheckWritable()
    {
        if (_failure is { } message) throw new VJoyOutputException(message);
        ObjectDisposedException.ThrowIf(_released, this);
    }

    // SetBtn and SetAxis modify the DLL's cached position even when delivery fails.
    // Only an explicit neutral report may follow that rejection.
    private VJoyOutputException StopAfterWriteFailure(string update, Exception? cause)
    {
        string reason = cause is null ? $"rejected {update}." : $"failed during {update} ({cause.Message}).";
        string neutralResult = TrySendNeutral() ?? "The neutral report was accepted.";
        return CloseWithFailure($"{reason} {neutralResult}", cause);
    }

    private VJoyOutputException CloseWithFailure(string details, Exception? cause = null)
    {
        _failure = $"vJoy device {_id} {details}";
        try { Relinquish(); }
        finally { _disconnected.TrySetResult(); }
        return new VJoyOutputException(_failure, cause);
    }

    internal async Task WaitForDisconnectAsync(TimeSpan ownershipInterval, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(ownershipInterval);
        // The signal fires after relinquish finishes. The native interface then belongs
        // exclusively to the next acquisition, even if cleanup took longer than a poll.
        while (!Disconnected.IsCompleted)
        {
            var tick = timer.WaitForNextTickAsync(stop).AsTask();
            if (await Task.WhenAny(Disconnected, tick).ConfigureAwait(false) == Disconnected) return;
            if (await tick.ConfigureAwait(false)) CheckOwnership();
        }
    }

    // A held axis or trigger may go several seconds without another write.
    private void CheckOwnership()
    {
        lock (_sync)
        {
            if (_released) return;
            try { if (_api.Status(_id) == StatusOwned) return; }
            catch (Exception error)
            {
                CloseWithFailure($"could not confirm device ownership ({error.Message}).", error);
                return;
            }
            CloseWithFailure("is no longer available to Star Citizen Crewmate.");
        }
    }

    private string? TrySendNeutral()
    {
        try
        {
            // Ownership may change between monitor ticks, including just before shutdown.
            if (_api.Status(_id) != StatusOwned) return "Skipped the neutral report because ownership was lost.";
            return _api.WritePosition(_id, _neutral) ? null : "The neutral report was rejected.";
        }
        catch (Exception error) { return $"Sending the neutral report failed ({error.Message})."; }
    }

    private void SendNeutral()
    {
        if (TrySendNeutral() is { } error) throw CloseWithFailure($"could not reset. {error}");
    }

    public void Reset()
    {
        lock (_sync)
        {
            if (!_released) SendNeutral();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_released) return;
            try { SendNeutral(); }
            finally
            {
                Relinquish();
                _disconnected.TrySetResult();
            }
        }
    }

    private void Relinquish()
    {
        if (_released) return;
        _released = true;
        _api.Relinquish(_id);
    }
}
