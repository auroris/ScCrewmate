using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace StarCitizen.Crewmate.Core;

public enum HudDetectionMode
{
    /// <summary>Uses fast rule-based HUD detection first and invokes the neural moving-crop detector on dropouts/misses.</summary>
    Hybrid,
    /// <summary>Uses the neural moving-crop detector as the primary bracket/arrow detector, keeping green-ring auto-gimbal lock backup.</summary>
    YoloOnly,
    /// <summary>Uses only the rule-based pixel HUD detector.</summary>
    RulesOnly,
}

public readonly record struct NeuralHudDetection(
    double X,
    double Y,
    TargetCue Cue,
    double Confidence,
    double SizePx);

/// <summary>
/// Neural HUD marker detector operating on native 1:1 512x512 crops (no downscale blur, no center lock-in).
/// Implementations run a single moving crop around a motion-predicted locality during tracking, and fall back
/// to overlapping full-screen tiles only for cold-start acquisition or re-acquisition.
/// </summary>
public interface INeuralHudDetector : IDisposable
{
    string ProviderName { get; }
    IReadOnlyList<NeuralHudDetection> DetectCrop(ReadOnlySpan<int> frame, int width, int height, double centerX, double centerY);
    IReadOnlyList<NeuralHudDetection> DetectFullScreen(ReadOnlySpan<int> frame, int width, int height);
}

/// <summary>
/// Native 1:1 512x512 crop layout, NCHW tensor packing, and YOLO11n output decoding shared across
/// runtime DirectML inference and unit tests.
/// </summary>
public static class YoloCropHelper
{
    public const int CropSize = 512;
    public const int TilePlanePixels = CropSize * CropSize;
    public const int TileFloats = 3 * TilePlanePixels;
    public const float DefaultConfidenceFloor = 0.05f;
    private const float EdgeMarginPx = 6.0f;
    private const double NmsDistancePx = 30.0;

    /// <summary>The turret sight scales the HUD reader recognizes, the standard sight first.</summary>
    public static ReadOnlySpan<double> SupportedSightScales => [1.0, 1.6, 1.85, 2.1];

    // The bearing arrow orbits the capture center 108-156 px out at the standard sight, in proportion at larger ones.
    private const double ArrowOrbitMinPx = 108.0;
    private const double ArrowOrbitMaxPx = 156.0;
    // The decoder does not know the active scale. Its margin keeps arrows the evaluator may accept at any scale.
    private const double ArrowDecodeMarginPx = 12.0;

    /// <summary>The radius band, in capture pixels from the center, where the bearing arrow orbits at <paramref name="sightScale"/>.</summary>
    public static (double Min, double Max) ArrowOrbitRadius(double sightScale) =>
        (ArrowOrbitMinPx * sightScale, ArrowOrbitMaxPx * sightScale);

    /// <summary>The band the decoder keeps arrows in: every supported scale's orbit plus a margin.</summary>
    public static (double Min, double Max) DecodedArrowRadius
    {
        get
        {
            double min = double.MaxValue, max = 0;
            foreach (double scale in SupportedSightScales)
            {
                var (low, high) = ArrowOrbitRadius(scale);
                (min, max) = (Math.Min(min, low), Math.Max(max, high));
            }
            return (min - ArrowDecodeMarginPx, max + ArrowDecodeMarginPx);
        }
    }

    /// <summary>
    /// Computes the clamped top-left origin of a native 1:1 512x512 crop centered on (<paramref name="centerX"/>, <paramref name="centerY"/>).
    /// Moves freely across the entire screen without center lock-in.
    /// </summary>
    public static (int Left, int Top) ComputeCropOrigin(int width, int height, double centerX, double centerY)
    {
        int left = Math.Clamp((int)Math.Round(centerX) - CropSize / 2, 0, Math.Max(0, width - CropSize));
        int top = Math.Clamp((int)Math.Round(centerY) - CropSize / 2, 0, Math.Max(0, height - CropSize));
        return (left, top);
    }

    /// <summary>
    /// Computes overlapping native 1:1 512x512 tile origins covering 100% of (<paramref name="width"/>, <paramref name="height"/>)
    /// so no target bracket or bearing arrow can sit clipped on a seam. For 1920x1080 this produces the 4x3 = 12 tile grid.
    /// </summary>
    public static (int Left, int Top)[] ComputeSweepTiles(int width, int height)
    {
        var xs = AxisStarts(width, CropSize, minOverlap: 40);
        var ys = AxisStarts(height, CropSize, minOverlap: 80);
        var tiles = new (int Left, int Top)[xs.Length * ys.Length];
        int idx = 0;
        foreach (int y in ys)
        foreach (int x in xs)
            tiles[idx++] = (x, y);
        return tiles;
    }

