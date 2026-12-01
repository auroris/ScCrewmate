using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;

namespace StarCitizen.Crewmate.Core;

/// <summary>
/// Non-blocking background recorder for live turret diagnostics and YOLO training imagery.
/// Queues image writes without waiting for disk and reuses pixel buffers.
/// Captures tracking-loss pairs, acquisition transitions, idle/unseen search frames, periodic active combat frames,
/// large stick-jump frames, a per-frame diagnostic JSONL sidecar, and optional continuous raw .bgr video (--record-raw).
/// </summary>
public sealed class TrackingLossScreenshots : IAsyncDisposable
{
    private sealed record SavedFrame(long Number, int Width, int[] Pixels, string Label);
    private sealed record RawFrame(int Width, int Height, long CapturedAt, int[] Pixels);

    private const double IdleSampleMs = 500.0;
    private const double UnseenSampleMs = 500.0;
    private const double CombatSampleMs = 1000.0;
    private const double JumpStickThreshold = 0.25;
    private const int MaxPooledBuffers = 32;

    private readonly Func<int[]?, (int Width, int[] Pixels)> _takeFrame;
    private readonly Action<string, int, int[]> _savePng;
    private readonly string _directory;
    private readonly string _diagPath;
    private readonly string? _rawPath;
    // Wait mode makes TryWrite return false on saturation. The capture thread only uses TryWrite.
    private readonly Channel<SavedFrame> _pngQueue = Channel.CreateBounded<SavedFrame>(
        new BoundedChannelOptions(24) { FullMode = BoundedChannelFullMode.Wait, SingleWriter = true, SingleReader = false });
    private readonly Channel<RawFrame>? _rawQueue;
    private readonly ConcurrentBag<int[]> _pool = [];
    private readonly Task[] _pngWorkers;
    private readonly Task _rawWorker;
    private readonly BurstClipRecorder _burst;
    private readonly StreamWriter? _diagWriter;

    private SavedFrame? _lastTracked;
    private TurretSample _previousSample;
    private bool _everSawSight;
    private long _lastIdleShotAt;
    private long _lastUnseenShotAt;
    private long _lastCombatShotAt;
    private long _diagWritten;
    private long _droppedPngs, _droppedRawFrames;

