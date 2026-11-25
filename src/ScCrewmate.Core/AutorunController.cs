namespace ScCrewmate.Core;

/// <summary>
/// Up arrow starts holding W in the focused game window, and a second press releases it.
/// The hold also ends when the user taps W or presses S, when focus moves to another
/// window, and when the feature is switched off.
/// <para>
/// With a <see cref="ChatTracker"/>, up arrow, W and S are left to the chat box while it is
/// open, and the hold continues. Typing a "w" lifts the key, so the controller presses W
/// again shortly after chat closes.
/// </para>
/// </summary>
public sealed class AutorunController
{
    /// <summary>The wait between chat closing and pressing W again, so the key stays out of the message.</summary>
    public static readonly TimeSpan ResumeDelay = TimeSpan.FromMilliseconds(150);

    private readonly Lock _sync = new();
    private readonly IKeyboardOutput _keyboard;
    private readonly IForegroundWindow _foreground;
    private readonly WindowMatcher _windows;
    private readonly ChatTracker? _chat;
    private readonly Func<TimeSpan, Task> _delay;
    private bool _active;
    private bool _holding;
    private bool _upArrowDown;

    public AutorunController(
        IKeyboardOutput keyboard,
        IForegroundWindow foreground,
        WindowMatcher windows,
        ChatTracker? chat = null,
        Func<TimeSpan, Task>? delay = null)
    {
        _keyboard = keyboard;
        _foreground = foreground;
        _windows = windows;
        _chat = chat;
        _delay = delay ?? Task.Delay;

        if (_chat is not null)
        {
            _chat.Changed += () => _ = ResumeAfterChatAsync();
        }
    }

    /// <summary>True while ScCrewmate holds W.</summary>
    public bool Holding
    {
        get
        {
            lock (_sync)
            {
                return _holding;
            }
        }
    }

    /// <summary>Raised when <see cref="Holding"/> changes.</summary>
    public event Action? Changed;

    public void SetActive(bool active)
    {
        bool changed;
        lock (_sync)
        {
            _active = active;
            changed = !active && Release();
        }

        Notify(changed);
    }

    public void OnKey(KeyEvent key)
    {
        if (key.IsInjected)
        {
            return;
        }

        var changed = false;
        lock (_sync)
        {
            var chatOpen = _chat?.IsOpenInForeground == true;

            if (key.VirtualKey == VirtualKeys.Up)
            {
                if (!key.IsDown)
                {
                    _upArrowDown = false;
                }
                else if (!_upArrowDown)
                {
                    // Later key-down events for a held key are auto-repeat.
                    _upArrowDown = true;
                    if (chatOpen)
                    {
                        // The chat box uses up arrow itself.
                    }
                    else if (_holding)
                    {
                        changed = Release();
                    }
                    else if (_active && _windows.Matches(_foreground.Title))
                    {
                        _keyboard.KeyDown(ScanCodes.W);
                        _holding = true;
                        changed = true;
                    }
                }
            }
            else if (_holding && !chatOpen && key.VirtualKey == VirtualKeys.W && !key.IsDown)
            {
                // The user's own release of W already lifted the key.
                _holding = false;
                changed = true;
            }
            else if (_holding && !chatOpen && key.VirtualKey == VirtualKeys.S && key.IsDown)
            {
                changed = Release();
            }
        }

        Notify(changed);
    }

    /// <summary>Releases W when focus has left the game window. Call this a few times a second.</summary>
    public void Tick()
    {
        bool changed;
        lock (_sync)
        {
            changed = _holding && !_windows.Matches(_foreground.Title) && Release();
        }

        Notify(changed);
    }

    private async Task ResumeAfterChatAsync()
    {
        if (!Holding || _chat!.IsOpenInForeground)
        {
            return;
        }

        await _delay(ResumeDelay).ConfigureAwait(false);

        lock (_sync)
        {
            if (_holding && !_chat.IsOpenInForeground && _windows.Matches(_foreground.Title))
            {
                _keyboard.KeyDown(ScanCodes.W);
            }
        }
    }

    private bool Release()
    {
        if (!_holding)
        {
            return false;
        }

        _keyboard.KeyUp(ScanCodes.W);
        _holding = false;
        return true;
    }

    private void Notify(bool changed)
    {
        if (changed)
        {
            Changed?.Invoke();
        }
    }
}