    private static int[] AxisStarts(int span, int tile, int minOverlap)
    {
        if (span <= tile) return [0];
        int stepMax = Math.Max(1, tile - minOverlap);
        int count = (int)Math.Ceiling((span - tile) / (double)stepMax) + 1;
        var starts = new int[count];
        for (int i = 0; i < count; i++)
            starts[i] = (int)Math.Round(i * (span - tile) / (double)(count - 1));
        return starts;
    }

    /// <summary>
    /// Packs a native 1:1 512x512 region from packed BGRA/0xAARRGGBB <paramref name="frame"/> into NCHW RGB bytes
    /// in <paramref name="destination"/> at tile slot <paramref name="batchIndex"/>, for a model that takes uint8 and
    /// scales by 1/255 itself (see tools/hud_detector/yolo/uint8_input.py).
    /// </summary>
    public static void PackCropNchw(ReadOnlySpan<int> frame, int width, int left, int top, Span<byte> destination, int batchIndex)
    {
        int tileOffset = batchIndex * TileFloats;
        var rPlane = destination.Slice(tileOffset, TilePlanePixels);
        var gPlane = destination.Slice(tileOffset + TilePlanePixels, TilePlanePixels);
        var bPlane = destination.Slice(tileOffset + 2 * TilePlanePixels, TilePlanePixels);

        for (int y = 0; y < CropSize; y++)
        {
            var srcRow = frame.Slice((top + y) * width + left, CropSize);
            int dstRow = y * CropSize;
            int x = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                ref uint source = ref Unsafe.As<int, uint>(ref MemoryMarshal.GetReference(srcRow));
                ref byte red = ref MemoryMarshal.GetReference(rPlane);
                ref byte green = ref MemoryMarshal.GetReference(gPlane);
                ref byte blue = ref MemoryMarshal.GetReference(bPlane);
                // 32 pixels per step: four 8-pixel loads, each channel narrowed to one 32-byte store.
                for (; x <= CropSize - 32; x += 32)
                {
                    var p0 = Vector256.LoadUnsafe(ref source, (nuint)x);
                    var p1 = Vector256.LoadUnsafe(ref source, (nuint)(x + 8));
                    var p2 = Vector256.LoadUnsafe(ref source, (nuint)(x + 16));
                    var p3 = Vector256.LoadUnsafe(ref source, (nuint)(x + 24));
                    nuint at = (nuint)(dstRow + x);
                    Channel(p0, p1, p2, p3, 16).StoreUnsafe(ref red, at);
                    Channel(p0, p1, p2, p3, 8).StoreUnsafe(ref green, at);
                    Channel(p0, p1, p2, p3, 0).StoreUnsafe(ref blue, at);
                }
            }
            for (; x < CropSize; x++)
            {
                int pixel = srcRow[x];
                rPlane[dstRow + x] = (byte)(pixel >> 16);
                gPlane[dstRow + x] = (byte)(pixel >> 8);
                bPlane[dstRow + x] = (byte)pixel;
            }
        }

