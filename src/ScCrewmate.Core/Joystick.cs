namespace ScCrewmate.Core;

/// <summary>The axes of a virtual joystick.</summary>
public enum JoystickAxis
{
    X,
    Y,
    Z,
    RotationX,
    RotationY,
    RotationZ,
    Slider,
    Dial,
}

/// <summary>Drives a virtual joystick that the game reads like a physical one.</summary>
public interface IJoystickOutput
{
    /// <summary>Moves an axis. -1 and 1 are the ends of travel and 0 is the centre.</summary>
    void SetAxis(JoystickAxis axis, double value);

    /// <summary>Presses or releases a button. Buttons count from 1.</summary>
    void SetButton(int button, bool pressed);

    /// <summary>Centres every axis and releases every button.</summary>
    void Reset();
}

/// <summary>
/// One game function and the joystick control that operates it. Exactly one of
/// <see cref="Axis"/> and <see cref="Button"/> is set.
/// </summary>
public sealed record GameControl(string Id, string Name, JoystickAxis? Axis = null, int? Button = null)
{
    public string Describe() => Axis is { } axis ? $"{axis} axis" : $"button {Button}";
}

/// <summary>
/// The joystick layout the agent uses. Bind each control to its game function once, in the
/// game's keybinding screen on the alt PC.
/// </summary>
public static class ControlMap
{
    public static readonly GameControl Fire = new("fire", "Weapon Preset - Fire", Button: 1);
    public static readonly GameControl TargetUnderCursor = new("target-under-cursor", "Target under cursor", Button: 2);
    public static readonly GameControl Untarget = new("untarget", "Untarget", Button: 3);
    public static readonly GameControl TargetNearest = new("target-nearest", "Target nearest", Button: 4);
    public static readonly GameControl RecenterTurret = new("recenter", "Recenter turret (hold)", Button: 5);
    public static readonly GameControl TurretYaw = new("turret-yaw", "Turret yaw (left / right)", Axis: JoystickAxis.X);
    public static readonly GameControl TurretPitch = new("turret-pitch", "Turret pitch (up / down)", Axis: JoystickAxis.Y);

    public static IReadOnlyList<GameControl> All { get; } =
        [Fire, TargetUnderCursor, Untarget, TargetNearest, RecenterTurret, TurretYaw, TurretPitch];

    /// <summary>The highest button number in the layout.</summary>
    public static int ButtonCount => All.Max(control => control.Button ?? 0);

    public static GameControl For(RemoteCommand action) => action switch
    {
        RemoteCommand.TargetNearest => TargetNearest,
        RemoteCommand.TargetUnderCursor => TargetUnderCursor,
        RemoteCommand.Untarget => Untarget,
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };
}

/// <summary>Converts axis positions to the raw range a joystick driver reports.</summary>
public static class JoystickMath
{
    /// <summary>Maps -1..1 onto <paramref name="min"/>..<paramref name="max"/>, clamping values outside it.</summary>
    public static int ToRaw(double value, int min, int max)
    {
        if (double.IsNaN(value))
        {
            value = 0;
        }

        var position = (Math.Clamp(value, -1, 1) + 1) / 2;
        return (int)Math.Round(min + (position * ((double)max - min)));
    }
}

/// <summary>
/// Operates one control at a time so the game's keybinding screen can capture it. Select a
/// binding in the game during the countdown; the control then moves and the game records it.
/// </summary>
public sealed class BindingHelper(IJoystickOutput joystick, TextWriter output, Func<TimeSpan, Task>? delay = null)
{
    public static readonly TimeSpan Countdown = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan PulseLength = TimeSpan.FromSeconds(1);

    private readonly Func<TimeSpan, Task> _delay = delay ?? Task.Delay;

    public void List()
    {
        for (var i = 0; i < ControlMap.All.Count; i++)
        {
            var control = ControlMap.All[i];
            output.WriteLine($"  [{i + 1}] {control.Name,-26} {control.Describe()}");
        }
    }

    public async Task PulseAsync(GameControl control)
    {
        for (var seconds = (int)Countdown.TotalSeconds; seconds > 0; seconds--)
        {
            output.WriteLine($"  {control.Name}: moving in {seconds}...");
            await _delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }

        try
        {
            if (control.Axis is { } axis)
            {
                joystick.SetAxis(axis, 1);
            }
            else
            {
                joystick.SetButton(control.Button!.Value, true);
            }

            output.WriteLine($"  {control.Name}: {control.Describe()} is held.");
            await _delay(PulseLength).ConfigureAwait(false);
        }
        finally
        {
            joystick.Reset();
        }

        output.WriteLine($"  {control.Name}: released.");
    }
}
