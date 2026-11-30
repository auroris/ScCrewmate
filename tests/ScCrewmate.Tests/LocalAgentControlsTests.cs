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

    private void Press(int key, bool injected = false)
    {
        _local.OnKey(new(key, true, IsInjected: injected));
        _local.OnKey(new(key, false, IsInjected: injected));
    }

    [Fact]
    public void EachUpPressTogglesOnlyYAndIgnoresRepeatsAndManualTargeting()
    {
        _local.OnKey(new(VirtualKeys.Up, true));
        _local.OnKey(new(VirtualKeys.Up, true));
        _local.OnKey(new(VirtualKeys.Up, false));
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
        Assert.False(_local.Walking);
        Assert.Equal(["Y=1", "Y=0"], _stick.Events);

        _local.OnKey(new(movementKey, true));
        _local.OnKey(new(movementKey, false));
        Press(VirtualKeys.Up);
        Assert.Equal(["Y=1", "Y=0", "Y=1"], _stick.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MovementWhileTypingImmediatelyCancelsWalking(bool injected)
    {
        foreach (int key in new[] { VirtualKeys.W, VirtualKeys.A, VirtualKeys.S, VirtualKeys.D })
        {
            _stick.Events.Clear();
            Press(VirtualKeys.Up, injected);
            Press(VirtualKeys.Enter, injected);
            Press(key, injected);
            Assert.False(_local.Walking);
            Assert.Equal(["Y=1", "Y=0"], _stick.Events);
        }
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
        Assert.False(_local.GunnerEnabled);
    }

    [Fact]
    public void BindingPageDisarmsAndBlocksNewHotkeysUntilYouLeave()
    {
        Press(VirtualKeys.Up);
        _local.SetBindingMode(false);
        Assert.True(_local.Walking);
        _local.SetBindingMode(true);
        Press(VirtualKeys.Up);
        Press(VirtualKeys.Left);
        Assert.False(_local.GunnerEnabled);
        Assert.False(_local.Walking);
        _local.SetBindingMode(false);
        Press(VirtualKeys.Up);
        _local.Disarm();
        Press(VirtualKeys.Up);
        _local.Stop();
        Press(VirtualKeys.Up);
        Assert.Equal(["Y=1", "Y=0", "Y=1", "Y=0", "Y=1", "Y=0"], _stick.Events);
    }

    [Fact]
    public void BackgroundWalkStopsOnAnyMovementPressOrWhenGameCloses()
    {
        var stick = new FakeJoystick();
        bool focused = true, gameOpen = true;
        var gunner = new TurretGunner(stick, () => _sight, () => gameOpen);
        var local = new LocalAgentControls(stick, gunner, () => focused, keepRunning: () => gameOpen);

        void Tap(int key)
        {
            local.OnKey(new(key, true));
            local.OnKey(new(key, false));
        }

        // Start autorun while focused in Star Citizen.
        Tap(VirtualKeys.Up);
        Assert.True(local.Walking);
        Assert.Equal(["Y=1"], stick.Events);

        focused = false;
        local.Tick();
        Assert.True(local.Walking);
        Tap(VirtualKeys.A);
        Tap(VirtualKeys.Up);
        Tap(VirtualKeys.Left);
        Assert.False(local.Walking);
        Assert.False(local.GunnerEnabled);
        Assert.Equal(["Y=1", "Y=0"], stick.Events);

        focused = true;
        // Closing Star Citizen while tasked out automatically releases Walk.
        Tap(VirtualKeys.Up);
        focused = false;
        local.Tick();
        Assert.True(local.Walking);
        gameOpen = false;
        local.Tick();
        Assert.False(local.Walking);
        Assert.Equal(["Y=1", "Y=0", "Y=1", "Y=0"], stick.Events);
    }
}
