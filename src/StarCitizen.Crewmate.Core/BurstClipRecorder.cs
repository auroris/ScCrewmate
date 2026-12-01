using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;

namespace StarCitizen.Crewmate.Core;

public readonly record struct BurstExtraInfo(
    bool GunnerActive,
    int UnreachableCycleCount,
    UnreachableReason RecentCycleReason,
    bool SettlingAfterCycle);

/// <summary>
/// On-demand 10-second burst recorder triggered by the operator (Right Arrow).
/// Spools raw Bgr32 frames and high-detail per-frame diagnostics into memory during the burst
/// (zero disk I/O contention during combat), then flushes sequentially to disk on a background worker
/// as <c>-clip-XX.bgr</c> (identical layout to <c>--record-raw</c>) and <c>-clip-XX-detail.jsonl</c>.
/// </summary>
public sealed class BurstClipRecorder : IAsyncDisposable
{
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(10);
    public const int DefaultMaxSpooledFrames = 720; // ~12 s @ 60 fps (~5.9 GB cap at 1080p Bgr32)

    private readonly record struct SpooledFrame(
        long? RunFrame,
        TurretSample Sample,
        BurstExtraInfo Extra,
        DateTimeOffset Utc,
        double ElapsedMs,
        double? GapMs,
        int Width,
        int Height,
        int[]? Pixels,
        Action<int[]>? Recycle);

    private sealed record SpooledClip(
        int ClipNumber,
        DateTimeOffset StartedUtc,
        List<SpooledFrame> Frames,
        int DroppedRawFrames);

