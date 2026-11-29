using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScCrewmate.Core;
using ScCrewmate.Windows;

namespace ScCrewmate.Agent;

/// <summary>
/// Non-blocking background recorder for live turret diagnostics and YOLO training imagery.
/// Uses DropWrite bounded channels + buffer pooling so disk/PNG encoding NEVER stalls the 60 Hz turret control loop.
/// Captures tracking-loss pairs, acquisition transitions, idle/unseen search frames, periodic active combat frames,
/// large stick-jump frames, a per-frame diagnostic JSONL sidecar, and optional continuous raw .bgr video (--record-raw).
/// </summary>
internal sealed class TrackingLossScreenshots : IAsyncDisposable
{
    private sealed record SavedFrame(long Number, int Width, int[] Pixels, string Label);
    private sealed record RawFrame(int Width, int Height, long CapturedAt, int[] Pixels);

    private const double IdleSampleMs = 500.0;
    private const double UnseenSampleMs = 500.0;
    private const double CombatSampleMs = 1000.0;
    private const double JumpStickThreshold = 0.25;
    private const int MaxPooledBuffers = 32;

    private readonly string _directory;
    private readonly string _diagPath;
    private readonly string? _rawPath;
    private readonly Channel<SavedFrame> _pngQueue = Channel.CreateBounded<SavedFrame>(
        new BoundedChannelOptions(24) { FullMode = BoundedChannelFullMode.DropWrite, SingleWriter = true, SingleReader = false });
    private readonly Channel<RawFrame>? _rawQueue;
    private readonly ConcurrentBag<int[]> _pool = [];
    private readonly Task[] _pngWorkers;
    private readonly Task _rawWorker;
    private readonly BurstClipRecorder _burst;
    private readonly StreamWriter? _diagWriter;

    private SavedFrame? _lastTracked;
    private TargetCue _previousCue;
    private double _lastStickX, _lastStickY;
    private bool _hasLastStick;
    private bool _everSawSight;
    private long _lastIdleShotAt;
    private long _lastUnseenShotAt;
    private long _lastCombatShotAt;
    private long _diagWritten;
    private long _droppedPngs;

