using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace ScCrewmate.Windows;

/// <summary>
/// Reports mouse button presses on this PC, whichever window has focus. It reads Windows raw
/// input through a hidden window, which observes the mouse and adds no delay to it.
/// </summary>
public sealed class RawMouseButtons : IDisposable
{
    private const uint WM_INPUT = 0x00FF;
    private const uint WM_QUIT = 0x0012;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIM_TYPEMOUSE = 0;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const int HeaderSize = 24;
    private const int ButtonFlagsOffset = HeaderSize + 4;
    private static readonly nint MessageOnlyParent = -3;

    // Raw input "button down" flags for buttons 1 to 5.
    private static readonly (ushort Flag, int Button)[] DownFlags =
        [(0x0001, 1), (0x0004, 2), (0x0010, 3), (0x0040, 4), (0x0100, 5)];

    private readonly Channel<int> _presses = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ManualResetEventSlim _ready = new();
    private readonly Thread _thread;
    private readonly WindowProc _windowProc;
    private readonly string _className = $"ScCrewmateRawMouse{Environment.ProcessId}_{Guid.NewGuid():N}";
    private uint _threadId;
    private int _startError;

    public RawMouseButtons()
    {
        _windowProc = HandleMessage;
        _ = Task.Run(DispatchAsync);
        _thread = new Thread(RunWindow) { IsBackground = true, Name = "ScCrewmate raw mouse" };
        _thread.Start();
        _ready.Wait();
        if (_startError != 0)
        {
            throw new Win32Exception(_startError, "Windows refused the raw mouse listener.");
        }
    }

    /// <summary>
    /// Raised on a background thread with the button number: 1 left, 2 right, 3 middle, 4 and
    /// 5 the side buttons.
    /// </summary>
    public event Action<int>? ButtonDown;

    /// <summary>Raised when a <see cref="ButtonDown"/> handler throws.</summary>
    public event Action<Exception>? HandlerFailed;

    private void RunWindow()
    {
        _threadId = GetCurrentThreadId();
        var instance = GetModuleHandleW(null);
        var windowClass = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_windowProc),
            hInstance = instance,
            lpszClassName = _className,
        };

        nint window = 0;
        if (RegisterClassExW(ref windowClass) != 0)
        {
            window = CreateWindowExW(0, _className, string.Empty, 0, 0, 0, 0, 0, MessageOnlyParent, 0, instance, 0);
        }

        var device = new RAWINPUTDEVICE { usUsagePage = 1, usUsage = 2, dwFlags = RIDEV_INPUTSINK, hwndTarget = window };
        if (window == 0 || !RegisterRawInputDevices([device], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
        {
            _startError = Marshal.GetLastPInvokeError();
            _ready.Set();
            return;
        }

        _ready.Set();

        while (GetMessageW(out var message, 0, 0, 0) > 0)
        {
            DispatchMessageW(ref message);
        }

        DestroyWindow(window);
        UnregisterClassW(_className, instance);
    }

    private nint HandleMessage(nint window, uint message, nint wParam, nint lParam)
    {
        if (message == WM_INPUT)
        {
            Span<byte> data = stackalloc byte[64];
            var size = (uint)data.Length;
            if (GetRawInputData(lParam, RID_INPUT, ref MemoryMarshal.GetReference(data), ref size, HeaderSize) is > 0 and <= 64
                && BitConverter.ToUInt32(data) == RIM_TYPEMOUSE)
            {
                var flags = BitConverter.ToUInt16(data[ButtonFlagsOffset..]);
                if (flags != 0)
                {
                    foreach (var (flag, button) in DownFlags)
                    {
                        if ((flags & flag) != 0)
                        {
                            _presses.Writer.TryWrite(button);
                        }
                    }
                }
            }
        }

        return DefWindowProcW(window, message, wParam, lParam);
    }

    private async Task DispatchAsync()
    {
        await foreach (var button in _presses.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                ButtonDown?.Invoke(button);
            }
            catch (Exception error)
            {
                HandlerFailed?.Invoke(error);
            }
        }
    }

    public void Dispose()
    {
        if (_threadId != 0 && _thread.IsAlive)
        {
            PostThreadMessageW(_threadId, WM_QUIT, 0, 0);
            _thread.Join(TimeSpan.FromSeconds(2));
        }

        _presses.Writer.TryComplete();
        _ready.Dispose();
    }

    private delegate nint WindowProc(nint window, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public nint hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public int x;
        public int y;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string className, nint instance);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices([In] RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint rawInput, uint command, ref byte data, ref uint size, uint headerSize);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG message, nint window, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG message);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint threadId, uint message, nuint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? moduleName);
}
