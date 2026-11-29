using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public sealed class UnreachableTargetTests
{
    private readonly Clock _clock = new();
    private readonly FakeKeyboard _keyboard = new();
    private readonly TurretKeyboardControls _keys;
    private bool _manualInput, _acceptsKeys = true;

    private static readonly TurretSight BaseSight = new(TargetCue.None, 0, 0, AimRing.Idle)
    {
        CapturedAt = 1,
        SightScale = 1.0,
    };

    public UnreachableTargetTests() =>
        _keys = new(_keyboard, () => _manualInput, () => _acceptsKeys, _clock);

    private void Tick(int ms, TurretSight sight, double x = 0, double y = 0, bool fire = false)
    {
        _clock.Milliseconds = ms;
        _keys.Update(new(sight with { CapturedAt = ms + 1 }, x, y, fire));
    }

    [Fact]
    public void TraverseLimitWarningCyclesHostileAtTwelveHundredMsAndRespectsCooldown()
    {
        var stuckAtLimit = BaseSight with
        {
            Cue = TargetCue.DirectionArrow,
            X = 0,
            Y = 1.0,
            SightLimitReached = true,
            SelectedContactVisible = true,
        };

        for (int ms = 0; ms <= 1_100; ms += 100)
            Tick(ms, stuckAtLimit, x: 0, y: -0.9);
        Assert.Empty(_keyboard.Events);

        Tick(1_200, stuckAtLimit, x: 0, y: -0.9);
        Assert.Equal(["down 06"], _keyboard.Events);
        Assert.Equal(1, _keys.UnreachableCycleCount);
        Assert.Equal(UnreachableReason.TraverseLimit, _keys.LastCycleReason);
        Assert.True(_keys.IsSettlingAfterCycle);

        // Key releases after TapLength (60 ms) and stick settle expires after 200 ms.
        Tick(1_260, stuckAtLimit, x: 0, y: 0);
        Assert.Equal(["down 06", "up 06"], _keyboard.Events);
        _clock.Milliseconds = 1_400;
        Assert.False(_keys.IsSettlingAfterCycle);

        // Cooldown prevents re-cycling for 2.5 s (until 3,700 ms), then needs another 1.2 s (until 4,900 ms).
        for (int ms = 1_300; ms <= 4_800; ms += 100)
            Tick(ms, stuckAtLimit, x: 0, y: -0.9);
        Assert.Equal(1, _keys.UnreachableCycleCount);

        Tick(4_900, stuckAtLimit, x: 0, y: -0.9);
        Assert.Equal(2, _keys.UnreachableCycleCount);
        Assert.Equal("down 06", _keyboard.Events.Last());
    }

    [Fact]
    public void TraverseLimitSurvivesBriefFlickerButResetsOnGreenRingOrManualInput()
    {
        var stuck = BaseSight with
        {
            Cue = TargetCue.DirectionArrow,
            X = 0,
            Y = 1.0,
            SightLimitReached = true,
            SelectedContactVisible = true,
        };

        // 700 ms at limit, 100 ms single-frame flicker without limit, then 500 ms more -> triggers at 1,200 ms.
        for (int ms = 0; ms <= 700; ms += 100)
            Tick(ms, stuck, y: -0.8);
        Tick(800, stuck with { SightLimitReached = false, Cue = TargetCue.None }, y: -0.8);
        for (int ms = 900; ms <= 1_100; ms += 100)
            Tick(ms, stuck, y: -0.8);
        Assert.Empty(_keyboard.Events);
        Tick(1_200, stuck, y: -0.8);
        Assert.Equal(1, _keys.UnreachableCycleCount);

        // Reset and verify GreenRing aborts the traverse-limit timer.
        _keys.Reset();
        _keyboard.Events.Clear();
        for (int ms = 5_000; ms <= 6_000; ms += 100)
            Tick(ms, stuck, y: -0.8);
        Tick(6_100, stuck with { Ring = AimRing.Green }, y: -0.8, fire: true);
        for (int ms = 6_200; ms <= 7_200; ms += 100)
            Tick(ms, stuck, y: -0.8);
        Assert.Empty(_keyboard.Events);

        // Manual input resets the timer as well.
        _manualInput = true;
        Tick(7_300, stuck, y: -0.8);
        _manualInput = false;
        for (int ms = 7_400; ms <= 8_400; ms += 100)
            Tick(ms, stuck, y: -0.8);
        Assert.Empty(_keyboard.Events);
    }

    [Fact]
    public void TraverseLimitWithClosingBracketsDoesNotFalseCycle()
    {
        // Sweeping past a narrow hull strut while the ship closes toward center.
        for (int step = 0; step <= 20; step++)
        {
            int ms = step * 100;
            int dy = Math.Max(40, 260 - step * 10); // shrinks 100 px/sec
            var sight = BaseSight with
            {
                Cue = TargetCue.Brackets,
                SightLimitReached = true,
                TargetOffset = (0, dy),
            };
            Tick(ms, sight, y: -0.8);
        }

        Assert.Empty(_keyboard.Events);
        Assert.Equal(0, _keys.UnreachableCycleCount);
    }

    [Fact]
    public void UnwarnedStuckBracketsCycleAfterTwoSecondsButClosingBracketsDoNot()
    {
        var stuckBrackets = BaseSight with
        {
            Cue = TargetCue.Brackets,
            TargetOffset = (0, 180),
        };

        for (int ms = 0; ms <= 1_900; ms += 100)
            Tick(ms, stuckBrackets, y: -0.9);
        Assert.Empty(_keyboard.Events);

        Tick(2_000, stuckBrackets, y: -0.9);
        Assert.Equal(["down 06"], _keyboard.Events);
        Assert.Equal(UnreachableReason.StuckSlew, _keys.LastCycleReason);

        // Steady closing brackets never false-cycle.
        _keys.Reset();
        _keyboard.Events.Clear();
        for (int step = 0; step <= 40; step++)
        {
            int ms = 6_000 + step * 100;
            int dy = Math.Max(30, 320 - step * 7); // closes ~70 px/sec
            Tick(ms, stuckBrackets with { TargetOffset = (0, dy) }, y: -0.8);
        }
        Assert.Empty(_keyboard.Events);
    }

    [Fact]
    public void VerticalArrowCyclesAtTwoPointFiveSecondsWhileHorizontalArrowAllowsSlowYawSweep()
    {
        // Predominantly vertical bearing (pitch stop) triggers at 2.5 s.
        var verticalArrow = BaseSight with { Cue = TargetCue.DirectionArrow, X = 0.1, Y = 0.99 };
        for (int ms = 0; ms <= 2_400; ms += 100)
            Tick(ms, verticalArrow, x: 0.1, y: -0.9);
        Assert.Empty(_keyboard.Events);
        Tick(2_500, verticalArrow, x: 0.1, y: -0.9);
        Assert.Equal(1, _keys.UnreachableCycleCount);
        Assert.Equal(UnreachableReason.StuckSlew, _keys.LastCycleReason);

        // Predominantly horizontal bearing (slow 360-deg turret turning 180 deg) must NOT trigger at 2.5 s or 3.8 s.
        _keys.Reset();
        _keyboard.Events.Clear();
        var horizontalArrow = BaseSight with { Cue = TargetCue.DirectionArrow, X = 1.0, Y = 0.05 };
        for (int ms = 6_000; ms <= 9_900; ms += 100)
            Tick(ms, horizontalArrow, x: 0.95, y: 0);
        Assert.Empty(_keyboard.Events);

        // Still pinned horizontally at 4.0 s -> triggers as a yaw bulkhead stop.
        Tick(10_000, horizontalArrow, x: 0.95, y: 0);
        Assert.Equal(2, _keys.UnreachableCycleCount);
    }

    [Fact]
    public void BearingRotationOrTransitionToBracketsResetsStuckTimer()
    {
        // Rotate arrow smoothly by 25 deg every 1.5 s -> never triggers.
        for (int step = 0; step <= 50; step++)
        {
            int ms = step * 100;
            double rad = (step / 15) * (25.0 * Math.PI / 180.0);
            var arrow = BaseSight with
            {
                Cue = TargetCue.DirectionArrow,
                X = Math.Sin(rad),
                Y = Math.Cos(rad),
            };
            Tick(ms, arrow, x: Math.Sin(rad), y: -Math.Cos(rad));
        }
        Assert.Empty(_keyboard.Events);

        // 2.0 s vertical arrow transitioning into Brackets resets the timer instead of firing at 2.5 s.
        var downArrow = BaseSight with { Cue = TargetCue.DirectionArrow, X = 0, Y = 1.0 };
        for (int ms = 6_000; ms <= 8_000; ms += 100)
            Tick(ms, downArrow, y: -0.9);
        var acquiredBrackets = BaseSight with { Cue = TargetCue.Brackets, TargetOffset = (0, 150) };
        for (int ms = 8_100; ms <= 9_500; ms += 100)
            Tick(ms, acquiredBrackets, y: -0.9);
        Assert.Empty(_keyboard.Events);
    }

    [Fact]
    public void DisablingFeatureOrOpeningChatSuppressesUnreachableCycling()
    {
        var stuck = BaseSight with
        {
            Cue = TargetCue.DirectionArrow,
            X = 0,
            Y = 1.0,
            SightLimitReached = true,
            SelectedContactVisible = true,
        };

        _keys.CycleUnreachableEnabled = false;
        for (int ms = 0; ms <= 3_000; ms += 100)
            Tick(ms, stuck, y: -0.9);
        Assert.Empty(_keyboard.Events);

        _keys.CycleUnreachableEnabled = true;
        _acceptsKeys = false;
        for (int ms = 3_100; ms <= 5_000; ms += 100)
            Tick(ms, stuck, y: -0.9);
        Assert.Empty(_keyboard.Events);
    }

    [Fact]
    public void GunnerBrieflyReleasesStickToNeutralAfterCyclingUnreachableTarget()
    {
        var stick = new FakeJoystick();
        var sight = BaseSight with
        {
            Cue = TargetCue.DirectionArrow,
            X = 0,
            Y = 0.9,
            SightLimitReached = true,
            SelectedContactVisible = true,
        };
        var gunner = new TurretGunner(stick, () => sight with { CapturedAt = _clock.Milliseconds + 1 },
            () => true, keyboardControls: _keys);
        gunner.SetModes(track: true, autoFire: true, attention: false);

        for (int ms = 0; ms <= 1_200; ms += 100)
        {
            _clock.Milliseconds = ms;
            gunner.Update();
        }
        Assert.Equal(1, _keys.UnreachableCycleCount);
        Assert.True(_keys.IsSettlingAfterCycle);

        // Next update during the 200 ms settle window releases stick to neutral so the turret lifts off the stop.
        _clock.Milliseconds = 1_250;
        var settlingSample = gunner.Update();
        Assert.Equal(0, settlingSample.StickX);
        Assert.Equal(0, settlingSample.StickY);
        Assert.Equal(SteeringState.Neutral, settlingSample.Steering);

        // After the 200 ms settle window, tracking resumes normally on the newly selected target.
        _clock.Milliseconds = 1_450;
        sight = BaseSight with { Cue = TargetCue.DirectionArrow, X = 0.7, Y = 0 };
        var resumedSample = gunner.Update();
        Assert.Equal(0.7, resumedSample.StickX, precision: 3);
        Assert.Equal(SteeringState.Tracking, resumedSample.Steering);
    }

    [Fact]
    public void LocalAgentControlsTogglesCycleUnreachableWithLeftArrowAndIndependently()
    {
        var stick = new FakeJoystick();
        var gunner = new TurretGunner(stick, () => BaseSight, () => true, keyboardControls: _keys);
        var local = new LocalAgentControls(stick, gunner, () => true, _keys);

        Assert.False(local.Features.IsActive(local.CycleUnreachable));

        // Left Arrow enables Track, Fire, and CycleUnreachable together.
        local.OnKey(new(VirtualKeys.Left, true));
        local.OnKey(new(VirtualKeys.Left, false));
        Assert.True(local.Features.IsActive(local.CycleUnreachable));
        Assert.True(_keys.CycleUnreachableEnabled);

        // Operator can disable CycleUnreachable independently while staying in turret.
        local.Features.Toggle(local.CycleUnreachable);
        Assert.False(local.Features.IsActive(local.CycleUnreachable));
        Assert.False(_keys.CycleUnreachableEnabled);
        Assert.True(local.Features.IsActive(local.Track));

        // Second Left Arrow turns everything off cleanly.
        local.OnKey(new(VirtualKeys.Left, true));
        local.OnKey(new(VirtualKeys.Left, false));
        Assert.False(local.Features.IsActive(local.Track));
        Assert.False(local.Features.IsActive(local.CycleUnreachable));
        Assert.False(_keys.CycleUnreachableEnabled);
    }

    private sealed class Clock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
}