    private readonly string _runBasePath;
    private readonly string _detectorSummary;
    private readonly TimeSpan _defaultDuration;
    private readonly int _maxSpooledFrames;
    private readonly TimeProvider _clock;
    private readonly Lock _stateLock = new();
    private readonly Channel<SpooledClip> _flushQueue = Channel.CreateUnbounded<SpooledClip>(
        new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });
    private readonly Task _flushWorker;

    private int _clipSequence;
    private int _activeClip;
    private DateTimeOffset _clipStartedUtc;
    private TimeSpan _clipStartedAt;
    private TimeSpan _burstUntil;
    private long? _lastCapturedAt;
    private List<SpooledFrame>? _spooledFrames;
    private int _droppedRawFrames;
    private int _savingClipNumber;
    private int _completedClips;
    private string? _lastClipName;
    private bool _disposed;

    public BurstClipRecorder(
        string runBasePath,
        string? detectorSummary = null,
        TimeSpan? defaultDuration = null,
        TimeProvider? clock = null,
        int maxSpooledFrames = DefaultMaxSpooledFrames)
    {
        _runBasePath = runBasePath;
        _detectorSummary = detectorSummary ?? "unknown";
        _defaultDuration = defaultDuration ?? DefaultDuration;
        _maxSpooledFrames = Math.Max(1, maxSpooledFrames);
        _clock = clock ?? TimeProvider.System;
        _flushWorker = Task.Run(FlushLoopAsync);
    }

    public bool IsActive
    {
        get
        {
            lock (_stateLock)
                return !_disposed && _activeClip > 0 && _clock.GetElapsedTime(0) < _burstUntil;
        }
    }

    public int ActiveClipNumber
    {
        get
        {
            lock (_stateLock)
                return !_disposed && _activeClip > 0 && _clock.GetElapsedTime(0) < _burstUntil ? _activeClip : 0;
        }
    }

    public bool IsSaving => Volatile.Read(ref _savingClipNumber) > 0;
    public int SavingClipNumber => Volatile.Read(ref _savingClipNumber);
    public int CompletedClips => Volatile.Read(ref _completedClips);
    public string? LastClipName => Volatile.Read(ref _lastClipName);

    public TimeSpan Remaining
    {
        get
        {
            lock (_stateLock)
            {
                if (_disposed || _activeClip <= 0) return TimeSpan.Zero;
                var rem = _burstUntil - _clock.GetElapsedTime(0);
                return rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
            }
        }
    }

    public int ActiveClipFrameCount
    {
        get
        {
            lock (_stateLock) return _spooledFrames?.Count ?? 0;
        }
    }

    /// <summary>
    /// Starts a new 10-second in-memory burst clip, or extends the active clip to 10 seconds from now.
    /// Safe to call from any thread (including the global keyboard hook thread).
    /// </summary>
    public int Trigger(TimeSpan? duration = null)
    {
        var length = duration ?? _defaultDuration;
        SpooledClip? toFlush = null;
        int clip;
        lock (_stateLock)
        {
            if (_disposed) return 0;
            var now = _clock.GetElapsedTime(0);
            if (_activeClip > 0 && now < _burstUntil)
            {
                _burstUntil = now + length;
                return _activeClip;
            }
            if (_activeClip > 0)
                toFlush = DetachActiveClipLocked();

            clip = StartNewClipLocked(now, length);
        }
        if (toFlush is not null)
            _flushQueue.Writer.TryWrite(toFlush);
        return clip;
    }

    /// <summary>Ends the active burst immediately and flushes its spooled frames to disk.</summary>
    public void StopCurrent()
    {
        SpooledClip? toFlush = null;
        lock (_stateLock)
        {
            if (_activeClip > 0)
                toFlush = DetachActiveClipLocked();
        }
        if (toFlush is not null)
            _flushQueue.Writer.TryWrite(toFlush);
    }

    /// <summary>
    /// Spools one frame + detailed diagnostic record into memory while a burst is active.
    /// Always invokes <paramref name="recyclePixels"/> if the buffer is not retained.
    /// Returns the active clip number if recorded, or 0 if idle/expired.
    /// </summary>
    public int TryRecordFrame(
        long? runFrame,
        TurretSample sample,
        int width,
        int height,
        int[]? ownedPixels,
        BurstExtraInfo extra,
        Action<int[]>? recyclePixels = null)
    {
        SpooledClip? toFlush = null;
        int clip = 0;

        lock (_stateLock)
        {
            if (_disposed || _activeClip <= 0)
            {
                if (ownedPixels is not null) recyclePixels?.Invoke(ownedPixels);
                return 0;
            }

            var now = _clock.GetElapsedTime(0);
            if (now >= _burstUntil)
            {
                toFlush = DetachActiveClipLocked();
                if (ownedPixels is not null) recyclePixels?.Invoke(ownedPixels);
            }
            else
            {
                clip = _activeClip;
                double elapsedMs = (now - _clipStartedAt).TotalMilliseconds;
                double? gapMs = null;
                if (sample.Sight.CapturedAt is { } capAt)
                {
                    if (_lastCapturedAt is { } prev && capAt > prev)
                        gapMs = Stopwatch.GetElapsedTime(prev, capAt).TotalMilliseconds;
                    _lastCapturedAt = capAt;
                }

                // Enforce the RAM spool cap: keep logging full JSONL telemetry even if raw pixels exceed the cap.
                int[]? storedPixels = ownedPixels;
                int storedWidth = width;
                int storedHeight = height;
                if (storedPixels is not null && _spooledFrames!.Count >= _maxSpooledFrames)
                {
                    recyclePixels?.Invoke(storedPixels);
                    storedPixels = null;
                    storedWidth = 0;
                    storedHeight = 0;
                    _droppedRawFrames++;
                }

                _spooledFrames!.Add(new SpooledFrame(
                    RunFrame: runFrame,
                    Sample: sample,
                    Extra: extra,
                    Utc: _clock.GetUtcNow(),
                    ElapsedMs: elapsedMs,
                    GapMs: gapMs,
                    Width: storedWidth,
                    Height: storedHeight,
                    Pixels: storedPixels,
                    Recycle: storedPixels is not null ? recyclePixels : null));
            }
        }

        if (toFlush is not null)
            _flushQueue.Writer.TryWrite(toFlush);
        return clip;
    }

    /// <summary>Advances expiration when no new frame arrived so finished clips flush to disk promptly.</summary>
    public void PollExpiration()
    {
        SpooledClip? toFlush = null;
        lock (_stateLock)
        {
            if (_activeClip > 0 && _clock.GetElapsedTime(0) >= _burstUntil)
                toFlush = DetachActiveClipLocked();
        }
        if (toFlush is not null)
            _flushQueue.Writer.TryWrite(toFlush);
    }

    private int StartNewClipLocked(TimeSpan now, TimeSpan length)
    {
        int clip = ++_clipSequence;
        _activeClip = clip;
        _clipStartedAt = now;
        _clipStartedUtc = _clock.GetUtcNow();
        _burstUntil = now + length;
        _lastCapturedAt = null;
        _spooledFrames = new List<SpooledFrame>(Math.Min(_maxSpooledFrames, 640));
        _droppedRawFrames = 0;
        return clip;
    }

    private SpooledClip? DetachActiveClipLocked()
    {
        int clip = _activeClip;
        var frames = _spooledFrames;
        int dropped = _droppedRawFrames;
        var startedUtc = _clipStartedUtc;

        _activeClip = 0;
        _burstUntil = TimeSpan.Zero;
        _spooledFrames = null;
        _droppedRawFrames = 0;
        _lastCapturedAt = null;

        if (clip <= 0 || frames is null || frames.Count == 0)
            return null;
        return new SpooledClip(clip, startedUtc, frames, dropped);
    }

    private async Task FlushLoopAsync()
    {
        await foreach (var clip in _flushQueue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            Volatile.Write(ref _savingClipNumber, clip.ClipNumber);
            try
            {
                WriteSpooledClip(clip);
                Volatile.Write(ref _lastClipName, $"clip-{clip.ClipNumber:D2}");
                Interlocked.Increment(ref _completedClips);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Burst clip #{clip.ClipNumber:D2} write error: {error.Message}");
            }
            finally
            {
                foreach (var frame in clip.Frames)
                {
                    if (frame.Pixels is not null)
                        frame.Recycle?.Invoke(frame.Pixels);
                }
                clip.Frames.Clear();
                Volatile.Write(ref _savingClipNumber, 0);
            }
        }
    }

    private void WriteSpooledClip(SpooledClip clip)
    {
        string rawPath = $"{_runBasePath}-clip-{clip.ClipNumber:D2}.bgr";
        string detailPath = $"{_runBasePath}-clip-{clip.ClipNumber:D2}-detail.jsonl";
        Directory.CreateDirectory(Path.GetDirectoryName(rawPath) ?? ".");

        using var rawStream = new FileStream(rawPath, FileMode.Create, FileAccess.Write, FileShare.Read,
            bufferSize: 4 << 20, useAsync: false);
        using var rawWriter = new BinaryWriter(rawStream);
        using var detailWriter = File.CreateText(detailPath);

        detailWriter.WriteLine(JsonSerializer.Serialize(new
        {
            meta = true,
            clip = clip.ClipNumber,
            started_utc = clip.StartedUtc,
            default_duration_sec = _defaultDuration.TotalSeconds,
            detector = _detectorSummary,
            raw_file = Path.GetFileName(rawPath),
            spooled_frames = clip.Frames.Count,
        }));

        int framesWritten = 0;
        int rawFramesWritten = 0;
        double lastElapsedMs = 0;

        foreach (var item in clip.Frames)
        {
            framesWritten++;
            lastElapsedMs = item.ElapsedMs;
            bool hasRaw = item.Pixels is not null && item.Width > 0 && item.Height > 0 &&
                          item.Pixels.Length >= item.Width * item.Height;
            if (hasRaw)
            {
                rawWriter.Write(item.Width);
                rawWriter.Write(item.Height);
                rawWriter.Write(item.Sample.Sight.CapturedAt ?? 0L);
                rawStream.Write(MemoryMarshal.AsBytes(item.Pixels.AsSpan(0, item.Width * item.Height)));
                rawFramesWritten++;
            }

            var s = item.Sample.Sight;
            var e = item.Extra;
            detailWriter.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{{\"clip\":{clip.ClipNumber},\"clip_f\":{framesWritten},\"f\":{JsonLong(item.RunFrame)},\"t_ms\":{item.ElapsedMs:F2},\"utc\":\"{item.Utc:O}\",\"captured_at\":{JsonLong(s.CapturedAt)},\"gap_ms\":{JsonDouble(item.GapMs)},\"has_raw\":{JsonBool(hasRaw)},\"ring\":\"{s.Ring}\",\"cue\":\"{s.Cue}\",\"neural\":{JsonBool(s.NeuralDetection)},\"limit\":{JsonBool(s.SightLimitReached)},\"contact_panel\":{JsonBool(s.SelectedContactVisible)},\"centered\":{JsonBool(s.TargetCentered)},\"matched_prev\":{JsonBool(s.MatchedPreviousBox)},\"temporal\":{JsonBool(s.TemporalBox)},\"panel_confirmed\":{JsonBool(s.PanelConfirmedBox)},\"color\":{JsonString(s.MarkerColor?.ToString())},\"scale\":{s.SightScale:F2},\"sx\":{JsonInt(s.SightOffset?.X)},\"sy\":{JsonInt(s.SightOffset?.Y)},\"tx\":{JsonInt(s.TargetOffset?.X)},\"ty\":{JsonInt(s.TargetOffset?.Y)},\"ax\":{JsonInt(s.AimOffset?.X)},\"ay\":{JsonInt(s.AimOffset?.Y)},\"sight_x\":{s.X:F4},\"sight_y\":{s.Y:F4},\"ux\":{item.Sample.StickX:F4},\"uy\":{item.Sample.StickY:F4},\"fire\":{JsonBool(item.Sample.Firing)},\"steer\":\"{item.Sample.Steering}\",\"gunner_active\":{JsonBool(e.GunnerActive)},\"cycle_count\":{e.UnreachableCycleCount},\"cycle_reason\":\"{e.RecentCycleReason}\",\"settling\":{JsonBool(e.SettlingAfterCycle)}}}"));
        }

        detailWriter.WriteLine(JsonSerializer.Serialize(new
        {
            summary = true,
            clip = clip.ClipNumber,
            frames_written = framesWritten,
            raw_frames_written = rawFramesWritten,
            frames_dropped = clip.DroppedRawFrames,
            duration_ms = Math.Round(lastElapsedMs, 1),
        }));
        detailWriter.Flush();
        rawWriter.Flush();
    }

    public async ValueTask DisposeAsync()
    {
        SpooledClip? toFlush = null;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_activeClip > 0)
                toFlush = DetachActiveClipLocked();
        }
        if (toFlush is not null)
            _flushQueue.Writer.TryWrite(toFlush);
        _flushQueue.Writer.TryComplete();
        await _flushWorker.ConfigureAwait(false);
    }

    private static string JsonBool(bool value) => value ? "true" : "false";
    private static string JsonInt(int? value) => value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : "null";
    private static string JsonLong(long? value) => value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : "null";
    private static string JsonDouble(double? value) => value.HasValue ? value.Value.ToString("F2", CultureInfo.InvariantCulture) : "null";
    private static string JsonString(string? value) => value is null ? "null" : $"\"{value}\"";
}