    public TrackingLossScreenshots(string directory, string? detectorSummary = null, bool recordRaw = false)
    {
        _directory = directory;
        _diagPath = directory + "-diag.jsonl";
        _rawPath = recordRaw ? directory + "-raw.bgr" : null;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_diagPath) ?? directory);
            _diagWriter = File.CreateText(_diagPath);
            _diagWriter.WriteLine(JsonSerializer.Serialize(new
            {
                meta = true,
                started_utc = DateTimeOffset.UtcNow,
                detector = detectorSummary ?? "unknown",
                record_raw = recordRaw,
            }));
            _diagWriter.Flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Cannot open diagnostic log {_diagPath}: {error.Message}");
            _diagWriter = null;
        }

        // Two parallel PNG encoder workers keep up with bursts of 1080p frames with zero loop blocking.
        _pngWorkers = [WritePngsAsync(), WritePngsAsync()];
        if (_rawPath is not null)
        {
            _rawQueue = Channel.CreateBounded<RawFrame>(
                new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropWrite, SingleWriter = true, SingleReader = true });
            _rawWorker = WriteRawAsync(_rawPath);
        }
        else
        {
            _rawWorker = Task.CompletedTask;
        }
        _burst = new BurstClipRecorder(directory, detectorSummary);
    }

    public bool IsBurstActive => _burst.IsActive;
    public int ActiveBurstClip => _burst.ActiveClipNumber;
    public bool IsBurstSaving => _burst.IsSaving;
    public int SavingBurstClip => _burst.SavingClipNumber;
    public TimeSpan BurstRemaining => _burst.Remaining;
    public int CompletedBurstClips => _burst.CompletedClips;
    public string? LastBurstClipName => _burst.LastClipName;

    public int TriggerBurst(TimeSpan? duration = null) => _burst.Trigger(duration);
    public void StopBurst() => _burst.StopCurrent();
    public void PollBurstExpiration() => _burst.PollExpiration();

    public ValueTask RecordAsync(long? number, TurretSample sample, TurretCapture capture, BurstExtraInfo burstExtra = default)
    {
        bool burstActive = _burst.IsActive;
        if (!burstActive) _burst.PollExpiration();

        if (number is not { } index)
        {
            if (burstActive && sample.Sight.CapturedAt.HasValue)
            {
                var (w, px) = capture.TakeFrame(RentBuffer());
                if (w > 0 && px.Length >= w)
                    _burst.TryRecordFrame(null, sample, w, px.Length / w, px, burstExtra, ReturnBuffer);
                else
                {
                    ReturnBuffer(px);
                    _burst.TryRecordFrame(null, sample, 0, 0, null, burstExtra);
                }
            }
            RecycleFrame(ref _lastTracked);
            _previousCue = TargetCue.None;
            _hasLastStick = false;
            return ValueTask.CompletedTask;
        }

        var sight = sample.Sight;
        long now = sight.CapturedAt ?? Stopwatch.GetTimestamp();
        if (sight.Ring != AimRing.Unseen) _everSawSight = true;

        // Continuous raw .bgr capture (--record-raw) and/or on-demand 10s Right-Arrow burst clip.
        if ((_rawQueue is not null || burstActive) && sight.CapturedAt is { } rawTime)
        {
            var (w, px) = capture.TakeFrame(RentBuffer());
            if (w > 0 && px.Length >= w)
            {
                int h = px.Length / w;
                if (_rawQueue is not null)
                {
                    var rawClone = CloneBuffer(px);
                    if (!_rawQueue.Writer.TryWrite(new RawFrame(w, h, rawTime, rawClone)))
                        ReturnBuffer(rawClone);
                }
                int clipNum = 0;
                if (burstActive)
                {
                    var burstClone = CloneBuffer(px);
                    clipNum = _burst.TryRecordFrame(index, sample, w, h, burstClone, burstExtra, ReturnBuffer);
                }
                // Reuse px directly in PNG heuristics (which always owns or returns px).
                RecordPngTriggers(index, sample, now, px, w, out var savedLabel);
                WriteDiagLine(index, sample, savedLabel, clipNum);
                return ValueTask.CompletedTask;
            }
            ReturnBuffer(px);
            if (burstActive)
                _burst.TryRecordFrame(index, sample, 0, 0, null, burstExtra);
        }

        string? label = DecideAndCapturePng(index, sample, capture, now);
        WriteDiagLine(index, sample, label, 0);
        return ValueTask.CompletedTask;
    }

    private string? DecideAndCapturePng(long index, TurretSample sample, TurretCapture capture, long now)
    {
        var sight = sample.Sight;
        var cue = sight.Cue;
        string? savedLabel = null;

        bool jumpEvent = _hasLastStick &&
            cue is TargetCue.Brackets or TargetCue.LockReticle &&
            _previousCue is TargetCue.Brackets or TargetCue.LockReticle &&
            (Math.Abs(sample.StickX - _lastStickX) > JumpStickThreshold ||
             Math.Abs(sample.StickY - _lastStickY) > JumpStickThreshold);

        if (cue != TargetCue.None)
        {
            bool acquired = _previousCue == TargetCue.None;
            bool periodicCombat = ElapsedMs(_lastCombatShotAt, now) >= CombatSampleMs;

            var (width, pixels) = capture.TakeFrame(RecycleAndGetBuffer(ref _lastTracked));
            if (width > 0 && pixels.Length >= width)
            {
                _lastTracked = new(index, width, pixels, "tracked");

                if (jumpEvent || acquired || periodicCombat)
                {
                    savedLabel = jumpEvent ? "jump" : acquired ? "acquired" : "combat";
                    if (periodicCombat) _lastCombatShotAt = now;
                    EnqueueClone(index, width, pixels, savedLabel);
                }
            }
            else
            {
                ReturnBuffer(pixels);
            }
        }
        else if (_lastTracked is { } before)
        {
            // Tracking loss pair: save both the last tracked frame and this lost frame!
            _lastTracked = null;
            EnqueueOwned(before);
            var (width, pixels) = capture.TakeFrame(RentBuffer());
            if (width > 0 && pixels.Length >= width)
            {
                savedLabel = "lost";
                EnqueueOwned(new SavedFrame(index, width, pixels, "lost"));
            }
            else
            {
                ReturnBuffer(pixels);
            }
        }
        else if (sight.Ring == AimRing.Idle && ElapsedMs(_lastIdleShotAt, now) >= IdleSampleMs)
        {
            // Acquisition struggle sample: see what is on screen while waiting for a target.
            _lastIdleShotAt = now;
            var (width, pixels) = capture.TakeFrame(RentBuffer());
            if (width > 0 && pixels.Length >= width)
            {
                savedLabel = "idle";
                EnqueueOwned(new SavedFrame(index, width, pixels, "idle"));
            }
            else
            {
                ReturnBuffer(pixels);
            }
        }
        else if (sight.Ring == AimRing.Unseen && _everSawSight && ElapsedMs(_lastUnseenShotAt, now) >= UnseenSampleMs)
        {
            // Sight dropout sample (only after we've seen the turret sight so menus don't spam disk).
            _lastUnseenShotAt = now;
            var (width, pixels) = capture.TakeFrame(RentBuffer());
            if (width > 0 && pixels.Length >= width)
            {
                savedLabel = "unseen";
                EnqueueOwned(new SavedFrame(index, width, pixels, "unseen"));
            }
            else
            {
                ReturnBuffer(pixels);
            }
        }

        _previousCue = cue;
        _lastStickX = sample.StickX;
        _lastStickY = sample.StickY;
        _hasLastStick = true;
        return savedLabel;
    }

    private void RecordPngTriggers(long index, TurretSample sample, long now, int[] pixels, int width, out string? savedLabel)
    {
        var sight = sample.Sight;
        var cue = sight.Cue;
        savedLabel = null;
        bool jumpEvent = _hasLastStick &&
            cue is TargetCue.Brackets or TargetCue.LockReticle &&
            _previousCue is TargetCue.Brackets or TargetCue.LockReticle &&
            (Math.Abs(sample.StickX - _lastStickX) > JumpStickThreshold ||
             Math.Abs(sample.StickY - _lastStickY) > JumpStickThreshold);

        if (cue != TargetCue.None)
        {
            bool acquired = _previousCue == TargetCue.None;
            bool periodicCombat = ElapsedMs(_lastCombatShotAt, now) >= CombatSampleMs;
            RecycleFrame(ref _lastTracked);
            _lastTracked = new(index, width, pixels, "tracked");
            if (jumpEvent || acquired || periodicCombat)
            {
                savedLabel = jumpEvent ? "jump" : acquired ? "acquired" : "combat";
                if (periodicCombat) _lastCombatShotAt = now;
                EnqueueClone(index, width, pixels, savedLabel);
            }
        }
        else if (_lastTracked is { } before)
        {
            _lastTracked = null;
            EnqueueOwned(before);
            savedLabel = "lost";
            EnqueueOwned(new SavedFrame(index, width, pixels, "lost"));
        }
        else if (sight.Ring == AimRing.Idle && ElapsedMs(_lastIdleShotAt, now) >= IdleSampleMs)
        {
            _lastIdleShotAt = now;
            savedLabel = "idle";
            EnqueueOwned(new SavedFrame(index, width, pixels, "idle"));
        }
        else if (sight.Ring == AimRing.Unseen && _everSawSight && ElapsedMs(_lastUnseenShotAt, now) >= UnseenSampleMs)
        {
            _lastUnseenShotAt = now;
            savedLabel = "unseen";
            EnqueueOwned(new SavedFrame(index, width, pixels, "unseen"));
        }
        else
        {
            ReturnBuffer(pixels);
        }

        _previousCue = cue;
        _lastStickX = sample.StickX;
        _lastStickY = sample.StickY;
        _hasLastStick = true;
    }

    private void WriteDiagLine(long frame, TurretSample sample, string? savedLabel, int clipNum)
    {
        if (_diagWriter is null) return;
        try
        {
            var s = sample.Sight;
            string? shotFile = savedLabel is not null ? $"frame-{frame:D6}-{savedLabel}.png" : null;
            _diagWriter.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{{\"f\":{frame},\"ring\":\"{s.Ring}\",\"cue\":\"{s.Cue}\",\"neural\":{(s.NeuralDetection ? "true" : "false")},\"limit\":{(s.SightLimitReached ? "true" : "false")},\"scale\":{s.SightScale:F1},\"sx\":{JsonInt(s.SightOffset?.X)},\"sy\":{JsonInt(s.SightOffset?.Y)},\"tx\":{JsonInt(s.TargetOffset?.X)},\"ty\":{JsonInt(s.TargetOffset?.Y)},\"ux\":{sample.StickX:F4},\"uy\":{sample.StickY:F4},\"fire\":{(sample.Firing ? "true" : "false")},\"steer\":\"{sample.Steering}\",\"clip\":{(clipNum > 0 ? clipNum.ToString(CultureInfo.InvariantCulture) : "null")},\"shot\":{(shotFile is null ? "null" : $"\"{shotFile}\"")}}}"));
            if (++_diagWritten % 30 == 0 || shotFile is not null) _diagWriter.Flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Cannot write diagnostic log {_diagPath}: {error.Message}");
        }
    }

    private static string JsonInt(int? value) => value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : "null";

    private static double ElapsedMs(long earlier, long now) =>
        earlier == 0 || now < earlier ? double.MaxValue : Stopwatch.GetElapsedTime(earlier, now).TotalMilliseconds;

    private void EnqueueOwned(SavedFrame frame)
    {
        if (!_pngQueue.Writer.TryWrite(frame))
        {
            Interlocked.Increment(ref _droppedPngs);
            ReturnBuffer(frame.Pixels);
        }
    }

    private void EnqueueClone(long index, int width, int[] source, string label) =>
        EnqueueOwned(new SavedFrame(index, width, CloneBuffer(source), label));

    private int[] CloneBuffer(int[] source)
    {
        var copy = RentBuffer(source.Length);
        if (copy is null || copy.Length != source.Length) copy = new int[source.Length];
        Array.Copy(source, copy, source.Length);
        return copy;
    }

    private int[]? RentBuffer(int expectedLength = 0)
    {
        while (_pool.TryTake(out var buf))
        {
            if (expectedLength == 0 || buf.Length == expectedLength) return buf;
        }
        return null;
    }

    private void ReturnBuffer(int[]? pixels)
    {
        if (pixels is not null && pixels.Length > 0 && _pool.Count < MaxPooledBuffers)
            _pool.Add(pixels);
    }

    private void RecycleFrame(ref SavedFrame? frame)
    {
        if (frame is not null)
        {
            ReturnBuffer(frame.Pixels);
            frame = null;
        }
    }

    private int[]? RecycleAndGetBuffer(ref SavedFrame? frame)
    {
        if (frame is null) return RentBuffer();
        var px = frame.Pixels;
        frame = null;
        return px;
    }

    private async Task WritePngsAsync()
    {
        await foreach (var frame in _pngQueue.Reader.ReadAllAsync())
        {
            try
            {
                Directory.CreateDirectory(_directory);
                Save(frame);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Cannot save {frame.Label} screenshot at frame {frame.Number} in {_directory}: {error.Message}");
            }
            finally
            {
                ReturnBuffer(frame.Pixels);
            }
        }
    }

    private async Task WriteRawAsync(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? _directory);
            await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 1 << 20, useAsync: false);
            using var writer = new BinaryWriter(stream);
            await foreach (var frame in _rawQueue!.Reader.ReadAllAsync())
            {
                try
                {
                    writer.Write(frame.Width);
                    writer.Write(frame.Height);
                    writer.Write(frame.CapturedAt);
                    stream.Write(MemoryMarshal.AsBytes(frame.Pixels.AsSpan()));
                }
                finally
                {
                    ReturnBuffer(frame.Pixels);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Cannot write raw capture {path}: {error.Message}");
        }
    }

    private void Save(SavedFrame frame)
    {
        int height = frame.Pixels.Length / frame.Width;
        var bitmap = BitmapSource.Create(frame.Width, height, 96, 96, PixelFormats.Bgr32,
            null, frame.Pixels, frame.Width * sizeof(int));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var path = Path.Combine(_directory, $"frame-{frame.Number:D6}-{frame.Label}.png");
        var temporary = path + ".tmp";
        try
        {
            using (var file = File.Create(temporary)) encoder.Save(file);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public async ValueTask DisposeAsync()
    {
        RecycleFrame(ref _lastTracked);
        _pngQueue.Writer.TryComplete();
        _rawQueue?.Writer.TryComplete();
        await Task.WhenAll(_pngWorkers);
        await _rawWorker;
        await _burst.DisposeAsync();
        if (_diagWriter is not null)
        {
            try
            {
                await _diagWriter.FlushAsync();
                _diagWriter.Dispose();
            }
            catch { }
        }
    }
}
