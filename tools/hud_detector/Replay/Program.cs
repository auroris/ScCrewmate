using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StarCitizen.Crewmate.Core;
using StarCitizen.Crewmate.Windows;

static int Usage()
{
    Console.Error.WriteLine("Usage: HudReplay <archive> <input.jsonl> <output.jsonl> [--detector hybrid|rules|yolo] [--model <path>] [--corners]");
    return 2;
}

if (args.Length < 3) return Usage();
bool includeCorners = false;
HudDetectionMode? requestedMode = null;
string? modelPath = null;
for (int i = 3; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--corners":
            includeCorners = true;
            break;
        case "--detector" when i + 1 < args.Length:
            requestedMode = args[++i] switch
            {
                "hybrid" => HudDetectionMode.Hybrid,
                "rules" => HudDetectionMode.RulesOnly,
                "yolo" => HudDetectionMode.YoloOnly,
                _ => null,
            };
            if (!requestedMode.HasValue) return Usage();
            break;
        case "--model" when i + 1 < args.Length:
            modelPath = args[++i];
            break;
        default:
            return Usage();
    }
}

var mode = requestedMode ?? (includeCorners ? HudDetectionMode.RulesOnly : HudDetectionMode.Hybrid);
if (mode != HudDetectionMode.RulesOnly)
{
    modelPath ??= OnnxYoloHudDetector.FindDefaultModelPath();
    if (!File.Exists(modelPath))
    {
        Console.Error.WriteLine($"Missing YOLO model ({modelPath ?? OnnxYoloHudDetector.DefaultModelFileName}). Supply --model <path> or use --detector rules.");
        return 1;
    }
}
else if (modelPath is not null) return Usage();

