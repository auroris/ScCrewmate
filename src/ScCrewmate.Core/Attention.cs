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

/// <summary>What an attention press did on the agent.</summary>
public enum AttentionResult
{
    /// <summary>The turret will follow the selected target and wait for a green ring.</summary>
    Engaged,

    /// <summary>The turret stopped tracking and released fire.</summary>
    Stopped,

    /// <summary>The turret was idle and the HUD shows no target reticle.</summary>
    NoTarget,

    /// <summary>The turret was idle and the game window lacks focus.</summary>
    GameNotFocused,

    /// <summary>The feature is off or the character is outside a turret.</summary>
    Inactive,
}
