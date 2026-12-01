using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace StarCitizen.Crewmate.Windows;

internal interface IVJoyInterface
{
    bool Enabled();
    int Status(uint id);
    bool Acquire(uint id);
    void Relinquish(uint id);
    int AxisExists(uint id, uint usage);
    bool TryGetRange(uint id, uint usage, out int min, out int max);
    int ButtonCount(uint id);
    bool WriteAxis(uint id, uint usage, int value);
    bool WriteButton(uint id, byte button, bool pressed);
    bool WritePosition(uint id, VJoyPosition position);
}

// JOYSTICK_POSITION_V3 in the vJoy 2.2.2 SDK (inc/public.h). A new report has
// all 128 buttons released and zeroed reserved fields.
[StructLayout(LayoutKind.Sequential)]
internal struct VJoyPosition
{
    public byte Device;
    public AxisValues Axes;
    public int VelocityX, VelocityY;
    public uint Buttons;
    public uint Hats, HatsEx1, HatsEx2, HatsEx3;
    public uint ButtonsEx1, ButtonsEx2, ButtonsEx3;
    public int VelocityZ, VelocityBRX, VelocityBRY, VelocityBRZ;

    [InlineArray(16)]
    internal struct AxisValues
    {
        private int _first;
    }

    // In native field order: throttle, rudder, aileron, X/Y/Z, Rx/Ry/Rz, slider, dial,
    // wheel, accelerator, brake, clutch and steering.
    public static ReadOnlySpan<uint> AxisUsages =>
        [0xBB, 0xBA, 0xB0, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0xC4, 0xC5, 0xC6, 0xC8];
}

internal sealed class VJoyInterface : IVJoyInterface
{
    private const string Library = "vJoyInterface.dll";

    // Uninstall registry key the vJoy installer writes, which records where the DLL is.
    private const string UninstallKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{8E31F76F-74C3-47F1-9550-E041EEDC5FBB}_is1";

    static VJoyInterface() =>
        NativeLibrary.SetDllImportResolver(typeof(VJoyInterface).Assembly, Resolve);

    public bool Enabled() => vJoyEnabled();
    public int Status(uint id) => GetVJDStatus(id);
    public bool Acquire(uint id) => AcquireVJD(id);
    public void Relinquish(uint id) => RelinquishVJD(id);
    public int AxisExists(uint id, uint usage) => GetVJDAxisExist(id, usage);
    public bool TryGetRange(uint id, uint usage, out int min, out int max)
    {
        max = 0;
        return GetVJDAxisMin(id, usage, out min) && GetVJDAxisMax(id, usage, out max);
    }
    public int ButtonCount(uint id) => GetVJDButtonNumber(id);
    public bool WriteAxis(uint id, uint usage, int value) => SetAxis(value, id, usage);
    public bool WriteButton(uint id, byte button, bool pressed) => SetBtn(pressed, id, button);
    public bool WritePosition(uint id, VJoyPosition position) => UpdateVJD(id, ref position);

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

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool vJoyEnabled();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetVJDStatus(uint id);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AcquireVJD(uint id);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void RelinquishVJD(uint id);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetAxis(int value, uint id, uint axis);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetBtn([MarshalAs(UnmanagedType.Bool)] bool value, uint id, byte button);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateVJD(uint id, ref VJoyPosition position);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetVJDButtonNumber(uint id);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetVJDAxisExist(uint id, uint axis);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVJDAxisMin(uint id, uint axis, out int min);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVJDAxisMax(uint id, uint axis, out int max);
}
