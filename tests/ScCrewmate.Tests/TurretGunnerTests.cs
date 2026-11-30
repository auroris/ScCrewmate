using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public class TurretGunnerTests
{
    private readonly FakeJoystick _joystick = new();
    private readonly FakeForeground _foreground = new();
    private readonly TurretGunner _gunner;
    private TurretSight _frame = new(TargetCue.Brackets, 0, 0, AimRing.Idle);

    public TurretGunnerTests()
    {
        _gunner = new TurretGunner(_joystick, () => _frame, () => _foreground.Title == "Star Citizen");
        _gunner.SetModes(track: false, autoFire: false);
        _gunner.Update();
    }

    [Fact]
    public void GreenHoldsThroughOneMissAndIdleReleasesImmediately()
    {
        _gunner.SetModes(track: false, autoFire: true);
        var green = _frame with { Ring = AimRing.Green, CapturedAt = 1 };
        _frame = green;
        Assert.True(_gunner.Update().Firing);
        _frame = default;
        var gap = _gunner.Update();
        Assert.True(gap.Firing);
        Assert.Equal(AimRing.Unseen, gap.Sight.Ring);
        _frame = green with { CapturedAt = 2 };
        Assert.True(_gunner.Update().Firing);
        _frame = default;
        Assert.True(_gunner.Update().Firing);
        _frame = green with { Ring = AimRing.Idle, CapturedAt = 3 };
        Assert.False(_gunner.Update().Firing);
        Assert.Equal(["button 1 down", "button 1 up"], _joystick.Events);
    }

    [Fact]
    public void TwoMissesReleaseAndAMissingCaptureCannotStartFiring()
    {
        _gunner.SetModes(true, false);
        var green = _frame with { Ring = AimRing.Green, CapturedAt = 1 };
        _frame = green;
        _gunner.Update();
        _gunner.SetModes(true, true);
        _frame = default;
        Assert.False(_gunner.Update().Firing);
        _frame = green with { CapturedAt = 2 };
        Assert.True(_gunner.Update().Firing);
        _frame = default;
        Assert.True(_gunner.Update().Firing);
        Assert.False(_gunner.Update().Firing);
        Assert.False(_gunner.Update().Firing);
        Assert.Equal(["button 1 down", "button 1 up"], _joystick.Events);
    }

    [Fact]
    public void LosingFocusDuringCaptureReleasesOnTheFirstMiss()
    {
        bool focused = true;
        var gunner = new TurretGunner(_joystick, () =>
        {
            if (_frame == default) focused = false;
            return _frame;
        }, () => focused);
        gunner.SetModes(false, true);
        _frame = _frame with { Ring = AimRing.Green };
        Assert.True(gunner.Update().Firing);
        _frame = default;
        Assert.False(gunner.Update().Firing);
        Assert.Equal(["button 1 down", "button 1 up"], _joystick.Events);
    }

    [Fact]
    public void SwitchingOffStopsFiringImmediately()
    {
        _gunner.SetModes(false, true);
        _frame = _frame with { Ring = AimRing.Green };
        _gunner.Update();
        _gunner.SetModes(false, false);
        Assert.False(_gunner.Status.Firing);
        Assert.Equal(["button 1 down", "button 1 up"], _joystick.Events);
    }

    [Fact]
    public void ReadFailureReleasesEverythingAndRethrows()
    {
        bool fail = false;
        var gunner = new TurretGunner(_joystick, () => fail ? throw new InvalidOperationException("boom") : _frame,
            () => true);
        gunner.SetModes(true, true);
        _frame = new(TargetCue.Brackets, 1, 0, AimRing.Green);
        gunner.Update();
        fail = true;
        Assert.Throws<InvalidOperationException>(() => gunner.Update());
        Assert.Equal(["X=1", "button 1 down", "button 1 up", "X=0"], _joystick.Events);
        Assert.False(gunner.Status.Firing);

        fail = false;
        gunner.Update();
        Assert.True(gunner.Status.Firing);
        Assert.Equal(["X=1", "button 1 down"], _joystick.Events.TakeLast(2));
    }

    [Fact]
    public void TracksManualSelectionAndReleasesOnEveryLossOfSolution()
    {
        _gunner.SetModes(track: true, autoFire: true);
        _frame = new(TargetCue.DirectionArrow, 1, -1, AimRing.Idle);
        _gunner.Update();
        Assert.Equal(["X=1", "Y=1"], _joystick.Events);
        _frame = new(TargetCue.Brackets, 0, 0, AimRing.Green);
        _gunner.Update();
        _gunner.Update();
        _frame = _frame with { Ring = AimRing.Idle };
        _gunner.Update();
        _frame = new(TargetCue.Brackets, -1, 1, AimRing.Green);
        _gunner.Update();
        _foreground.Title = "Desktop";
        _gunner.Update();
        Assert.Equal(["X=1", "Y=1", "X=0", "Y=0", "button 1 down", "button 1 up",
            "X=-1", "Y=-1", "button 1 down", "button 1 up", "X=0", "Y=0"], _joystick.Events);
    }

    [Fact]
    public void TrackingAndAutoFireCanBeSwitchedIndependently()
    {
        _frame = new(TargetCue.Brackets, 1, 0, AimRing.Green);
        _gunner.SetModes(true, false);
        _gunner.Update();
        Assert.Equal(["X=1"], _joystick.Events);
        _gunner.SetModes(false, true);
        Assert.Equal(["X=1", "X=0"], _joystick.Events);
        _gunner.Update();
        _gunner.SetModes(false, false);
        Assert.Equal(["X=1", "X=0", "button 1 down", "button 1 up"], _joystick.Events);
    }

    [Fact]
    public void ACenteredShipKeepsTheAppliedStickThroughAMarkerDropoutWhileTheRingIsGreen()
    {
        _gunner.SetModes(track: true, autoFire: true);
        _frame = new(TargetCue.Brackets, 0.25, -0.125, AimRing.Green);
        var approach = _gunner.Update();
        Assert.True(approach.Firing);

        _frame = _frame with { X = 0.1, Y = 0, TargetCentered = true };
        var centered = _gunner.Update();
        Assert.Equal((approach.StickX, approach.StickY), (centered.StickX, centered.StickY));

        _frame = new(TargetCue.Predicted, 0, 0, AimRing.Green);
        for (int i = 0; i < 3; i++)
        {
            var covered = _gunner.Update();
            Assert.Equal((0.25, 0.125), (covered.StickX, covered.StickY));
            Assert.True(covered.Firing);
        }
        _frame = new(TargetCue.None, 0, 0, AimRing.Idle);
        var cleared = _gunner.Update();
        Assert.Equal((0d, 0d), (cleared.StickX, cleared.StickY));
        Assert.False(cleared.Firing);
        _frame = _frame with { Ring = AimRing.Green };
        var untracked = _gunner.Update();
        Assert.Equal((0d, 0d), (untracked.StickX, untracked.StickY));
        Assert.True(untracked.Firing);
    }

    [Fact]
    public void MatchesTheLiveClientsPaddedWindowCaption()
    {
        Assert.True(WindowMatcher.Parse("Star Citizen").Matches("Star Citizen "));
        Assert.False(WindowMatcher.Parse("Star Citizen").Matches("Star Citizen Launcher "));
    }
}
