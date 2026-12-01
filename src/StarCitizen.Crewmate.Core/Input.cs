namespace StarCitizen.Crewmate.Core;

/// <summary>One key press or release seen by the keyboard listener.</summary>
/// <param name="VirtualKey">Windows virtual-key code.</param>
/// <param name="IsDown">True for a press, false for a release.</param>
/// <param name="IsInjected">True when software produced the event, including input forwarded by Moonlight.</param>
public readonly record struct KeyEvent(int VirtualKey, bool IsDown, bool IsInjected = false)
{
    // Recorded before the keyboard hook queues the event for dispatch.
    public long CapturedAt { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
    /// <summary>Whether the key-down targeted the game, when the listener supplies window information.</summary>
    public bool? GameFocusedAtCapture { get; init; }
}

/// <summary>Windows virtual-key codes for the keys Star Citizen Crewmate listens for.</summary>
public static class VirtualKeys
{
    public const int Enter = 0x0D;
    public const int Escape = 0x1B;
    public const int Left = 0x25;
    public const int Up = 0x26;
    public const int Right = 0x27;
    public const int D5 = 0x35;
    public const int A = 0x41;
    public const int D = 0x44;
    public const int S = 0x53;
    public const int W = 0x57;
}

/// <summary>Keyboard scan codes for the keys Star Citizen Crewmate presses. Games read scan codes.</summary>
public static class ScanCodes
{
    public const ushort C = 0x2E;
    public const ushort D5 = 0x06;
    public const ushort W = 0x11;
}

/// <summary>Presses and releases keys in the focused window.</summary>
public interface IKeyboardOutput
{
    void KeyDown(ushort scanCode);

    void KeyUp(ushort scanCode);
}

public interface IMouseOutput
{
    void MoveRelative(int dx, int dy);
    void SetLeftButton(bool pressed);
}

/// <summary>Reports the title of the window that has keyboard focus.</summary>
public interface IForegroundWindow
{
    string? Title { get; }
}

/// <summary>
/// Matches window titles against patterns, ignoring case. A pattern matches the whole title.
/// A leading or trailing <c>*</c> matches any text, so <c>*Moonlight*</c> matches a title
/// that contains "Moonlight".
/// </summary>
public sealed class WindowMatcher(IEnumerable<string> patterns)
{
    private readonly string[] _patterns = [.. patterns.Select(p => p.Trim()).Where(p => p.Length > 0)];

    /// <summary>Parses a semicolon-separated pattern list such as <c>Star Citizen;*Moonlight*</c>.</summary>
    public static WindowMatcher Parse(string patterns) => new(patterns.Split(';'));

    public bool Matches(string? title)
    {
        if (string.IsNullOrEmpty(title))
        {
            return false;
        }

        // The LIVE client appends a space to its window caption.
        title = title.Trim();
        foreach (var pattern in _patterns)
        {
            var open = pattern.StartsWith('*');
            var close = pattern.Length > 1 && pattern.EndsWith('*');
            var text = pattern.Trim('*');
            var matched = (open, close) switch
            {
                (true, true) => title.Contains(text, StringComparison.OrdinalIgnoreCase),
                (true, false) => title.EndsWith(text, StringComparison.OrdinalIgnoreCase),
                (false, true) => title.StartsWith(text, StringComparison.OrdinalIgnoreCase),
                _ => title.Equals(text, StringComparison.OrdinalIgnoreCase),
            };

            if (matched)
            {
                return true;
            }
        }

        return false;
    }
}
