using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

public sealed class TurretKeyboardControlsTests
{
    private readonly Clock _clock = new();
    private readonly FakeKeyboard _keyboard = new();
    private readonly TurretKeyboardControls _keys;
    private bool _manualInput, _acceptsKeys = true;
    private static readonly TurretSight EmptyHud = new(TargetCue.None, 0, 0, AimRing.Idle) { CapturedAt = 1 };

    public TurretKeyboardControlsTests() =>
        _keys = new(_keyboard, () => _manualInput, () => _acceptsKeys, _clock);

    private void Tick(int ms, TurretSight sight = default, double x = 0, double y = 0, bool fire = false)
    {
        _clock.Milliseconds = ms;
        _keys.Update(new(sight, x, y, fire));
    }

    private void Observe(int start, int end, TurretSight sight)
    {
        for (int ms = start; ms <= end; ms += 100) Tick(ms, sight with { CapturedAt = ms });
    }

    [Fact]
    public void TargetRetriesDoNotDelayTheFiveSecondRecenterHoldOrItsNextMinute()
    {
        Tick(0, EmptyHud with { SelectedContactVisible = true });
        Observe(4_000, 59_900, EmptyHud);
        Assert.Equal(11, _keyboard.Events.Count(e => e == "down 06"));
        Assert.DoesNotContain("down 2E", _keyboard.Events);
        Tick(60_000, EmptyHud);
        Assert.Equal(["down 2E", "down 06"], _keyboard.Events.TakeLast(2));
        Tick(60_059, EmptyHud);
        Assert.Equal("down 06", _keyboard.Events.Last());
        Tick(60_060, EmptyHud);
        Assert.Equal("up 06", _keyboard.Events.Last());
        Observe(60_100, 64_900, EmptyHud);
        Tick(64_999, EmptyHud);
        Assert.DoesNotContain("up 2E", _keyboard.Events);
        Tick(65_000, EmptyHud);
        Assert.Equal(["up 2E", "down 06"], _keyboard.Events.TakeLast(2));
        Observe(65_100, 119_900, EmptyHud);
        Assert.Equal(1, _keyboard.Events.Count(e => e == "down 2E"));
        Tick(120_000, EmptyHud);
        Assert.Equal(2, _keyboard.Events.Count(e => e == "down 2E"));
    }

    [Theory]
    [InlineData(true, 0, 0, false)]
    [InlineData(false, 0.5, 0, false)]
    [InlineData(false, 0, -0.5, false)]
    [InlineData(false, 0, 0, true)]
    public void ControlInputInterruptsRecenterAndHoldsOffTheNextOne(bool manual, double x, double y, bool fire)
    {
        var target = EmptyHud with { Cue = TargetCue.Brackets };
        Tick(0, target);
        Tick(60_000, target);
        _manualInput = manual;
        Tick(61_000, target, x, y, fire);
        Tick(130_000, target, x, y, fire);
        Assert.Equal(["down 2E", "up 2E"], _keyboard.Events);
        // A key or mouse button release is itself a manual input event.
        Tick(130_100, target);
        _manualInput = false;
        Tick(190_099, target);
        Assert.Equal(2, _keyboard.Events.Count);
        Tick(190_100, target);
        Assert.Equal("down 2E", _keyboard.Events.Last());
    }

    [Theory]
    [InlineData(TargetCue.DirectionArrow, AimRing.Idle, false)]
    [InlineData(TargetCue.Brackets, AimRing.Idle, false)]
    [InlineData(TargetCue.Predicted, AimRing.Idle, false)]
    [InlineData(TargetCue.None, AimRing.Green, false)]
    [InlineData(TargetCue.None, AimRing.Idle, true)]
    [InlineData(TargetCue.None, AimRing.Unseen, false)]
    public void SelectionEvidenceOrUnreadableHudRestartsTheOneSecond(TargetCue cue, AimRing ring, bool panel)
    {
        Observe(0, 900, EmptyHud);
        Tick(1_000, EmptyHud with { Cue = cue, Ring = ring, SelectedContactVisible = panel });
        Observe(1_100, 2_000, EmptyHud);
        Assert.Empty(_keyboard.Events);
        Tick(2_100, EmptyHud);
        Assert.Equal(["down 06"], _keyboard.Events);
    }

    [Fact]
    public void ShortCaptureMissIsBridgedButLongGapsRequireFreshEvidence()
    {
        Observe(0, 900, EmptyHud);
        Tick(1_000);
        Assert.Empty(_keyboard.Events);
        Tick(1_040, EmptyHud);
        Assert.Equal(["down 06"], _keyboard.Events);
        Tick(1_100);
        Tick(8_000, EmptyHud);
        Observe(8_100, 8_900, EmptyHud);
        Assert.Equal(["down 06", "up 06"], _keyboard.Events);
        Tick(9_000, EmptyHud);
        Assert.Equal("down 06", _keyboard.Events.Last());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SwitchingOffOrLosingFocusReleasesBothKeysAndRestartsTheTimers(bool disable)
    {
        bool focused = true;
        var gunner = new TurretGunner(new FakeJoystick(), () => EmptyHud with
            { CapturedAt = _clock.Milliseconds, SelectedContactVisible = _clock.Milliseconds < 4_000 },
            () => focused, keyboardControls: _keys);
        gunner.SetModes(true, true);
        for (int ms = 0; ms <= 60_000; ms += 100)
        {
            _clock.Milliseconds = ms;
            gunner.Update();
        }
        Assert.Equal(["down 2E", "down 06"], _keyboard.Events.TakeLast(2));
        if (disable) gunner.SetModes(false, false);
        else { focused = false; gunner.Update(); }
        Assert.Equal(["up 2E", "up 06"], _keyboard.Events.TakeLast(2));
        int count = _keyboard.Events.Count;
        focused = true;
        gunner.SetModes(true, true);
        _clock.Milliseconds = 180_000;
        gunner.Update();
        Assert.Equal(count, _keyboard.Events.Count);
    }

    [Fact]
    public void LosingGameFocusReleasesHeldKeys()
    {
        Tick(0, EmptyHud with { SelectedContactVisible = true });
        Observe(4_000, 60_000, EmptyHud);
        _acceptsKeys = false;
        Tick(60_010, EmptyHud);
        Assert.Equal(["up 2E", "up 06"], _keyboard.Events.TakeLast(2));
    }

    [Fact]
    public void FirstAttemptIsAtOneSecondAndBriefReacquisitionCannotBypassTheRetryInterval()
    {
        Observe(0, 900, EmptyHud);
        Tick(999, EmptyHud);
        Assert.Empty(_keyboard.Events);
        Tick(1_000, EmptyHud);
        Assert.Equal(["down 06"], _keyboard.Events);
        Tick(1_060, EmptyHud with { Cue = TargetCue.Brackets });
        Observe(1_100, 5_900, EmptyHud);
        Tick(5_999, EmptyHud);
        Assert.Equal(["down 06", "up 06"], _keyboard.Events);
        Tick(6_000, EmptyHud);
        Assert.Equal(["down 06", "up 06", "down 06"], _keyboard.Events);
    }

    private sealed class Clock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
}
