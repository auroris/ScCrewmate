using System.Diagnostics;
using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

public class TurretSolutionLogTests
{
    [Fact]
    public void RecordsEveryObservedEdgeAtCaptureTimeEvenWithFiringOff()
    {
        using var output = new StringWriter();
        var log = new TurretSolutionLog(output);
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        TurretSample Frame(int index, AimRing ring, TargetCue cue) => new(
            new TurretSight(cue, 0, 0, ring) { CapturedAt = start + index * step, PanelConfirmedBox = index == 0, TemporalBox = index == 1 },
            0.25, -0.125, false);
        Assert.Null(log.Record(default));
        Assert.Equal(1L, log.Record(Frame(0, AimRing.Idle, TargetCue.Brackets)));
        log.Record(Frame(1, AimRing.Green, TargetCue.Brackets));
        log.Record(Frame(2, AimRing.Green, TargetCue.Brackets));
        log.Record(Frame(3, AimRing.Green, TargetCue.None));
        log.Record(Frame(4, AimRing.Idle, TargetCue.Brackets));
        log.Record(Frame(5, AimRing.Green, TargetCue.Brackets));
        log.Record(Frame(6, AimRing.Idle, TargetCue.Brackets));

        var rows = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Skip(1).Select(line => line.Split(',')).ToArray();
        Assert.Equal(["initial_off", "gained", "", "", "lost", "gained", "lost"], rows.Select(r => r[5]));
        Assert.Equal(["initial_on", "", "", "lost", "gained", "", ""], rows.Select(r => r[7]));
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7"], rows.Select(r => r[0]));
        Assert.All(rows.Skip(1), r => Assert.Equal("50.000", r[3]));
        Assert.All(rows, r => Assert.Equal(["0.2500", "-0.1250", "False", "False", "Neutral", ""], r[15..21]));
        Assert.Equal(["True", "False", "False", "False", "False", "False", "False"], rows.Select(r => r[21]));
        Assert.Equal(["False", "True", "False", "False", "False", "False", "False"], rows.Select(r => Assert.Single(r[22..])));
        Assert.Equal(TimeSpan.FromMilliseconds(300), DateTimeOffset.Parse(rows[^1][2]) - DateTimeOffset.Parse(rows[0][2]));
    }

    [Fact]
    public void RecordsTheButtonReleaseOnASecondMissWithoutInventingACapturedFrame()
    {
        using var output = new StringWriter();
        var log = new TurretSolutionLog(output);
        var green = new TurretSight(TargetCue.Brackets, 0, 0, AimRing.Green) { CapturedAt = Stopwatch.GetTimestamp() };
        Assert.Equal(1L, log.Record(new(green, 0, 0, true)));
        Assert.Null(log.Record(new(default, 0, 0, true)));
        Assert.Null(log.Record(default));
        Assert.Null(log.Record(default));

        var rows = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Skip(1).Select(line => line.Split(',')).ToArray();
        Assert.Equal(["1", "", ""], rows.Select(r => r[0]));
        Assert.Equal(["Green", "Unseen", "Unseen"], rows.Select(r => r[4]));
        Assert.Equal(["initial_on", "gap", ""], rows.Select(r => r[5]));
        Assert.Equal(["True", "True", "False"], rows.Select(r => r[17]));
    }

    [Fact]
    public void ResumingAfterAnUnreadableRingOrMissingCaptureStartsANewObservation()
    {
        using var output = new StringWriter();
        var log = new TurretSolutionLog(output);
        TurretSample Frame(AimRing ring) => new(new TurretSight(ring == AimRing.Unseen ? TargetCue.None : TargetCue.Brackets, 0, 0, ring)
            { CapturedAt = Stopwatch.GetTimestamp() }, 0, 0, false);
        log.Record(Frame(AimRing.Green));
        log.Record(Frame(AimRing.Unseen));
        log.Record(Frame(AimRing.Green));
        Assert.Null(log.Record(default));
        Assert.Null(log.Record(default));
        Assert.Equal(4L, log.Record(Frame(AimRing.Idle)));

        var rows = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Skip(1).Select(line => line.Split(',')).ToArray();
        Assert.Equal(["initial_on", "gap", "initial_on", "gap", "initial_off"], rows.Select(r => r[5]));
        Assert.Equal(["initial_on", "lost", "gained", "gap", "initial_on"], rows.Select(r => r[7]));
        Assert.Equal("", rows[3][0]);
        Assert.Equal("", rows[4][3]);
    }
}
