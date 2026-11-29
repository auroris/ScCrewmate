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
        var chat = new ChatTracker(new FakeForeground(), WindowMatcher.Parse("Star Citizen"), acceptInjectedKeys: true);
        _local = new LocalAgentControls(_stick, _gunner, () => _focused, chat: chat);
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

    [Theory]
    [InlineData(VirtualKeys.Enter, false)]
    [InlineData(VirtualKeys.Escape, false)]
    [InlineData(VirtualKeys.Enter, true)]
    [InlineData(VirtualKeys.Escape, true)]
    public void TypingKeepsWalkingUntilFirstMovementKeyAfterChatCloses(int closeKey, bool injected)
    {
        int[] movementKeys = [VirtualKeys.W, VirtualKeys.A, VirtualKeys.S, VirtualKeys.D];
        foreach (var cancelKey in movementKeys)
        {
            _stick.Events.Clear();
            Press(VirtualKeys.Up, injected);
            Press(VirtualKeys.Enter, injected);
            foreach (var letter in movementKeys) Press(letter, injected);
            Press(closeKey, injected);

            Assert.True(_local.Walk.Enabled);
            Assert.Equal(["Y=1"], _stick.Events);

            _local.OnKey(new(cancelKey, IsDown: true, IsInjected: injected));
            Assert.False(_local.Walk.Enabled);
            Assert.Equal(["Y=1", "Y=0"], _stick.Events);
            _local.OnKey(new(cancelKey, IsDown: false, IsInjected: injected));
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

    [Fact]
    public void WalkContinuesWhileTaskedOutIgnoresUnfocusedWasdAndStopsWhenGameCloses()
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
        Assert.True(local.Walk.Enabled);
        Assert.Equal(["Y=1"], stick.Events);

        // Task out to steer the other account: Walk stays active and unfocused WASD/Up/Left are ignored.
        focused = false;
        local.Tick();
        Tap(VirtualKeys.W);
        Tap(VirtualKeys.A);
        Tap(VirtualKeys.S);
        Tap(VirtualKeys.D);
        Tap(VirtualKeys.Up);
        Tap(VirtualKeys.Left);
        local.Tick();
        Assert.True(local.Walk.Enabled);
        Assert.False(local.Seat.InTurret);
        Assert.Equal(["Y=1"], stick.Events);

        // Returning focus and tapping W cancels Walk cleanly.
        focused = true;
        Tap(VirtualKeys.W);
        Assert.False(local.Walk.Enabled);
        Assert.Equal(["Y=1", "Y=0"], stick.Events);

        // Closing Star Citizen while tasked out automatically releases Walk.
        Tap(VirtualKeys.Up);
        focused = false;
        local.Tick();
        Assert.True(local.Walk.Enabled);
        gameOpen = false;
        local.Tick();
        Assert.False(local.Walk.Enabled);
        Assert.Equal(["Y=1", "Y=0", "Y=1", "Y=0"], stick.Events);
    }
}
