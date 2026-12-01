using System.Diagnostics;
using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

public class TargetTrackFilterTests
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private long AtMs(double ms) => _start + (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);

    [Fact]
    public void RejectsSingleFrameSpuriousDetectionOnColdStartAndConfirmsPersistentTarget()
    {
        var filter = new TargetTrackFilter();
        // Frame 0: sudden single-frame flash -> held as tentative, NOT emitted.
        var flash = filter.Update([new TargetCandidate(400, 300, TargetCue.DirectionArrow, 0.95, TargetMarkerColor.Red)], AtMs(0));
        Assert.False(flash.IsConfirmed);
        Assert.Null(flash.Selected);
        Assert.True(flash.RejectedSpurious);

        // Frame 1: flash disappears, real target starts at (1100, 520).
        var firstReal = filter.Update([new TargetCandidate(1100, 520, TargetCue.DirectionArrow, 0.72, TargetMarkerColor.Red)], AtMs(33));
        Assert.False(firstReal.IsConfirmed);
        Assert.Null(firstReal.Selected);

        // Frame 2: real target continues nearby -> confirmed!
        var secondReal = filter.Update([new TargetCandidate(1104, 518, TargetCue.DirectionArrow, 0.75, TargetMarkerColor.Red)], AtMs(66));
        Assert.True(secondReal.IsConfirmed);
        Assert.Equal((1104d, 518d), (secondReal.Selected!.Value.X, secondReal.Selected.Value.Y));
    }

    [Fact]
    public void ARepeatedUpdateOfTheSameCaptureStartsFromThatCapturesTentatives()
    {
        var filter = new TargetTrackFilter();
        // Frame 0 seeds a tentative target.
        Assert.False(filter.Update([new TargetCandidate(1100, 520, TargetCue.Brackets, 0.72)], AtMs(0)).IsConfirmed);

        // Frame 1, first pass (a moving crop): it sees only an unrelated candidate, which replaces the seed.
        Assert.False(filter.Update([new TargetCandidate(300, 200, TargetCue.Brackets, 0.70)], AtMs(33)).IsConfirmed);

        // Frame 1, second pass (a full-screen sweep): the original target, still within confirmation range.
        // Starting from the first pass's seeds, which have no elapsed time, it could never confirm.
        var sweep = filter.Update([new TargetCandidate(1104, 522, TargetCue.Brackets, 0.70),
            new TargetCandidate(300, 200, TargetCue.Brackets, 0.70)], AtMs(33));
        Assert.True(sweep.IsConfirmed);
        Assert.Equal((1104d, 522d), (sweep.Selected!.Value.X, sweep.Selected.Value.Y));
    }

    [Fact]
    public void PrefersCandidateNearestPredictedLocalityOverHigherConfidenceDistantDistractor()
    {
        var filter = new TargetTrackFilter();
        filter.Update([new TargetCandidate(900, 500, TargetCue.Brackets, 0.85, TargetMarkerColor.Red, ImmediateConfirm: true)], AtMs(0));
        filter.Update([new TargetCandidate(912, 500, TargetCue.Brackets, 0.85, TargetMarkerColor.Red)], AtMs(33));
        filter.Update([new TargetCandidate(924, 500, TargetCue.Brackets, 0.85, TargetMarkerColor.Red)], AtMs(66));

        // Frame 3: real target is near predicted (936, 500) at 0.55 conf; spurious higher-conf distractor at (1400, 200) at 0.99 conf.
        var decision = filter.Update(
        [
            new TargetCandidate(1400, 200, TargetCue.Brackets, 0.99, TargetMarkerColor.Red),
            new TargetCandidate(938, 502, TargetCue.Brackets, 0.55, TargetMarkerColor.Red),
        ], AtMs(100));

        Assert.True(decision.IsConfirmed);
        Assert.Equal((938d, 502d), (decision.Selected!.Value.X, decision.Selected.Value.Y));
    }

    [Fact]
    public void TracksTargetVelocityToDefineExpandedLocalityAcrossBriefOcclusion()
    {
        var filter = new TargetTrackFilter();
        // Ship moving smoothly right at 600 px/s (20 px per 33.3 ms frame).
        for (int i = 0; i < 6; i++)
        {
            double x = 800 + i * 20;
            filter.Update([new TargetCandidate(x, 540, TargetCue.Brackets, 0.9, TargetMarkerColor.Red, ImmediateConfirm: i == 0)],
                AtMs(i * 33.333));
        }

        // Occluded for 100 ms (~3 frames): target moves ~60 px further right to ~960.
        var predicted = filter.PredictLocality(AtMs(5 * 33.333 + 100));
        Assert.NotNull(predicted);
        Assert.True(predicted.Value.PredictedX > 925, $"Expected predicted X > 925, got {predicted.Value.PredictedX:F1}");
        Assert.True(predicted.Value.Radius > 75, $"Expected expanded locality radius > 75 px, got {predicted.Value.Radius:F1}");

        // Target reappears at (960, 542) while an unrelated distractor sits back near the old static position (855, 540).
        var reacquired = filter.Update(
        [
            new TargetCandidate(855, 540, TargetCue.Brackets, 0.80, TargetMarkerColor.Red),
            new TargetCandidate(960, 542, TargetCue.Brackets, 0.70, TargetMarkerColor.Red),
        ], AtMs(5 * 33.333 + 100));

        Assert.True(reacquired.IsConfirmed);
        Assert.Equal((960d, 542d), (reacquired.Selected!.Value.X, reacquired.Selected.Value.Y));
    }

    [Fact]
    public void RejectsOneFrameJumpOutsideLocalityButAllowsTwoFrameTargetSwitch()
    {
        var filter = new TargetTrackFilter();
        filter.Update([new TargetCandidate(960, 540, TargetCue.Brackets, 0.9, TargetMarkerColor.Red, ImmediateConfirm: true)], AtMs(0));

        // Frame 1: single-frame spurious detection far away -> rejected, confirmed track stays intact.
        var jump = filter.Update([new TargetCandidate(1500, 300, TargetCue.Brackets, 0.95, TargetMarkerColor.Red)], AtMs(33));
        Assert.False(jump.IsConfirmed);
        Assert.True(jump.RejectedSpurious);

        // Frame 2: original ship returns -> immediately re-matched!
        var back = filter.Update([new TargetCandidate(965, 542, TargetCue.Brackets, 0.85, TargetMarkerColor.Red)], AtMs(66));
        Assert.True(back.IsConfirmed);
        Assert.Equal((965d, 542d), (back.Selected!.Value.X, back.Selected.Value.Y));

        // Frames 3-4: player genuinely switches targets to a ship at (400, 400) for two consecutive frames -> switches cleanly.
        var switch1 = filter.Update([new TargetCandidate(400, 400, TargetCue.Brackets, 0.9, TargetMarkerColor.Red)], AtMs(100));
        Assert.False(switch1.IsConfirmed);
        var switch2 = filter.Update([new TargetCandidate(404, 402, TargetCue.Brackets, 0.9, TargetMarkerColor.Red)], AtMs(133));
        Assert.True(switch2.IsConfirmed);
        Assert.Equal((404d, 402d), (switch2.Selected!.Value.X, switch2.Selected.Value.Y));
    }

    [Fact]
    public void AcceptsLowerConfidenceInsideExpectedLocalityWhileRejectingSameConfidenceOutside()
    {
        var filter = new TargetTrackFilter(acquireConfidence: 0.50, continueConfidence: 0.18);

        // Cold start: weak 0.22 candidate cannot acquire even across two consecutive frames.
        Assert.False(filter.Update([new TargetCandidate(500, 400, TargetCue.Brackets, 0.22, TargetMarkerColor.Red)], AtMs(0)).IsConfirmed);
        Assert.False(filter.Update([new TargetCandidate(502, 400, TargetCue.Brackets, 0.22, TargetMarkerColor.Red)], AtMs(33)).IsConfirmed);

        // Establish a real track at (960, 540).
        Assert.True(filter.Update([new TargetCandidate(960, 540, TargetCue.Brackets, 0.85, TargetMarkerColor.Red, ImmediateConfirm: true)], AtMs(66)).IsConfirmed);

        // Partially obscured ship drops to 0.22 confidence right inside expected locality -> accepted!
        var occluded = filter.Update([new TargetCandidate(968, 542, TargetCue.Brackets, 0.22, TargetMarkerColor.Red)], AtMs(100));
        Assert.True(occluded.IsConfirmed);
        Assert.Equal((968d, 542d), (occluded.Selected!.Value.X, occluded.Selected.Value.Y));

        // Same 0.22 confidence far away outside locality -> rejected!
        var distantWeak = filter.Update([new TargetCandidate(1500, 300, TargetCue.Brackets, 0.22, TargetMarkerColor.Red)], AtMs(133));
        Assert.False(distantWeak.IsConfirmed);
        Assert.Null(distantWeak.Selected);
    }

    [Fact]
    public void AuthoritativeImmediateConfirmSupersedesDriftedTrackWithoutSnappingBack()
    {
        var filter = new TargetTrackFilter();
        // Neural track drifted onto a red nameplate at (906, 640).
        filter.Update([new TargetCandidate(906, 640, TargetCue.Brackets, 0.72, TargetMarkerColor.Red)], AtMs(0));
        var drifted = filter.Update([new TargetCandidate(906, 640, TargetCue.Brackets, 0.72, TargetMarkerColor.Red)], AtMs(33));
        Assert.True(drifted.IsConfirmed);

        // Rule-based detector confirms the real ship box 105 px above at (914, 535) with ImmediateConfirm=true.
        var authoritative = filter.Update(
            [new TargetCandidate(914, 535, TargetCue.Brackets, 1.0, TargetMarkerColor.Red, ImmediateConfirm: true)],
            AtMs(66));
        Assert.True(authoritative.IsConfirmed);
        Assert.Equal((914d, 535d), (authoritative.Selected!.Value.X, authoritative.Selected.Value.Y));

        // Next frame: if neural only sees the old nameplate at (906, 640) again, locality stays at (914, 535) -> rejected!
        var snapBack = filter.Update(
            [new TargetCandidate(906, 640, TargetCue.Brackets, 0.75, TargetMarkerColor.Red)],
            AtMs(100));
        Assert.False(snapBack.IsConfirmed);
        Assert.True(snapBack.RejectedSpurious);
    }
}
