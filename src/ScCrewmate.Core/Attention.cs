namespace ScCrewmate.Core;

/// <summary>
/// Runs on the main PC. Sends the attention command when the chosen mouse button is pressed
/// in a game window.
/// </summary>
public sealed class AttentionButton(IForegroundWindow foreground, WindowMatcher windows, Action send, int button = 5)
{
    public bool Active { get; set; }

    /// <param name="pressedButton">Mouse button number: 1 left, 2 right, 3 middle, 4 and 5 the side buttons.</param>
    public void OnMouseButtonDown(int pressedButton)
    {
        if (Active && pressedButton == button && windows.Matches(foreground.Title))
        {
            send();
        }
    }
}

/// <summary>Reports whether the turret HUD shows a target reticle.</summary>
public interface ITargetSensor
{
    bool HasTarget { get; }
}

/// <summary>
/// Stands in for screen reading, which is still to be built: it reports a target at all
/// times, so the attention button engages whenever it is pressed.
/// </summary>
public sealed class AssumedTarget : ITargetSensor
{
    public bool HasTarget => true;
}

/// <summary>What an attention press did on the agent.</summary>
public enum AttentionResult
{
    /// <summary>The turret started firing.</summary>
    Engaged,

    /// <summary>The turret stopped firing.</summary>
    Stopped,

    /// <summary>The turret was idle and the HUD shows no target reticle.</summary>
    NoTarget,

    /// <summary>The turret was idle and the game window lacks focus.</summary>
    GameNotFocused,

    /// <summary>The feature is off or the character is outside a turret.</summary>
    Inactive,
}

/// <summary>
/// Runs on the alt PC and decides what an attention press means. A firing turret stops. An
/// idle turret with a target reticle engages it, which holds the fire button until the next
/// press.
/// </summary>
public sealed class EngagementController(
    IJoystickOutput joystick,
    ITargetSensor sensor,
    IForegroundWindow foreground,
    WindowMatcher gameWindow)
{
    private readonly Lock _sync = new();
    private bool _active;
    private bool _firing;

    /// <summary>True while the controller holds the fire button.</summary>
    public bool Firing
    {
        get
        {
            lock (_sync)
            {
                return _firing;
            }
        }
    }

    /// <summary>Raised when <see cref="Firing"/> changes.</summary>
    public event Action? Changed;

    /// <summary>Follows the feature switch and turret gate. Turning it off stops firing.</summary>
    public void SetActive(bool active)
    {
        bool changed;
        lock (_sync)
        {
            _active = active;
            changed = !active && StopFiring();
        }

        Notify(changed);
    }

    public AttentionResult Attention()
    {
        AttentionResult result;
        lock (_sync)
        {
            if (!_active)
            {
                result = AttentionResult.Inactive;
            }
            else if (_firing)
            {
                StopFiring();
                result = AttentionResult.Stopped;
            }
            else if (!gameWindow.Matches(foreground.Title))
            {
                result = AttentionResult.GameNotFocused;
            }
            else if (!sensor.HasTarget)
            {
                result = AttentionResult.NoTarget;
            }
            else
            {
                joystick.SetButton(ControlMap.Fire.Button!.Value, true);
                _firing = true;
                result = AttentionResult.Engaged;
            }
        }

        Notify(result is AttentionResult.Engaged or AttentionResult.Stopped);
        return result;
    }

    private bool StopFiring()
    {
        if (!_firing)
        {
            return false;
        }

        joystick.SetButton(ControlMap.Fire.Button!.Value, false);
        _firing = false;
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