    public TrackingLossScreenshots(string directory, Func<int[]?, (int Width, int[] Pixels)> takeFrame,
        Action<string, int, int[]> savePng, string? detectorSummary = null, bool recordRaw = false)
    {
        _takeFrame = takeFrame;
        _savePng = savePng;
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
                new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.Wait, SingleWriter = true, SingleReader = true });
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

    public void Record(long? number, TurretSample sample, BurstExtraInfo burstExtra)
    {
        // No pixels arrived. Keep the last observed frame until another image or an explicit capture stop.
        var sight = sample.Sight;
        if (sight.CapturedAt is not { } now) return;

        bool tracked = number.HasValue && sight.Cue != TargetCue.None;
        string? label = number.HasValue ? SelectScreenshot(sample, now) : null;
        if (_lastTracked is { } previous)
        {
            _lastTracked = null;
            if (number.HasValue && !tracked) TryEnqueuePng(previous);
            else ReturnBuffer(previous.Pixels);
        }

        bool needPngPixels = tracked || label is not null;
        bool burstActive = _burst.IsActive;
        int clip = 0;
        if (needPngPixels || burstActive || _rawQueue is not null)
        {
            var (width, pixels) = _takeFrame(RentBuffer());
            if (width > 0 && pixels.Length >= width)
            {
                // The last consumer takes the original. Only simultaneous consumers need copies.
                if (_rawQueue is not null)
                {
                    var raw = needPngPixels || burstActive ? CloneBuffer(pixels) : pixels;
                    if (!_rawQueue.Writer.TryWrite(new RawFrame(width, pixels.Length / width, now, raw)))
                    {
                        _droppedRawFrames++;
                        ReturnBuffer(raw);
                    }
                }
                if (burstActive)
                {
                    var burst = needPngPixels ? CloneBuffer(pixels) : pixels;
                    clip = _burst.TryRecordFrame(number, sample, width, pixels.Length / width, burst, burstExtra, ReturnBuffer);
                }
                if (number is { } index)
                {
                    if (tracked) _lastTracked = new SavedFrame(index, width, pixels, "tracked");
                    if (label is not null)
                    {
                        var png = tracked ? CloneBuffer(pixels) : pixels;
                        if (!TryEnqueuePng(new SavedFrame(index, width, png, label))) label = null;
                    }
                }
            }
            else
            {
                ReturnBuffer(pixels);
                label = null;
                if (burstActive) clip = _burst.TryRecordFrame(number, sample, 0, 0, null, burstExtra);
            }
        }

        _previousSample = sample;
        if (number is { } frame) WriteDiagLine(frame, sample, label, clip);
    }

    private string? SelectScreenshot(TurretSample sample, long now)
    {
        var sight = sample.Sight;
        if (sight.Ring != AimRing.Unseen) _everSawSight = true;
        if (sight.Cue != TargetCue.None)
        {
            bool periodic = ElapsedMs(_lastCombatShotAt, now) >= CombatSampleMs;
            if (periodic) _lastCombatShotAt = now;
            if (_lastTracked is null) return "acquired";
            if (sight.Cue is TargetCue.Brackets or TargetCue.LockReticle &&
                _previousSample.Sight.Cue is TargetCue.Brackets or TargetCue.LockReticle &&
                (Math.Abs(sample.StickX - _previousSample.StickX) > JumpStickThreshold ||
                 Math.Abs(sample.StickY - _previousSample.StickY) > JumpStickThreshold))
                return "jump";
            return periodic ? "combat" : null;
        }
        if (_lastTracked is not null) return "lost";
        if (sight.Ring == AimRing.Idle && ElapsedMs(_lastIdleShotAt, now) >= IdleSampleMs)
        {
            _lastIdleShotAt = now;
            return "idle";
        }
        if (sight.Ring == AimRing.Unseen && _everSawSight && ElapsedMs(_lastUnseenShotAt, now) >= UnseenSampleMs)
        {
            _lastUnseenShotAt = now;
            return "unseen";
        }
        return null;
    }

    public void ResetTracking()
    {
        ReturnBuffer(_lastTracked?.Pixels);
        _lastTracked = null;
    }

    private void WriteDiagLine(long frame, TurretSample sample, string? savedLabel, int clipNum)
    {
        if (_diagWriter is null) return;
        try
        {
            var s = sample.Sight;
            string? shotFile = savedLabel is not null ? $"frame-{frame:D6}-{savedLabel}.png" : null;
            _diagWriter.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{{\"f\":{frame},\"ring\":\"{s.Ring}\",\"cue\":\"{s.Cue}\",\"neural\":{(s.NeuralDetection ? "true" : "false")},\"limit\":{(s.SightLimitReached ? "true" : "false")},\"scale\":{s.SightScale:F1},\"sx\":{JsonInt(s.SightOffset?.X)},\"sy\":{JsonInt(s.SightOffset?.Y)},\"tx\":{JsonInt(s.TargetOffset?.X)},\"ty\":{JsonInt(s.TargetOffset?.Y)},\"ux\":{sample.StickX:F4},\"uy\":{sample.StickY:F4},\"fire\":{(sample.Firing ? "true" : "false")},\"steer\":\"{sample.Steering}\",\"clip\":{(clipNum > 0 ? clipNum.ToString(CultureInfo.InvariantCulture) : "null")},\"dropped_pngs\":{_droppedPngs},\"dropped_raw_frames\":{_droppedRawFrames},\"shot\":{(shotFile is null ? "null" : $"\"{shotFile}\"")}}}"));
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

    private bool TryEnqueuePng(SavedFrame frame)
    {
        if (_pngQueue.Writer.TryWrite(frame)) return true;
        _droppedPngs++;
        ReturnBuffer(frame.Pixels);
        return false;
    }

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

    private async Task WritePngsAsync()
    {
        await foreach (var frame in _pngQueue.Reader.ReadAllAsync())
        {
            try
            {
                Directory.CreateDirectory(_directory);
                var path = Path.Combine(_directory, $"frame-{frame.Number:D6}-{frame.Label}.png");
                _savePng(path, frame.Width, frame.Pixels);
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
            _rawQueue!.Writer.TryComplete();
            while (_rawQueue.Reader.TryRead(out var pending)) ReturnBuffer(pending.Pixels);
            Console.Error.WriteLine($"Cannot write raw capture {path}: {error.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        ResetTracking();
        _pngQueue.Writer.TryComplete();
        _rawQueue?.Writer.TryComplete();
        await Task.WhenAll(_pngWorkers).ConfigureAwait(false);
        await _rawWorker.ConfigureAwait(false);
        await _burst.DisposeAsync().ConfigureAwait(false);
        if (_diagWriter is not null)
        {
            try
            {
                await _diagWriter.FlushAsync().ConfigureAwait(false);
                _diagWriter.Dispose();
            }
            catch { }
        }
    }
}
