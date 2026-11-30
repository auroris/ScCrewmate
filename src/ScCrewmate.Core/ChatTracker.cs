namespace ScCrewmate.Core;

/// <summary>
/// Follows whether the game's chat box is open. Enter opens and closes chat, and Escape
/// closes it, so the tracker watches those keys in the game windows. Each window title has
/// its own state, which keeps the primary game and the Moonlight window apart.
/// </summary>
public sealed class ChatTracker(IForegroundWindow foreground, WindowMatcher windows, bool acceptInjectedKeys = false,
    int? toggleKey = VirtualKeys.Enter, int? closeKey = VirtualKeys.Escape)
{
    private readonly Lock _sync = new();
    private readonly HashSet<string> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _down = [];

    /// <summary>Raised when chat opens or closes in any tracked window.</summary>
    public event Action? Changed;

    /// <summary>True while chat is believed open in the window that has focus.</summary>
    public bool IsOpenInForeground
    {
        get
        {
            var title = foreground.Title;
            lock (_sync)
            {
                return title is not null && _open.Contains(title);
            }
        }
    }

    public void OnKey(KeyEvent key)
    {
        bool isToggle = toggleKey.HasValue && key.VirtualKey == toggleKey.Value;
        bool isClose = closeKey.HasValue && key.VirtualKey == closeKey.Value;
        if ((!isToggle && !isClose) || (key.IsInjected && !acceptInjectedKeys))
        {
            return;
        }

        bool changed;
        lock (_sync)
        {
            if (!key.IsDown)
            {
                _down.Remove(key.VirtualKey);
                return;
            }

            // Later key-down events for a held key are auto-repeat.
            if (!_down.Add(key.VirtualKey))
            {
                return;
            }

            // Alt+Enter switches between windowed and full screen and leaves chat alone.
            if (key.VirtualKey == VirtualKeys.Enter && isToggle && key.AltDown)
            {
                return;
            }

            var title = foreground.Title;
            if (title is null || !windows.Matches(title))
            {
                return;
            }

            changed = isToggle && !_open.Contains(title)
                ? _open.Add(title)
                : _open.Remove(title);
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>Marks chat closed in every window. Use it when the tracker and the game disagree.</summary>
    public void Reset()
    {
        bool changed;
        lock (_sync)
        {
            changed = _open.Count > 0;
            _open.Clear();
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }
}
