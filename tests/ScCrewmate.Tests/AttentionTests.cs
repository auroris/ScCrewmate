using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public class AttentionTests
{
    private sealed class FakeSensor : ITargetSensor
    {
        public bool HasTarget { get; set; } = true;
    }

    private readonly FakeJoystick _joystick = new();
    private readonly FakeSensor _sensor = new();
    private readonly FakeForeground _foreground = new();
    private readonly EngagementController _engagement;

    public AttentionTests()
    {
        _engagement = new EngagementController(_joystick, _sensor, _foreground, WindowMatcher.Parse("Star Citizen"));
        _engagement.SetActive(true);
    }

    [Fact]
    public void IdleTurretWithATargetEngagesAndAFiringTurretStops()
    {
        Assert.Equal(AttentionResult.Engaged, _engagement.Attention());
        Assert.True(_engagement.Firing);
        Assert.Equal(["button 4 down"], _joystick.Events);

        Assert.Equal(AttentionResult.Stopped, _engagement.Attention());
        Assert.False(_engagement.Firing);
        Assert.Equal(["button 4 down", "button 4 up"], _joystick.Events);
    }

    [Fact]
    public void IdleTurretWithoutATargetStaysIdle()
    {
        _sensor.HasTarget = false;

        Assert.Equal(AttentionResult.NoTarget, _engagement.Attention());

        Assert.False(_engagement.Firing);
        Assert.Empty(_joystick.Events);
    }

    [Fact]
    public void EngagingNeedsTheGameWindowButStoppingDoesNot()
    {
        _foreground.Title = "Untitled - Notepad";
        Assert.Equal(AttentionResult.GameNotFocused, _engagement.Attention());

        _foreground.Title = "Star Citizen";
        _engagement.Attention();
        _foreground.Title = "Untitled - Notepad";

        Assert.Equal(AttentionResult.Stopped, _engagement.Attention());
    }

    [Fact]
    public void AFiringTurretStopsEvenAfterTheTargetIsGone()
    {
        _engagement.Attention();
        _sensor.HasTarget = false;

        Assert.Equal(AttentionResult.Stopped, _engagement.Attention());
    }

    [Fact]
    public void SwitchingOffStopsFiringAndIgnoresFurtherPresses()
    {
        var changes = 0;
        _engagement.Changed += () => changes++;
        _engagement.Attention();

        _engagement.SetActive(false);

        Assert.False(_engagement.Firing);
        Assert.Equal(["button 4 down", "button 4 up"], _joystick.Events);
        Assert.Equal(AttentionResult.Inactive, _engagement.Attention());
        Assert.Equal(2, changes);
    }

    [Fact]
    public void ButtonSendsOnlyForItsMouseButtonInAGameWindowWhileActive()
    {
        var sent = 0;
        var button = new AttentionButton(_foreground, WindowMatcher.Parse("Star Citizen;*Moonlight*"), () => sent++);

        button.OnMouseButtonDown(5);
        Assert.Equal(0, sent);

        button.Active = true;
        button.OnMouseButtonDown(4);
        button.OnMouseButtonDown(1);
        Assert.Equal(0, sent);

        button.OnMouseButtonDown(5);
        _foreground.Title = "Desktop - Moonlight";
        button.OnMouseButtonDown(5);
        Assert.Equal(2, sent);

        _foreground.Title = "Untitled - Notepad";
        button.OnMouseButtonDown(5);
        Assert.Equal(2, sent);
    }

    [Fact]
    public void AttentionTravelsOverTheProtocol()
    {
        Assert.Equal(RemoteCommand.Attention, MirrorProtocol.Decode("SCCM1 attention"u8));
    }
}
