using System.Runtime.InteropServices;
using ScCrewmate.Core;

namespace ScCrewmate.Windows;

/// <summary>Reads the title of the window that has keyboard focus.</summary>
public sealed class ForegroundWindow : IForegroundWindow
{
    public string? Title
    {
        get
        {
            var window = GetForegroundWindow();
            if (window == 0)
            {
                return null;
            }

            var buffer = new char[512];
            var length = GetWindowTextW(window, buffer, buffer.Length);
            return length > 0 ? new string(buffer, 0, length) : null;
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint window, [Out] char[] text, int maxCount);
}
