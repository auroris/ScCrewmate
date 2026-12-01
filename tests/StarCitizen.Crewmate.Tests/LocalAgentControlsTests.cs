using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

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
    public void ChoosingADeviceDisarmsAndBlocksNewHotkeysUntilThePickerCloses()
    {
        Press(VirtualKeys.Up);
        _local.SetChoosingDevice(false);
        Assert.True(_local.Walking);
        _local.SetChoosingDevice(true);
        Press(VirtualKeys.Up);
        Press(VirtualKeys.Left);
        Assert.False(_local.GunnerEnabled);
        Assert.False(_local.Walking);
        _local.SetChoosingDevice(false);
        Press(VirtualKeys.Up);
        _local.Disarm();
        Press(VirtualKeys.Up);
        _local.Stop();
        Press(VirtualKeys.Up);
        Assert.Equal(["Y=1", "Y=0", "Y=1", "Y=0", "Y=1", "Y=0"], _stick.Events);
    }

    [Fact]
    public void BackgroundWalkIgnoresOtherWindowsAndStopsWhenGameCloses()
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
        foreach (var key in new[] { VirtualKeys.W, VirtualKeys.A, VirtualKeys.S, VirtualKeys.D }) Tap(key);
        Tap(VirtualKeys.Up);
        Tap(VirtualKeys.Left);
        Assert.True(local.Walking);
        Assert.False(local.GunnerEnabled);
        Assert.Equal(["Y=1"], stick.Events);

        focused = true;
        Tap(VirtualKeys.A);
        Assert.False(local.Walking);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueuedKeysUseTheirOriginalForegroundWindow(bool injected)
    {
        _local.OnKey(new(VirtualKeys.Up, true, injected) { GameFocusedAtCapture = false });
        _local.OnKey(new(VirtualKeys.Up, false, injected));
        Assert.False(_local.Walking);
        Press(VirtualKeys.Up, injected);
        _local.OnKey(new(VirtualKeys.W, true, injected) { GameFocusedAtCapture = false });
        Assert.True(_local.Walking);
        _focused = false;
        _local.OnKey(new(VirtualKeys.W, true, injected) { GameFocusedAtCapture = true });
        Assert.False(_local.Walking);
    }

    [Theory]
    [InlineData(BindingDelay.ThreeSeconds, VirtualKeys.Up)]
    [InlineData(BindingDelay.None, VirtualKeys.Up)]
    [InlineData(BindingDelay.ThreeSeconds, VirtualKeys.Left)]
    [InlineData(BindingDelay.None, VirtualKeys.Left)]
    public async Task GameHotkeyTakesOverAPendingOrHeldTestPulse(BindingDelay delay, int hotkey)
    {
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var helper = new BindingHelper(_stick, TextWriter.Null, _ => wait.Task, delay);
        using var cancellation = new CancellationTokenSource();
        var pulse = _local.SendBindingPulseAsync(helper, ControlMap.Fire, cancellation);
        _focused = false;
        Press(hotkey);
        Assert.False(cancellation.IsCancellationRequested);
        _focused = true;
        Press(hotkey);
        Assert.True(cancellation.IsCancellationRequested);
        wait.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pulse);
        List<string> expected = delay == BindingDelay.None ? ["button 1 down", "reset"] : [];
        if (hotkey == VirtualKeys.Up) expected.Add("Y=1");
        Assert.Equal(expected, _stick.Events);
        Assert.Equal(hotkey == VirtualKeys.Up, _local.Walking);
        Assert.Equal(hotkey == VirtualKeys.Left, _local.GunnerEnabled);
    }
}
