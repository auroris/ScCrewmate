using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

public sealed class TrackingLossScreenshotsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("sc-screenshots-").FullName;
    private readonly ConcurrentDictionary<string, int> _images = new();
    private int _pixel;
    private int _newBuffers;
    private string RunPath => Path.Combine(_directory, "run");

    private (int Width, int[] Pixels) TakeFrame(int[]? spare)
    {
        if (spare is null) _newBuffers++;
        var pixels = spare ?? new int[4];
        Array.Fill(pixels, _pixel);
        return (2, pixels);
    }

    private void Save(string path, int width, int[] pixels) => _images[Path.GetFileName(path)] = pixels[0];

    private void Frame(TrackingLossScreenshots recorder, int frame, int ms, TargetCue cue, double stick = 0)
    {
        _pixel = frame;
        var sight = new TurretSight(cue, 0, 0, AimRing.Idle) { CapturedAt = 1 + ms * Stopwatch.Frequency / 1000 };
        recorder.Record(frame, new TurretSample(sight, stick, 0, false), default);
    }

    private JsonElement[] Diagnostics() => File.ReadLines(RunPath + "-diag.jsonl").Skip(1)
        .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CaptureGapPreservesLossPairInEveryRecordingMode(bool raw, bool burst)
    {
        await using (var recorder = new TrackingLossScreenshots(RunPath, TakeFrame, Save, recordRaw: raw))
        {
            if (burst) recorder.TriggerBurst();
            Frame(recorder, 10147, 0, TargetCue.Brackets, -0.2186);
            recorder.Record(null, default, default);
            recorder.Record(null, default, default);
            Frame(recorder, 10148, 267, TargetCue.None);
            Frame(recorder, 10149, 333, TargetCue.None);
            Frame(recorder, 10150, 350, TargetCue.None);
        }

        Assert.Equal(10147, _images["frame-010147-tracked.png"]);
        Assert.Equal(10148, _images["frame-010148-lost.png"]);
        var rows = Diagnostics();
        Assert.Equal(["frame-010147-acquired.png", "frame-010148-lost.png", "frame-010149-idle.png", null],
            rows.Select(row => row.GetProperty("shot").GetString()));
        Assert.Equal(4, _images.Count);

        foreach (string suffix in new[] { "-raw.bgr", "-clip-01.bgr" })
        {
            bool expected = suffix == "-raw.bgr" ? raw : burst;
            Assert.Equal(expected, File.Exists(RunPath + suffix));
            if (!expected) continue;
            using var reader = new BinaryReader(File.OpenRead(RunPath + suffix));
            foreach (int frame in new[] { 10147, 10148, 10149, 10150 })
            {
                Assert.Equal(2, reader.ReadInt32());
                Assert.Equal(2, reader.ReadInt32());
                reader.ReadInt64();
                for (int i = 0; i < 4; i++) Assert.Equal(frame, reader.ReadInt32());
            }
            Assert.Equal(reader.BaseStream.Length, reader.BaseStream.Position);
        }
    }

    [Fact]
    public async Task GapBetweenTrackedFramesPreservesContinuityAndStoppingClearsIt()
    {
        await using (var recorder = new TrackingLossScreenshots(RunPath, TakeFrame, Save))
        {
            Frame(recorder, 1, 0, TargetCue.Brackets);
            recorder.Record(null, default, default);
            Frame(recorder, 2, 35, TargetCue.Brackets);
            Frame(recorder, 3, 50, TargetCue.Brackets, 0.5);
            Frame(recorder, 4, 1100, TargetCue.Brackets, 0.5);
            recorder.ResetTracking();
            Frame(recorder, 5, 1150, TargetCue.None);
        }
        Assert.Equal(["frame-000001-acquired.png", null, "frame-000003-jump.png", "frame-000004-combat.png",
            "frame-000005-idle.png"], Diagnostics().Select(row => row.GetProperty("shot").GetString()));
        Assert.Equal(4, _images.Count);
    }

    [Fact]
    public async Task FullQueuesRecycleRejectedFramesAndLogOnlyAcceptedNames()
    {
        // Keep the producer on the writers' exclusive scheduler until both queues are full.
        var writers = new ConcurrentExclusiveSchedulerPair();
        var recorder = await Task.Factory.StartNew(() =>
        {
            var recording = new TrackingLossScreenshots(RunPath, TakeFrame, Save, recordRaw: true);
            for (int i = 1; i <= 80; i++) Frame(recording, i, i * 501, TargetCue.None);
            return recording;
        }, CancellationToken.None, TaskCreationOptions.None, writers.ExclusiveScheduler);
        await recorder.DisposeAsync();
        writers.Complete();
        await writers.Completion;

        var rows = Diagnostics();
        var accepted = rows.Select(row => row.GetProperty("shot").GetString()).OfType<string>().ToArray();
        Assert.InRange(accepted.Length, 24, 26); // 24 queued plus up to two claimed by readers
        Assert.Equal(80 - accepted.Length, rows[^1].GetProperty("dropped_pngs").GetInt32());
        Assert.Equal(accepted.Order(), _images.Keys.Order());
        int rawFrames = 80 - rows[^1].GetProperty("dropped_raw_frames").GetInt32();
        Assert.InRange(rawFrames, 16, 17);
        Assert.Equal(rawFrames * (16 + 4 * sizeof(int)), new FileInfo(RunPath + "-raw.bgr").Length);
        Assert.InRange(_newBuffers, 1, 27);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
