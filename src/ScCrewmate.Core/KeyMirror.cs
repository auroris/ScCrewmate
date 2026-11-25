using System.Text;

namespace ScCrewmate.Core;

/// <summary>The commands the main PC sends to the agent on the alt PC.</summary>
public enum RemoteCommand
{
    /// <summary>The attention button: stop firing, or engage the current target.</summary>
    Attention,

    /// <summary>The 5 key.</summary>
    TargetNearest,

    /// <summary>The T key.</summary>
    TargetUnderCursor,

    /// <summary>Alt+T.</summary>
    Untarget,
}

/// <summary>
/// The datagram format between remote and agent: the ASCII text <c>SCCM1</c>, a space and
/// the command name. The agent accepts only these named commands, so a datagram can do
/// nothing beyond what they do.
/// </summary>
public static class MirrorProtocol
{
    public const int DefaultPort = 47815;

    private const string Prefix = "SCCM1 ";

    public static byte[] Encode(RemoteCommand action) => Encoding.ASCII.GetBytes(Prefix + Name(action));

    public static RemoteCommand? Decode(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length > 64)
        {
            return null;
        }

        var text = Encoding.ASCII.GetString(datagram);
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var name = text[Prefix.Length..];
        foreach (var action in Enum.GetValues<RemoteCommand>())
        {
            if (Name(action) == name)
            {
                return action;
            }
        }

        return null;
    }

    public static string Name(RemoteCommand action) => action switch
    {
        RemoteCommand.Attention => "attention",
        RemoteCommand.TargetNearest => "target-nearest",
        RemoteCommand.TargetUnderCursor => "target-under-cursor",
        RemoteCommand.Untarget => "untarget",
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };
}

/// <summary>
/// Runs on the main PC. Turns presses of 5, T and Alt+T in the primary game window into
/// <see cref="RemoteCommand"/> values. A held key sends once. With a <see cref="ChatTracker"/>,
/// the keys stay on the main PC while the game's chat box is open.
/// </summary>
public sealed class KeyMirrorSender(
    IForegroundWindow foreground,
    WindowMatcher gameWindow,
    Action<RemoteCommand> send,
    ChatTracker? chat = null)
{
    private readonly HashSet<int> _down = [];

    public bool Active { get; set; }

    public void OnKey(KeyEvent key)
    {
        if (key.IsInjected)
        {
            return;
        }

        if (!key.IsDown)
        {
            _down.Remove(key.VirtualKey);
            return;
        }

        if (!_down.Add(key.VirtualKey) || !Active || chat?.IsOpenInForeground == true)
        {
            return;
        }

        // Shift and Ctrl combinations are different bindings, so they stay on the main PC.
        if (_down.Overlaps([VirtualKeys.LeftShift, VirtualKeys.RightShift, VirtualKeys.LeftControl, VirtualKeys.RightControl]))
        {
            return;
        }

        RemoteCommand? action = key.VirtualKey switch
        {
            VirtualKeys.D5 when !key.AltDown => RemoteCommand.TargetNearest,
            VirtualKeys.T when key.AltDown => RemoteCommand.Untarget,
            VirtualKeys.T => RemoteCommand.TargetUnderCursor,
            _ => null,
        };

        if (action is { } value && gameWindow.Matches(foreground.Title))
        {
            send(value);
        }
    }
}

/// <summary>Performs a targeting command in the game on the alt PC.</summary>
public interface ITargetingOutput
{
    Task TapAsync(RemoteCommand action);
}

/// <summary>Taps the game's default targeting keys: 5, T and Alt+T.</summary>
public sealed class KeyboardTargeting(IKeyboardOutput keyboard, Func<TimeSpan, Task>? delay = null) : ITargetingOutput
{
    private readonly Func<TimeSpan, Task> _delay = delay ?? Task.Delay;

    public async Task TapAsync(RemoteCommand action)
    {
        ushort[] chord = action switch
        {
            RemoteCommand.TargetNearest => [ScanCodes.D5],
            RemoteCommand.TargetUnderCursor => [ScanCodes.T],
            RemoteCommand.Untarget => [ScanCodes.LeftAlt, ScanCodes.T],
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

        var pressed = 0;
        try
        {
            foreach (var scanCode in chord)
            {
                keyboard.KeyDown(scanCode);
                pressed++;
            }

            await _delay(KeyMirrorReceiver.TapLength).ConfigureAwait(false);
        }
        finally
        {
            while (pressed > 0)
            {
                keyboard.KeyUp(chord[--pressed]);
            }
        }
    }
}

/// <summary>Taps the virtual joystick button that <see cref="ControlMap"/> assigns to each command.</summary>
public sealed class JoystickTargeting(IJoystickOutput joystick, Func<TimeSpan, Task>? delay = null) : ITargetingOutput
{
    private readonly Func<TimeSpan, Task> _delay = delay ?? Task.Delay;

    public async Task TapAsync(RemoteCommand action)
    {
        var button = ControlMap.For(action).Button!.Value;
        try
        {
            joystick.SetButton(button, true);
            await _delay(KeyMirrorReceiver.TapLength).ConfigureAwait(false);
        }
        finally
        {
            joystick.SetButton(button, false);
        }
    }
}

/// <summary>
/// Runs on the alt PC. Performs each received <see cref="RemoteCommand"/> while the feature
/// is active and the game window has focus.
/// </summary>
public sealed class KeyMirrorReceiver(ITargetingOutput output, IForegroundWindow foreground, WindowMatcher gameWindow)
{
    /// <summary>How long a tapped key or button stays down.</summary>
    public static readonly TimeSpan TapLength = TimeSpan.FromMilliseconds(60);

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public bool Active { get; set; }

    /// <summary>Returns true when the command was performed, false when it was skipped.</summary>
    public async Task<bool> HandleAsync(RemoteCommand action)
    {
        await _oneAtATime.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Active || !gameWindow.Matches(foreground.Title))
            {
                return false;
            }

            await output.TapAsync(action).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }
}