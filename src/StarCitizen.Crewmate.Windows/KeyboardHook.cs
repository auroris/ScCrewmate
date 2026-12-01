using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Windows;

/// <summary>
/// Reports every key press and release on this PC, whichever window has focus. Keys pass
/// through to their window unchanged.
/// </summary>
public sealed class KeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const uint WM_QUIT = 0x0012;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLMHF_INJECTED = 0x01;

    private readonly WindowMatcher? _gameWindow;
    private readonly Channel<(KeyEvent Key, nint Window)> _events =
        Channel.CreateUnbounded<(KeyEvent, nint)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ManualResetEventSlim _ready = new();
    private readonly Thread _thread;
    private readonly HookProc _callback;
    private readonly HookProc? _mouseCallback;
    private readonly Lock _activityLock = new();
    private readonly HashSet<int> _held = [];
    private bool _hadInput;
    private uint _threadId;
    private int _startError;

    public KeyboardHook(bool monitorControlActivity = false, WindowMatcher? gameWindow = null)
    {
        _gameWindow = gameWindow;
        _callback = Callback;
        if (monitorControlActivity) _mouseCallback = MouseCallback;
        _ = Task.Run(DispatchAsync);
        _thread = new Thread(RunHook) { IsBackground = true, Name = "Star Citizen Crewmate keyboard hook" };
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

    /// <summary>Counts held controls and brief input between polls, including input from a streaming client.</summary>
    public bool ReadControlActivity()
    {
        lock (_activityLock)
        {
            bool active = _hadInput || _held.Count > 0;
            _hadInput = false;
            return active;
        }
    }

    private void RecordButton(int key, bool down)
    {
        lock (_activityLock)
        {
            _hadInput = true;
            if (!down) _held.Remove(key);
            else _held.Add(key);
        }
    }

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

        nint mouse = 0;
        if (_mouseCallback is not null)
        {
            mouse = SetWindowsHookExW(WH_MOUSE_LL, _mouseCallback, GetModuleHandleW(null), 0);
            if (mouse == 0)
            {
                _startError = Marshal.GetLastPInvokeError();
                UnhookWindowsHookEx(hook);
                _ready.Set();
                return;
            }
        }
        PeekMessageW(out _, 0, 0, 0, 0);
        _ready.Set();

        while (GetMessageW(out _, 0, 0, 0) > 0)
        {
        }

        if (mouse != 0) UnhookWindowsHookEx(mouse);
        UnhookWindowsHookEx(hook);
    }

    private nint Callback(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var isDown = wParam is WM_KEYDOWN or WM_SYSKEYDOWN;
            // The agent can send the same key the operator uses as a hotkey.
            // Moonlight also injects key events, but only this process sets EventTag.
            if ((data.flags & LLKHF_INJECTED) != 0 && data.dwExtraInfo == SendInputKeyboard.EventTag)
                return CallNextHookEx(0, code, wParam, lParam);
            if (_mouseCallback is not null)
                RecordButton((int)data.vkCode, isDown);
            var key = new KeyEvent(
                (int)data.vkCode,
                isDown,
                (data.flags & LLKHF_INJECTED) != 0);
            // Focus can switch before dispatch. Only the handle is needed on the hook thread.
            _events.Writer.TryWrite((key, isDown && _gameWindow is not null ? ForegroundWindow.GetForegroundWindow() : 0));
        }

        return CallNextHookEx(0, code, wParam, lParam);
    }

    private nint MouseCallback(int code, nint message, nint data)
    {
        if (code >= 0)
        {
            var mouse = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(data);
            if ((mouse.flags & LLMHF_INJECTED) != 0 && mouse.dwExtraInfo == SendInputKeyboard.EventTag)
                return CallNextHookEx(0, code, message, data);
            // Button messages use adjacent down/up pairs. XBUTTON1/2 share a message.
            int button = message switch
            {
                0x0201 or 0x0202 => 1,
                0x0204 or 0x0205 => 2,
                0x0207 or 0x0208 => 4,
                0x020B or 0x020C => (mouse.mouseData >> 16) == 1 ? 5 : 6,
                _ => 0,
            };
            if (button != 0) RecordButton(button, message is 0x0201 or 0x0204 or 0x0207 or 0x020B);
            else lock (_activityLock) _hadInput = true; // movement or wheel
        }
        return CallNextHookEx(0, code, message, data);
    }

    private async Task DispatchAsync()
    {
        await foreach (var (key, window) in _events.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                bool? gameFocused = key.IsDown ? _gameWindow?.Matches(ForegroundWindow.TitleOf(window)) : null;
                KeyChanged?.Invoke(key with { GameFocusedAtCapture = gameFocused });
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
    private struct MSLLHOOKSTRUCT
    {
        public int x, y;
        public uint mouseData, flags, time;
        public nuint dwExtraInfo;
    }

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