using var detector = modelPath is null ? null : new OnnxYoloHudDetector(modelPath);
string detectorMode = mode.ToString();
Console.Error.WriteLine(detector is null ? detectorMode : $"{detectorMode} | {detector.ModelPath} | {detector.ProviderName}");
const int width = 1920, height = 1080;
var pixels = new int[width * height];
var verifier = new ShipTargetBox();
const int side = 288;
var crop = new int[side * side];
TurretHud? hud = null;
string? previousRun = null;
TargetMarkerColor? previousColor = null;
long previousTime = 0;
int previousFrame = 0;
MotionSample? previousBox = null, lastBox = null;
using var output = File.CreateText(args[2]);
foreach (var line in File.ReadLines(args[1]))
{
    var request = JsonSerializer.Deserialize<Request>(line)!;
    string path = Path.Combine(args[0], request.Path);
    var color = Enum.Parse<TargetMarkerColor>(request.Color, ignoreCase: true);
    bool recording = Path.GetExtension(path) == ".bgr";
    string run = recording ? path : Path.GetDirectoryName(path)!;
    long time;
    using (var stream = File.OpenRead(path))
    {
        if (recording)
        {
            stream.Position = (request.Frame - 1L) * (16 + pixels.Length * 4);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            if (reader.ReadInt32() != width || reader.ReadInt32() != height) throw new InvalidDataException(path);
            time = reader.ReadInt64();
            stream.ReadExactly(MemoryMarshal.AsBytes(pixels.AsSpan()));
        }
        else
        {
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            if (frame.PixelWidth != width || frame.PixelHeight != height) throw new InvalidDataException(path);
            BitmapSource source = frame.Format == PixelFormats.Bgra32 || frame.Format == PixelFormats.Bgr32
                ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            source.CopyPixels(pixels, width * sizeof(int), 0);
            time = (long)Math.Round(request.ElapsedMs * Stopwatch.Frequency / 1000.0);
        }
    }
    bool adjacent = previousRun == run && previousColor == color && request.Frame == previousFrame + 1 &&
        time > previousTime && Stopwatch.GetElapsedTime(previousTime, time).TotalMilliseconds <= 150;
    if (!adjacent) hud = new TurretHud(color, detector, mode);
    (previousRun, previousColor, previousFrame, previousTime) = (run, color, request.Frame, time);
    var sight = hud!.Read(pixels, width, height, time);
    var point = hud.MeasuredPoint(sight, width, height);
    // Verify the model's proposed center against the original selected-color glyphs at native resolution.
    var anchor = includeCorners && sight.Cue == TargetCue.Brackets && point.HasValue
        ? point.Value : (X: request.ModelX, Y: request.ModelY);
    int left = Math.Clamp(anchor.X - side / 2, 0, width - side);
    int top = Math.Clamp(anchor.Y - side / 2, 0, height - side);
    for (int y = 0; y < side; y++) pixels.AsSpan((y + top) * width + left, side).CopyTo(crop.AsSpan(y * side));
    var box = verifier.Find(crop, side, side, color) ?? verifier.FindUnnamed(crop, side, side, color);
    if (includeCorners)
    {
        if (!adjacent || sight.Ring == AimRing.Unseen) (previousBox, lastBox) = (null, null);
        var modelCorners = verifier.ReplayCorners(crop, side, left, top, color);
        MotionCrop? projected = null;
        if (sight.Cue == TargetCue.Brackets && point is { } measured)
        {
            (previousBox, lastBox) = (lastBox, new(measured.X, measured.Y, time));
        }
        else if (previousBox is { } older && lastBox is { } last &&
            Stopwatch.GetElapsedTime(last.Tick, time).TotalMilliseconds <= 150 &&
            Stopwatch.GetElapsedTime(older.Tick, last.Tick).TotalMilliseconds <= 150)
        {
            double ratio = (time - last.Tick) / (double)(last.Tick - older.Tick);
            int x = (int)Math.Round(last.X + (last.X - older.X) * ratio);
            int y = (int)Math.Round(last.Y + (last.Y - older.Y) * ratio);
            if (x >= 0 && x < width && y >= 0 && y < height)
            {
                int x0 = Math.Clamp(x - side / 2, 0, width - side);
                int y0 = Math.Clamp(y - side / 2, 0, height - side);
                for (int i = 0; i < side; i++) pixels.AsSpan((i + y0) * width + x0, side).CopyTo(crop.AsSpan(i * side));
                verifier.Find(crop, side, side, color);
                projected = new(x, y, verifier.ReplayCorners(crop, side, x0, y0, color));
            }
        }
        output.WriteLine(JsonSerializer.Serialize(new
        {
            request.Path, request.Frame, request.Color, Detector = detectorMode, sight.NeuralDetection, Adjacent = adjacent,
            TimeMs = time * (1000.0 / Stopwatch.Frequency), Ring = sight.Ring.ToString(),
            Cue = sight.Cue.ToString(), X = point?.X, Y = point?.Y, AnchorX = anchor.X, AnchorY = anchor.Y,
            Corners = modelCorners, Projected = projected
        }));
        continue;
    }
    output.WriteLine(JsonSerializer.Serialize(new
    {
        request.Path, request.Frame, request.Color, Detector = detectorMode, sight.NeuralDetection, Adjacent = adjacent, Ring = sight.Ring.ToString(),
        Scale = sight.Ring == AimRing.Unseen ? (double?)null : hud.ReplayScale,
        Cue = sight.Cue.ToString(), X = point?.X, Y = point?.Y,
        BoxX = left + box?.X, BoxY = top + box?.Y, sight.TemporalBox
    }));
}
return 0;

internal sealed record Request(string Path, int Frame, string Color, double ElapsedMs, int ModelX, int ModelY);
internal sealed record MotionSample(int X, int Y, long Tick);
internal sealed record MotionCrop(int X, int Y, List<int[]> Corners);

namespace StarCitizen.Crewmate.Core
{
    internal sealed partial class ShipTargetBox
    {
        internal List<int[]> ReplayCorners(int[] pixels, int side, int left, int top, TargetMarkerColor color)
        {
            List<int[]> result = [];
            foreach (var mark in _corners)
                if (!mark.Faint && HasCornerStrokes(pixels, side, side, mark, color, tracked: true))
                    result.Add([left + mark.X, top + mark.Y]);
            return result;
        }
    }

    public sealed partial class TurretHud
    {
        internal double ReplayScale => _sightScale;
        internal (int X, int Y)? MeasuredPoint(TurretSight sight, int width, int height)
        {
            if (sight.Cue == TargetCue.DirectionArrow && _lastMarker is { } arrow)
            {
                var p = new Viewport(width, height, _sightScale).ToFrame(arrow.Position);
                return (p.X, p.Y);
            }
            if (sight.Cue is TargetCue.Brackets or TargetCue.LockReticle && sight.TargetOffset is { } target && sight.SightOffset is { } center)
                return (width / 2 + center.X + target.X, height / 2 + center.Y + target.Y);
            return null;
        }
    }
}
