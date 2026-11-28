using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public class AttentionTests
{
    private readonly FakeJoystick _joystick = new();
    private readonly FakeForeground _foreground = new();
    private readonly TurretGunner _gunner;
    private TurretSight _frame = new(TargetCue.Brackets, 0, 0, AimRing.Idle);

    public AttentionTests()
    {
        _gunner = new TurretGunner(_joystick, () => _frame, () => _foreground.Title == "Star Citizen");
        _gunner.SetModes(track: false, autoFire: false, attention: true);
        _gunner.Update();
    }

    [Fact]
    public void EngagingWaitsForAGreenRingAndStoppingReleasesImmediately()
    {
        Assert.Equal(AttentionResult.Engaged, _gunner.Attention());
        _gunner.Update();
        Assert.Empty(_joystick.Events);
        _frame = _frame with { Ring = AimRing.Green };
        _gunner.Update();
        Assert.True(_gunner.Status.Firing);

        Assert.Equal(AttentionResult.Stopped, _gunner.Attention());
        _gunner.Update();
        Assert.False(_gunner.Status.Firing);
        Assert.Equal(["button 1 down", "button 1 up"], _joystick.Events);
    }

    [Fact]
    public void IdleTurretWithoutATargetStaysIdle()
    {
        _frame = default;
        _gunner.Update();
        Assert.Equal(AttentionResult.NoTarget, _gunner.Attention());
        Assert.False(_gunner.Status.Firing);
        Assert.Empty(_joystick.Events);
    }

    [Fact]
    public void EngagingNeedsTheGameWindowButStoppingDoesNot()
    {
        _foreground.Title = "Untitled - Notepad";
        Assert.Equal(AttentionResult.GameNotFocused, _gunner.Attention());

        _foreground.Title = "Star Citizen";
        _gunner.Attention();
        _foreground.Title = "Untitled - Notepad";

        Assert.Equal(AttentionResult.Stopped, _gunner.Attention());
    }

    [Fact]
    public void LosingTheTargetEndsAButtonEngagement()
    {
        _gunner.Attention();
        _frame = _frame with { Ring = AimRing.Green };
        _gunner.Update();
        _frame = new TurretSight { CapturedAt = 1 };
        _gunner.Update();
        _frame = new(TargetCue.Brackets, 0, 0, AimRing.Green);
        _gunner.Update();
        Assert.Equal(["button 1 down", "button 1 up"], _joystick.Events);
        Assert.False(_gunner.Status.Firing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GreenHoldsThroughOneMissAndIdleReleasesImmediately(bool autoFire)
    {
        _gunner.SetModes(track: false, autoFire: autoFire, attention: !autoFire);
        if (!autoFire) Assert.Equal(AttentionResult.Engaged, _gunner.Attention());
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
        _gunner.SetModes(true, false, false);
        var green = _frame with { Ring = AimRing.Green, CapturedAt = 1 };
        _frame = green;
        _gunner.Update();
        _gunner.SetModes(true, true, false);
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
    public void AttentionCanReleaseAutomaticFireDuringTheMissedCapture()
    {
        _gunner.SetModes(false, true, true);
        _frame = _frame with { Ring = AimRing.Green };
        _gunner.Update();
        _frame = default;
        Assert.True(_gunner.Update().Firing);
        Assert.Equal(AttentionResult.Stopped, _gunner.Attention());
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
        gunner.SetModes(false, true, false);
        _frame = _frame with { Ring = AimRing.Green };
        Assert.True(gunner.Update().Firing);
        _frame = default;
        Assert.False(gunner.Update().Firing);
        Assert.Equal(["button 1 down", "button 1 up"], _joystick.Events);
    }

    [Fact]
    public void SwitchingOffStopsFiringAndIgnoresFurtherPresses()
    {
        _gunner.Attention();
        _frame = _frame with { Ring = AimRing.Green };
        _gunner.Update();
        _gunner.SetModes(false, false, false);
        Assert.False(_gunner.Status.Firing);
        Assert.Equal(["button 1 down", "button 1 up"], _joystick.Events);
        Assert.Equal(AttentionResult.Inactive, _gunner.Attention());
    }

    [Fact]
    public void TracksManualSelectionAndReleasesOnEveryLossOfSolution()
    {
        _gunner.SetModes(track: true, autoFire: true, attention: false);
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
    public void AttentionPausesAutomaticFireAndTrackingUntilResumed()
    {
        _gunner.SetModes(true, true, true);
        _frame = new(TargetCue.Brackets, 1, 0, AimRing.Green);
        _gunner.Update();
        Assert.Equal(AttentionResult.Stopped, _gunner.Attention());
        _gunner.Update();
        Assert.Equal(["X=1", "button 1 down", "button 1 up", "X=0"], _joystick.Events);
        Assert.Equal(AttentionResult.Engaged, _gunner.Attention());
        _frame = _frame with { Ring = AimRing.Idle };
        _gunner.Update();
        Assert.Equal("X=1", _joystick.Events[^1]);
        Assert.False(_gunner.Status.Firing);
    }

    [Fact]
    public void TrackingAndAutoFireCanBeSwitchedIndependently()
    {
        _frame = new(TargetCue.Brackets, 1, 0, AimRing.Green);
        _gunner.SetModes(true, false, false);
        _gunner.Update();
        Assert.Equal(["X=1"], _joystick.Events);
        _gunner.SetModes(false, true, false);
        Assert.Equal(["X=1", "X=0"], _joystick.Events);
        _gunner.Update();
        _gunner.SetModes(false, false, false);
        Assert.Equal(["X=1", "X=0", "button 1 down", "button 1 up"], _joystick.Events);
    }

    [Fact]
    public void ACenteredShipKeepsTheAppliedStickThroughAMarkerDropoutWhileTheRingIsGreen()
    {
        _gunner.SetModes(track: true, autoFire: true, attention: false);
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
