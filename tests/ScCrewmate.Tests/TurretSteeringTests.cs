using System.Diagnostics;
using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public class TurretSteeringTests
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private TurretSight _sight;
    private bool _focused = true;

    private TurretGunner Start(TrackingMode mode)
    {
        var gunner = new TurretGunner(new FakeJoystick(), () => _sight, () => _focused, mode);
        gunner.SetModes(track: true, autoFire: false, attention: false);
        return gunner;
    }

    private TurretSample Frame(TurretGunner gunner, int ms, TargetCue cue, AimRing ring, double x = 0)
    {
        _sight = new TurretSight(cue, x, -x / 2, ring) { CapturedAt = _start + ms * Stopwatch.Frequency / 1000 };
        return gunner.Update();
    }

    [Fact]
    public void ProductionHoldsThroughGreenAndItsGraceThenDecaysFromTheAppliedTurn()
    {
        var gunner = Start(TrackingMode.Production);
        Frame(gunner, 0, TargetCue.Brackets, AimRing.Green, 0.5);
        Assert.Equal(SteeringState.HoldingTurn, Frame(gunner, 50, TargetCue.None, AimRing.Green).Steering);
        Assert.Equal(0.5, Frame(gunner, 800, TargetCue.None, AimRing.Green).StickX);
        Assert.Equal(SteeringState.HoldingTurn, Frame(gunner, 850, TargetCue.None, AimRing.Idle).Steering);
        var grace = Frame(gunner, 999, TargetCue.None, AimRing.Idle);
        Assert.Equal((0.5, 0.25, false), (grace.StickX, grace.StickY, grace.Firing));
        var halfway = Frame(gunner, 1100, TargetCue.None, AimRing.Idle);
        Assert.Equal((SteeringState.Decaying, 0.25, 0.125), (halfway.Steering, halfway.StickX, halfway.StickY));
        var stopped = Frame(gunner, 1200, TargetCue.None, AimRing.Idle);
        Assert.Equal((SteeringState.Neutral, 0d, 0d), (stopped.Steering, stopped.StickX, stopped.StickY));
    }

    [Fact]
    public void ProductionDecaysImmediatelyWithoutRecentGreenAndYieldsToANewPositionOrFocusLoss()
    {
        var gunner = Start(TrackingMode.Production);
        Frame(gunner, 0, TargetCue.Brackets, AimRing.Green, 0.5);
        Frame(gunner, 20, TargetCue.Brackets, AimRing.Idle, 0.5);
        Assert.Equal(SteeringState.Decaying, Frame(gunner, 500, TargetCue.None, AimRing.Idle).Steering);
        Assert.Equal(0.25, Frame(gunner, 600, TargetCue.None, AimRing.Idle).StickX);
        var found = Frame(gunner, 630, TargetCue.Brackets, AimRing.Green, -0.4);
        Assert.Equal((SteeringState.Tracking, -0.4), (found.Steering, found.StickX));
        Assert.Equal(SteeringState.HoldingTurn, Frame(gunner, 660, TargetCue.None, AimRing.Green).Steering);
        _focused = false;
        var stopped = gunner.Update();
        Assert.Equal((SteeringState.Neutral, 0d, 0d), (stopped.Steering, stopped.StickX, stopped.StickY));
        _focused = true;
        Assert.Equal(0, Frame(gunner, 710, TargetCue.None, AimRing.Green).StickX);
    }

    [Fact]
    public void ProductionReleasesFireOnTheFirstIdleFrameEvenWhileHoldingTheTurn()
    {
        var gunner = Start(TrackingMode.Production);
        gunner.SetModes(track: true, autoFire: true, attention: false);
        Assert.True(Frame(gunner, 0, TargetCue.Brackets, AimRing.Green, 0.5).Firing);
        Assert.True(Frame(gunner, 50, TargetCue.None, AimRing.Green).Firing);
        var faded = Frame(gunner, 100, TargetCue.None, AimRing.Idle);
        Assert.Equal((SteeringState.HoldingTurn, false), (faded.Steering, faded.Firing));
        gunner.SetModes(false, false, false);
        var stopped = gunner.Update();
        Assert.Equal((SteeringState.Neutral, 0d, 0d), (stopped.Steering, stopped.StickX, stopped.StickY));
    }

    [Fact]
    public void HudReadFailureReleasesAllTurretOutputsUntilAFreshReading()
    {
        var stick = new FakeJoystick();
        bool fail = false;
        var gunner = new TurretGunner(stick, () => fail ? throw new InvalidOperationException("capture failed") : _sight,
            () => true);
        gunner.SetModes(track: true, autoFire: true, attention: false);
        Frame(gunner, 0, TargetCue.DirectionArrow, AimRing.Green, 0.5);
        fail = true;
        for (int i = 0; i < 3; i++)
            Assert.Throws<InvalidOperationException>(() => gunner.Update());

        Assert.Equal(["X=0.5", "Y=0.25", "button 1 down", "button 1 up", "X=0", "Y=0"], stick.Events);
        Assert.Equal((TargetCue.None, false, false), gunner.Status);
        fail = false;
        _sight = default;
        var miss = gunner.Update();
        Assert.Equal((0d, 0d, false), (miss.StickX, miss.StickY, miss.Firing));
        Assert.True(Frame(gunner, 100, TargetCue.DirectionArrow, AimRing.Green, 0.5).Firing);
    }

    [Fact]
    public void DebugCentersOnTheFirstMissingPositionCueEvenWithGreen()
    {
        var gunner = Start(TrackingMode.Debug);
        Frame(gunner, 0, TargetCue.Brackets, AimRing.Green, 0.5);
        var plate = Frame(gunner, 50, TargetCue.Predicted, AimRing.Green);
        Assert.Equal((SteeringState.Tracking, 0.5), (plate.Steering, plate.StickX));
        var missing = Frame(gunner, 100, TargetCue.None, AimRing.Green);
        Assert.Equal((SteeringState.Neutral, 0d, 0d, false), (missing.Steering, missing.StickX, missing.StickY, missing.Firing));
    }
}
