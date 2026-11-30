using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using ScCrewmate.Core;

namespace ScCrewmate.Windows;

/// <summary>
/// Feeds one vJoy virtual joystick. The vJoy driver must be installed, and the device must
/// provide the axes and buttons assigned in the control profile. Set
/// those with the "Configure vJoy" program that the driver installs.
/// </summary>
public sealed class VJoyDevice : IJoystickOutput, IDisposable
{
    private const string Library = "vJoyInterface.dll";

    // Uninstall registry key the vJoy installer writes, which records where the DLL is.
    private const string UninstallKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{8E31F76F-74C3-47F1-9550-E041EEDC5FBB}_is1";

    private const int StatusOwned = 0;
    private const int StatusFree = 1;
    private const int StatusBusy = 2;
    private const int StatusMissing = 3;

    private readonly uint _id;
    private readonly Dictionary<JoystickAxis, (int Min, int Max)> _axes = [];
    private readonly int _buttonCount;
    private readonly Lock _sync = new();
    private bool _disposed;

    static VJoyDevice()
    {
        NativeLibrary.SetDllImportResolver(typeof(VJoyDevice).Assembly, Resolve);
    }

    /// <param name="deviceId">The vJoy device number, from 1 to 16.</param>
    /// <param name="requiredAxes">Axes that must exist on the device (defaults to <see cref="ControlMap"/> axes).</param>
    /// <param name="requiredButtonCount">Minimum buttons that must exist on the device (defaults to <see cref="ControlMap.ButtonCount"/>).</param>
    public VJoyDevice(uint deviceId = 1, IReadOnlyList<JoystickAxis>? requiredAxes = null, int? requiredButtonCount = null)
    {
        if (deviceId is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(deviceId), "Choose a vJoy device number from 1 to 16.");
        _id = deviceId;

        try
        {
            if (!vJoyEnabled())
            {
                throw new InvalidOperationException("The vJoy driver is installed but disabled. Enable it in \"Configure vJoy\".");
            }
        }
        catch (DllNotFoundException)
        {
            throw new InvalidOperationException(
                "vJoy is not installed on this PC. Install the vJoy driver, then run this again.");
        }

        var status = GetVJDStatus(_id);
        switch (status)
        {
            case StatusOwned:
                break;
            case StatusFree:
                if (!AcquireVJD(_id))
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

        foreach (var axis in Enum.GetValues<JoystickAxis>())
        {
            var usage = Usage(axis);
            if (GetVJDAxisExist(_id, usage) && GetVJDAxisMin(_id, usage, out var min) && GetVJDAxisMax(_id, usage, out var max))
            {
                _axes[axis] = (min, max);
            }
        }

        _buttonCount = GetVJDButtonNumber(_id);

        var expectedAxes = requiredAxes
            ?? [.. ControlMap.All.Where(c => c.Axis is not null).Select(c => c.Axis!.Value).Distinct()];
        var expectedButtons = requiredButtonCount ?? ControlMap.ButtonCount;

        var missingAxes = expectedAxes
            .Where(axis => !_axes.ContainsKey(axis))
            .Select(axis => axis.ToString())
            .ToList();
        if (missingAxes.Count > 0 || _buttonCount < expectedButtons)
        {
            RelinquishVJD(_id);
            throw new InvalidOperationException(
                $"vJoy device {_id} needs the {string.Join(", ", expectedAxes)} axes " +
                $"and at least {expectedButtons} button(s). It has {_buttonCount} button(s)" +
                (missingAxes.Count > 0 ? $" and lacks the {string.Join(", ", missingAxes)} axis." : ".") +
                " Change it in \"Configure vJoy\".");
        }

        Reset();
    }

    public void SetAxis(JoystickAxis axis, double value)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_axes.TryGetValue(axis, out var range))
            {
                throw new InvalidOperationException($"vJoy device {_id} has no {axis} axis.");
            }

            if (!SetAxis(JoystickMath.ToRaw(value, range.Min, range.Max), _id, Usage(axis)))
                throw new InvalidOperationException($"vJoy device {_id} did not accept the {axis} axis update.");
        }
    }

    public void SetButton(int button, bool pressed)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (button < 1 || button > _buttonCount)
            {
                throw new ArgumentOutOfRangeException(nameof(button), $"vJoy device {_id} has buttons 1 to {_buttonCount}.");
            }

            if (!SetBtn(pressed, _id, (byte)button))
                throw new InvalidOperationException($"vJoy device {_id} did not accept the button {button} update.");
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var (axis, range) in _axes)
            {
                SetAxis(JoystickMath.ToRaw(0, range.Min, range.Max), _id, Usage(axis));
            }

            for (var button = 1; button <= _buttonCount; button++)
            {
                SetBtn(false, _id, (byte)button);
            }
        }
    }

    public void Dispose()
    {
        Reset();
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            RelinquishVJD(_id);
        }
    }

    // HID usage numbers for the generic desktop axes, which is how vJoy names them.
    private static uint Usage(JoystickAxis axis) => axis switch
    {
        JoystickAxis.X => 0x30,
        JoystickAxis.Y => 0x31,
        JoystickAxis.Z => 0x32,
        JoystickAxis.RotationX => 0x33,
        JoystickAxis.RotationY => 0x34,
        JoystickAxis.RotationZ => 0x35,
        JoystickAxis.Slider => 0x36,
        JoystickAxis.Dial => 0x37,
        _ => throw new ArgumentOutOfRangeException(nameof(axis)),
    };

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library)
        {
            return 0;
        }

        foreach (var folder in CandidateFolders())
        {
            var path = Path.Combine(folder, Library);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
            {
                return handle;
            }
        }

        return 0;
    }

    private static IEnumerable<string> CandidateFolders()
    {
        using (var key = Registry.LocalMachine.OpenSubKey(UninstallKey))
        {
            if (key?.GetValue("DllX64Location") is string registered)
            {
                yield return registered;
            }

            if (key?.GetValue("InstallLocation") is string installed)
            {
                yield return Path.Combine(installed, "x64");
            }
        }

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "vJoy", "x64");
    }

    [DllImport(Library)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool vJoyEnabled();

    [DllImport(Library)]
    private static extern int GetVJDStatus(uint id);

    [DllImport(Library)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AcquireVJD(uint id);

    [DllImport(Library)]
    private static extern void RelinquishVJD(uint id);

    [DllImport(Library)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetAxis(int value, uint id, uint axis);

    [DllImport(Library)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetBtn([MarshalAs(UnmanagedType.Bool)] bool value, uint id, byte button);

    [DllImport(Library)]
    private static extern int GetVJDButtonNumber(uint id);

    [DllImport(Library)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVJDAxisExist(uint id, uint axis);

    [DllImport(Library)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVJDAxisMin(uint id, uint axis, out int min);

    [DllImport(Library)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVJDAxisMax(uint id, uint axis, out int max);
}
