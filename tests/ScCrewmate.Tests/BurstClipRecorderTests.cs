using System.Text.Json;
using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public sealed class BurstClipRecorderTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sc-burst-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { }
    }

    [Fact]
    public async Task SpoolsInMemoryDuringBurstAndFlushesRawVideoAndDetailLogOnCompletion()
    {
        var clock = new Clock();
        string runBase = Path.Combine(_tempDir, "turret-test");
        var recycled = 0;

        await using var recorder = new BurstClipRecorder(runBase, "hybrid (test)", clock: clock);

        // Idle frames before trigger produce no files and recycle immediately.
        var idlePixels = new int[4 * 2];
        Assert.Equal(0, recorder.TryRecordFrame(1, MakeSample(100), 4, 2, idlePixels, default, _ => Interlocked.Increment(ref recycled)));
        Assert.Equal(1, recycled);
        Assert.False(Directory.Exists(_tempDir));

        // Trigger a 10-second burst at t=1000 ms.
        clock.Milliseconds = 1_000;
        Assert.Equal(1, recorder.Trigger());
        Assert.True(recorder.IsActive);
        Assert.Equal(TimeSpan.FromSeconds(10), recorder.Remaining);

        // Record 3 frames across the 10-second window: while active, NOTHING is written to disk yet (spooled in memory).
        for (int i = 0; i < 3; i++)
        {
            clock.Milliseconds = 1_000 + i * 1_000;
            var px = new int[4 * 2];
            Array.Fill(px, unchecked((int)(0xFF_10_20_30 + i)));
            var extra = new BurstExtraInfo(GunnerActive: true, UnreachableCycleCount: i, RecentCycleReason: UnreachableReason.TraverseLimit, SettlingAfterCycle: i == 2);
            int clip = recorder.TryRecordFrame(10 + i, MakeSample(1_000 + i * 16), 4, 2, px, extra, _ => Interlocked.Increment(ref recycled));
            Assert.Equal(1, clip);
        }
        Assert.Equal(3, recorder.ActiveClipFrameCount);
        Assert.False(File.Exists($"{runBase}-clip-01.bgr"));
        Assert.False(File.Exists($"{runBase}-clip-01-detail.jsonl"));

        // Advance past 10 seconds -> detaches spooled clip and flushes to disk.
        clock.Milliseconds = 11_000;
        recorder.PollExpiration();
        await recorder.DisposeAsync();

        Assert.Equal(1, recorder.CompletedClips);
        Assert.Equal("clip-01", recorder.LastClipName);
        Assert.Equal(4, recycled); // 1 idle + 3 spooled frames all recycled after flush

        string rawPath = $"{runBase}-clip-01.bgr";
        string detailPath = $"{runBase}-clip-01-detail.jsonl";
        Assert.True(File.Exists(rawPath));
        Assert.True(File.Exists(detailPath));

        // Verify binary .bgr layout matches --record-raw ([int32 w][int32 h][int64 capturedAt][w*h int32]).
        using (var br = new BinaryReader(File.OpenRead(rawPath)))
        {
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(4, br.ReadInt32());
                Assert.Equal(2, br.ReadInt32());
                Assert.Equal(1_000 + i * 16, br.ReadInt64());
                for (int p = 0; p < 8; p++)
                    Assert.Equal(unchecked((int)(0xFF_10_20_30 + i)), br.ReadInt32());
            }
            Assert.Equal(br.BaseStream.Length, br.BaseStream.Position);
        }

        // Verify high-detail JSONL lines (meta + 3 frames + summary).
        var lines = await File.ReadAllLinesAsync(detailPath);
        Assert.Equal(5, lines.Length);
        using (var meta = JsonDocument.Parse(lines[0]))
        {
            Assert.True(meta.RootElement.GetProperty("meta").GetBoolean());
            Assert.Equal(1, meta.RootElement.GetProperty("clip").GetInt32());
            Assert.Equal(3, meta.RootElement.GetProperty("spooled_frames").GetInt32());
        }
        using (var f2 = JsonDocument.Parse(lines[3]))
        {
            Assert.Equal(3, f2.RootElement.GetProperty("clip_f").GetInt32());
            Assert.Equal(12, f2.RootElement.GetProperty("f").GetInt64());
            Assert.True(f2.RootElement.GetProperty("limit").GetBoolean());
            Assert.True(f2.RootElement.GetProperty("neural").GetBoolean());
            Assert.True(f2.RootElement.GetProperty("settling").GetBoolean());
            Assert.Equal("TraverseLimit", f2.RootElement.GetProperty("cycle_reason").GetString());
        }
        using (var summary = JsonDocument.Parse(lines[4]))
        {
            Assert.True(summary.RootElement.GetProperty("summary").GetBoolean());
            Assert.Equal(3, summary.RootElement.GetProperty("frames_written").GetInt32());
            Assert.Equal(3, summary.RootElement.GetProperty("raw_frames_written").GetInt32());
            Assert.Equal(0, summary.RootElement.GetProperty("frames_dropped").GetInt32());
        }
    }

    [Fact]
    public async Task RetriggeringDuringActiveBurstExtendsSameClipAndAfterExpiryStartsClipTwo()
    {
        var clock = new Clock();
        string runBase = Path.Combine(_tempDir, "turret-extend");
        await using var recorder = new BurstClipRecorder(runBase, clock: clock);

        clock.Milliseconds = 0;
        Assert.Equal(1, recorder.Trigger());
        recorder.TryRecordFrame(1, MakeSample(10), 2, 2, new int[4], default);

        // Press Right Arrow again at t=6s -> extends clip-01 through t=16s (does NOT split to clip-02).
        clock.Milliseconds = 6_000;
        Assert.Equal(1, recorder.Trigger());
        clock.Milliseconds = 12_000;
        Assert.True(recorder.IsActive);
        Assert.Equal(1, recorder.TryRecordFrame(2, MakeSample(20), 2, 2, new int[4], default));

        // After t=16s, triggering again starts clip-02 cleanly.
        clock.Milliseconds = 17_000;
        Assert.Equal(2, recorder.Trigger());
        Assert.Equal(2, recorder.TryRecordFrame(3, MakeSample(30), 2, 2, new int[4], default));

        await recorder.DisposeAsync();
        Assert.Equal(2, recorder.CompletedClips);
        Assert.True(File.Exists($"{runBase}-clip-01.bgr"));
        Assert.True(File.Exists($"{runBase}-clip-02.bgr"));
    }

    [Fact]
    public async Task EnforcesMaxSpooledFrameCapWithoutLosingTelemetryLogs()
    {
        var clock = new Clock();
        string runBase = Path.Combine(_tempDir, "turret-cap");
        int recycled = 0;
        await using var recorder = new BurstClipRecorder(runBase, clock: clock, maxSpooledFrames: 2);

        recorder.Trigger();
        for (int i = 0; i < 4; i++)
        {
            clock.Milliseconds = i * 100;
            recorder.TryRecordFrame(i, MakeSample(i + 1), 2, 2, new int[4], default, _ => Interlocked.Increment(ref recycled));
        }
        // Frames 2 and 3 exceeded the cap so their pixel buffers were recycled immediately.
        Assert.Equal(2, recycled);

        await recorder.DisposeAsync();
        Assert.Equal(4, recycled);

        var lines = await File.ReadAllLinesAsync($"{runBase}-clip-01-detail.jsonl");
        using var summary = JsonDocument.Parse(lines[^1]);
        Assert.Equal(4, summary.RootElement.GetProperty("frames_written").GetInt32());
        Assert.Equal(2, summary.RootElement.GetProperty("raw_frames_written").GetInt32());
        Assert.Equal(2, summary.RootElement.GetProperty("frames_dropped").GetInt32());
    }

    [Fact]
    public void RightArrowRequestsClipDumpOnlyWhenFocusedAndIgnoresKeyRepeats()
    {
        var stick = new FakeJoystick();
        bool focused = true;
        var gunner = new TurretGunner(stick, () => default, () => focused);
        var local = new LocalAgentControls(stick, gunner, () => focused);
        int requests = 0;
        local.ClipDumpRequested += () => requests++;

        // Focused press triggers once; held auto-repeat is ignored.
        local.OnKey(new(VirtualKeys.Right, true));
        local.OnKey(new(VirtualKeys.Right, true));
        local.OnKey(new(VirtualKeys.Right, false));
        Assert.Equal(1, requests);
        Assert.True(local.DumpClip.Enabled);

        // Unfocused press is ignored.
        focused = false;
        local.OnKey(new(VirtualKeys.Right, true));
        local.OnKey(new(VirtualKeys.Right, false));
        Assert.Equal(1, requests);

        // Re-focusing and pressing again triggers a second request (extends/starts new clip).
        focused = true;
        local.OnKey(new(VirtualKeys.Right, true));
        local.OnKey(new(VirtualKeys.Right, false));
        Assert.Equal(2, requests);
    }

    private static TurretSample MakeSample(long capturedAt) => new(
        new TurretSight(TargetCue.Brackets, 0.25, -0.5, AimRing.Idle)
        {
            CapturedAt = capturedAt,
            SightScale = 1.6,
            SightLimitReached = true,
            NeuralDetection = true,
            SelectedContactVisible = true,
            MarkerColor = TargetMarkerColor.Red,
            SightOffset = (12, 145),
            TargetOffset = (-30, 80),
            AimOffset = (-25, 76),
        },
        StickX: 0.35,
        StickY: -0.80,
        Firing: false)
    {
        Steering = SteeringState.Tracking,
    };

    private sealed class Clock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
}
