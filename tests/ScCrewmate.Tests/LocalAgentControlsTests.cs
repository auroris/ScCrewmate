using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public sealed class LocalAgentControlsTests
{
    private readonly FakeJoystick _stick = new();
    private readonly TurretGunner _gunner;
    private readonly LocalAgentControls _local;
    private bool _focused = true;
    private TurretSight _sight = new(TargetCue.DirectionArrow, 0, -0.5, AimRing.Idle);

    public LocalAgentControlsTests()
    {
        _gunner = new TurretGunner(_stick, () => _sight, () => _focused);
        _local = new LocalAgentControls(_stick, _gunner, () => _focused);
    }

    private void Press(int key)
    {
        _local.OnKey(new(key, true));
        _local.OnKey(new(key, false));
    }

    [Fact]
    public void EachUpPressTogglesOnlyYAndIgnoresRepeatsAndManualTargeting()
    {
        _local.OnKey(new(VirtualKeys.Up, true));
        _local.OnKey(new(VirtualKeys.Up, true));
        _local.OnKey(new(VirtualKeys.Up, false));
        Press(VirtualKeys.T);
        Press(VirtualKeys.D5);
        _gunner.Update();
        Assert.Equal(["Y=1"], _stick.Events);
        Press(VirtualKeys.Up);
        Assert.Equal(["Y=1", "Y=0"], _stick.Events);
    }

    [Fact]
    public void LeftHandsYFromWalkingToTheGunnerAndReleasesFireOnSecondPress()
    {
        Press(VirtualKeys.Up);
        _local.OnKey(new(VirtualKeys.Left, true));
        _local.OnKey(new(VirtualKeys.Left, true));
        _local.OnKey(new(VirtualKeys.Left, false));
        Press(VirtualKeys.Up);
        _gunner.Update();
        Assert.Equal(["Y=1", "Y=0", "Y=0.5"], _stick.Events);
        _sight = _sight with { Ring = AimRing.Green };
        Assert.True(_gunner.Update().Firing);
        Press(VirtualKeys.Left);
        Assert.Equal(["button 1 up", "Y=0"], _stick.Events.TakeLast(2));
        Assert.False(_gunner.Update().Firing);
        Press(VirtualKeys.Up);
        Assert.Equal("Y=1", _stick.Events.Last());
    }

    [Theory]
    [InlineData(VirtualKeys.W)]
    [InlineData(VirtualKeys.A)]
    [InlineData(VirtualKeys.S)]
    [InlineData(VirtualKeys.D)]
    public void MovementKeyDownCancelsWalkingUntilUpArrowIsPressedAgain(int movementKey)
    {
        Press(VirtualKeys.Up);
        _local.OnKey(new(movementKey, false));
        Assert.Equal(["Y=1"], _stick.Events);

        _local.OnKey(new(movementKey, true));
        Assert.False(_local.Walk.Enabled);
        Assert.Equal(["Y=1", "Y=0"], _stick.Events);

        _local.OnKey(new(movementKey, true));
        _local.OnKey(new(movementKey, false));
        Press(VirtualKeys.Up);
        Assert.Equal(["Y=1", "Y=0", "Y=1"], _stick.Events);
    }

    [Fact]
    public void FocusLossReleasesWalkAndHeldKeysCannotReengageOnReturn()
    {
        Press(VirtualKeys.Up);
        _focused = false;
        _local.Tick();
        _local.OnKey(new(VirtualKeys.Up, true));
        Press(VirtualKeys.Left);
        _focused = true;
        _local.OnKey(new(VirtualKeys.Up, true));
        _local.Tick();
        Assert.Equal(["Y=1", "Y=0"], _stick.Events);
        Assert.False(_local.Seat.InTurret);
    }

    [Fact]
    public void ConsoleSeatKillAndShutdownReleaseWalking()
    {
        Press(VirtualKeys.Up);
        _local.Seat.Set(true);
        Press(VirtualKeys.Up);
        _local.Seat.Set(false);
        Press(VirtualKeys.Up);
        _local.Features.DisableAll();
        Press(VirtualKeys.Up);
        _local.Stop();
        Press(VirtualKeys.Up);
        Press(VirtualKeys.Left);
        Assert.Equal(["Y=1", "Y=0", "Y=1", "Y=0", "Y=1", "Y=0"], _stick.Events);
        Assert.False(_local.Seat.InTurret);
    }
}
