using System.Runtime.InteropServices;
using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Windows;

/// <summary>Reads the title of the window that has keyboard focus and locates running game windows.</summary>
public sealed class ForegroundWindow : IForegroundWindow
{
    public string? Title => TitleOf(GetForegroundWindow());

    /// <summary>
    /// Finds a visible top-level window matching <paramref name="matcher"/>, preferring the foreground window
    /// and a cached handle so 60 Hz polling stays lightweight.
    /// </summary>
    public static nint FindWindow(WindowMatcher matcher, nint cached = 0, bool excludeMinimized = false)
    {
        var fg = GetForegroundWindow();
        if (MatchesWindow(fg, matcher, excludeMinimized)) return fg;
        if (cached != 0 && cached != fg && MatchesWindow(cached, matcher, excludeMinimized)) return cached;

        nint found = 0;
        EnumWindows((hwnd, _) =>
        {
            if (hwnd == fg || hwnd == cached) return true;
            if (!MatchesWindow(hwnd, matcher, excludeMinimized)) return true;
            found = hwnd;
            return false;
        }, 0);
        return found;
    }

    internal static bool MatchesWindow(nint window, WindowMatcher matcher, bool excludeMinimized)
    {
        if (window == 0 || !IsWindow(window) || !IsWindowVisible(window)) return false;
        if (excludeMinimized && IsIconic(window)) return false;
        return matcher.Matches(TitleOf(window));
    }

    internal static string? TitleOf(nint window)
    {
        if (window == 0) return null;

        var buffer = new char[512];
        var length = GetWindowTextW(window, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : null;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint window, [Out] char[] text, int maxCount);
}