        static Vector256<byte> Channel(Vector256<uint> p0, Vector256<uint> p1, Vector256<uint> p2, Vector256<uint> p3, int shift)
        {
            var mask = Vector256.Create(255u);
            var low = Vector256.Narrow((p0 >> shift) & mask, (p1 >> shift) & mask);
            var high = Vector256.Narrow((p2 >> shift) & mask, (p3 >> shift) & mask);
            return Vector256.Narrow(low, high);
        }
    }

    /// <summary>
    /// Packs a native 1:1 512x512 region from packed BGRA/0xAARRGGBB <paramref name="frame"/> directly into
    /// NCHW RGB float32 [0..1] in <paramref name="destination"/> at tile slot <paramref name="batchIndex"/>.
    /// </summary>
    public static void PackCropNchw(ReadOnlySpan<int> frame, int width, int left, int top, Span<float> destination, int batchIndex)
    {
        const float scale = 1.0f / 255.0f;
        int tileOffset = batchIndex * TileFloats;
        var rPlane = destination.Slice(tileOffset, TilePlanePixels);
        var gPlane = destination.Slice(tileOffset + TilePlanePixels, TilePlanePixels);
        var bPlane = destination.Slice(tileOffset + 2 * TilePlanePixels, TilePlanePixels);

        for (int y = 0; y < CropSize; y++)
        {
            var srcRow = frame.Slice((top + y) * width + left, CropSize);
            int dstRow = y * CropSize;
            int x = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                var channel = Vector256.Create(255);
                var unit = Vector256.Create(scale);
                ref int source = ref MemoryMarshal.GetReference(srcRow);
                ref float red = ref MemoryMarshal.GetReference(rPlane);
                ref float green = ref MemoryMarshal.GetReference(gPlane);
                ref float blue = ref MemoryMarshal.GetReference(bPlane);
                for (; x <= CropSize - Vector256<int>.Count; x += Vector256<int>.Count)
                {
                    var pixel = Vector256.LoadUnsafe(ref source, (nuint)x);
                    nuint at = (nuint)(dstRow + x);
                    (Vector256.ConvertToSingle(Vector256.ShiftRightLogical(pixel, 16) & channel) * unit).StoreUnsafe(ref red, at);
                    (Vector256.ConvertToSingle(Vector256.ShiftRightLogical(pixel, 8) & channel) * unit).StoreUnsafe(ref green, at);
                    (Vector256.ConvertToSingle(pixel & channel) * unit).StoreUnsafe(ref blue, at);
                }
            }
            for (; x < CropSize; x++)
            {
                int pixel = srcRow[x];
                rPlane[dstRow + x] = ((pixel >> 16) & 255) * scale;
                gPlane[dstRow + x] = ((pixel >> 8) & 255) * scale;
                bPlane[dstRow + x] = (pixel & 255) * scale;
            }
        }
    }

    /// <summary>
    /// Decodes a YOLO11n batched output tensor of layout [B, 6, N] (channels: cx, cy, w, h, score_arrow, score_brackets)
    /// into full-frame coordinates with tile-edge filtering, bearing-ring radial validation, and per-class distance NMS.
    /// </summary>
    public static List<NeuralHudDetection> DecodeBatchOutput(
        ReadOnlySpan<float> output,
        int batchCount,
        int channels,
        int numAnchors,
        ReadOnlySpan<(int Left, int Top)> origins,
        int frameWidth,
        int frameHeight,
        float confidenceFloor = DefaultConfidenceFloor)
    {
        if (channels < 6 || batchCount <= 0 || numAnchors <= 0 || origins.Length < batchCount)
            return [];

        var raw = new List<NeuralHudDetection>(16);
        var (minArrowRadius, maxArrowRadius) = DecodedArrowRadius;
        int strideBatch = channels * numAnchors;
        bool multiTile = batchCount > 1;
        double halfW = frameWidth * 0.5;
        double halfH = frameHeight * 0.5;

        for (int b = 0; b < batchCount; b++)
        {
            int baseOffset = b * strideBatch;
            var cxSpan = output.Slice(baseOffset, numAnchors);
            var cySpan = output.Slice(baseOffset + numAnchors, numAnchors);
            var wSpan = output.Slice(baseOffset + 2 * numAnchors, numAnchors);
            var hSpan = output.Slice(baseOffset + 3 * numAnchors, numAnchors);
            var arrowSpan = output.Slice(baseOffset + 4 * numAnchors, numAnchors);
            var bracketSpan = output.Slice(baseOffset + 5 * numAnchors, numAnchors);
            var (left, top) = origins[b];

            for (int a = 0; a < numAnchors; a++)
            {
                float arrowScore = arrowSpan[a];
                float bracketScore = bracketSpan[a];
                bool isBracket = bracketScore >= arrowScore;
                float conf = isBracket ? bracketScore : arrowScore;
                if (conf < confidenceFloor) continue;

                float cx = cxSpan[a];
                float cy = cySpan[a];
                if (multiTile && (cx < EdgeMarginPx || cx > CropSize - EdgeMarginPx || cy < EdgeMarginPx || cy > CropSize - EdgeMarginPx))
                    continue;

                double gx = left + cx;
                double gy = top + cy;
                if (!isBracket)
                {
                    double rx = gx - halfW, ry = gy - halfH;
                    double rad = Math.Sqrt(rx * rx + ry * ry);
                    if (rad < minArrowRadius || rad > maxArrowRadius) continue;
                }

                double size = Math.Max(wSpan[a], hSpan[a]);
                raw.Add(new NeuralHudDetection(gx, gy, isBracket ? TargetCue.Brackets : TargetCue.DirectionArrow, conf, size));
            }
        }

        if (raw.Count <= 1) return raw;
        raw.Sort(static (a, b) => b.Confidence.CompareTo(a.Confidence));
        var merged = new List<NeuralHudDetection>(raw.Count);
        const double nmsDistSq = NmsDistancePx * NmsDistancePx;
        foreach (var d in raw)
        {
            bool duplicate = false;
            foreach (var kept in merged)
            {
                if (kept.Cue != d.Cue) continue;
                double dx = d.X - kept.X, dy = d.Y - kept.Y;
                if (dx * dx + dy * dy < nmsDistSq)
                {
                    duplicate = true;
                    break;
                }
            }
            if (!duplicate) merged.Add(d);
        }
        return merged;
    }
}
