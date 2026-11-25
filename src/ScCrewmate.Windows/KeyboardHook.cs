using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using ScCrewmate.Core;

namespace ScCrewmate.Windows;

/// <summary>
/// Reports every key press and release on this PC, whichever window has focus. Keys pass
/// through to their window unchanged.
/// </summary>
public sealed class KeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const uint WM_QUIT = 0x0012;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLKHF_ALTDOWN = 0x20;

    private readonly Channel<KeyEvent> _events =
        Channel.CreateUnbounded<KeyEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ManualResetEventSlim _ready = new();
    private readonly Thread _thread;
    private readonly HookProc _callback;
    private uint _threadId;
    private int _startError;

    public KeyboardHook()
    {
        _callback = Callback;
        _ = Task.Run(DispatchAsync);
        _thread = new Thread(RunHook) { IsBackground = true, Name = "ScCrewmate keyboard hook" };
        _thread.Start();
        _ready.Wait();
        if (_startError != 0)
        {
            throw new Win32Exception(_startError, "Windows refused the keyboard hook.");
        }
    }

    /// <summary>Raised on a background thread, one event at a time, in the order the keys arrived.</summary>
    public event Action<KeyEvent>? KeyChanged;

    /// <summary>Raised when a <see cref="KeyChanged"/> handler throws.</summary>
    public event Action<Exception>? HandlerFailed;

    // Windows calls the hook on the thread that installed it, and that thread must pump
    // messages. Windows removes a hook whose callback is slow, so the callback only queues.
    private void RunHook()
    {
        _threadId = GetCurrentThreadId();
        var hook = SetWindowsHookExW(WH_KEYBOARD_LL, _callback, GetModuleHandleW(null), 0);
        if (hook == 0)
        {
            _startError = Marshal.GetLastPInvokeError();
            _ready.Set();
            return;
        }

        PeekMessageW(out _, 0, 0, 0, 0);
        _ready.Set();

        while (GetMessageW(out _, 0, 0, 0) > 0)
        {
        }

        UnhookWindowsHookEx(hook);
    }

    private nint Callback(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var isDown = wParam is WM_KEYDOWN or WM_SYSKEYDOWN;
            _events.Writer.TryWrite(new KeyEvent(
                (int)data.vkCode,
                isDown,
                (data.flags & LLKHF_INJECTED) != 0,
                (data.flags & LLKHF_ALTDOWN) != 0));
        }

        return CallNextHookEx(0, code, wParam, lParam);
    }

    private async Task DispatchAsync()
    {
        await foreach (var key in _events.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                KeyChanged?.Invoke(key);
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

        _events.Writer.TryComplete();
        _ready.Dispose();
    }

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, HookProc callback, nint module, uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG message, nint window, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out MSG message, nint window, uint filterMin, uint filterMax, uint remove);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint threadId, uint message, nuint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? moduleName);
}
