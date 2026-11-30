using System.ComponentModel;
using System.Runtime.InteropServices;
using ScCrewmate.Core;

namespace ScCrewmate.Windows;

/// <summary>
/// Presses and releases keys through the Windows <c>SendInput</c> function. The keys go to
/// whichever window has focus, and Windows marks them as injected.
/// </summary>
public sealed class SendInputKeyboard : IKeyboardOutput
{
    internal static readonly nuint EventTag = 0x53430000u ^ (uint)Environment.ProcessId;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    public void KeyDown(ushort scanCode) => Send(scanCode, KEYEVENTF_SCANCODE);

    public void KeyUp(ushort scanCode) => Send(scanCode, KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP);

    private static void Send(ushort scanCode, uint flags)
    {
        if ((scanCode & 0xFF00) == 0xE000)
        {
            flags |= KEYEVENTF_EXTENDEDKEY;
            scanCode &= 0x00FF;
        }
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            data = new InputUnion { keyboard = new KEYBDINPUT { wScan = scanCode, dwFlags = flags, dwExtraInfo = EventTag } },
        };

        if (SendInput(1, [input], Marshal.SizeOf<INPUT>()) != 1)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Windows rejected the key event.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion data;
    }

    // The mouse member is the union's largest and gives the structure its Windows size.
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT mouse;

        [FieldOffset(0)]
        public KEYBDINPUT keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] INPUT[] inputs, int size);
}
