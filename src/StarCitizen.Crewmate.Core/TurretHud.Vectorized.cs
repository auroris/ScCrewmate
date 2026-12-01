using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace StarCitizen.Crewmate.Core;

/// <summary>
/// Vectorized versions of the full-travel sight searches and the marker mask. Each candidate centre of the scalar
/// searches recomputes the same neighbour contrasts; here they are computed once per sight window into byte maps and
/// tested 32 centres at a time. Each pass returns exactly what its scalar counterpart returns, which still serves the
/// small windows around a tracked sight and machines without 256-bit vectors.
/// </summary>
public sealed partial class TurretHud
{
    private readonly SightContrastMaps _sightMaps = new();

    /// <summary>
    /// Writes 1 for each <see cref="IsTargetPixel"/> pixel of <paramref name="color"/> (default white minimum) and 0
    /// otherwise. Returns the number of marked pixels.
    /// </summary>
    internal static int FillMarkerMask(ReadOnlySpan<int> pixels, TargetMarkerColor color, Span<byte> mask, bool vectorize = true)
    {
        if (mask.Length < pixels.Length) throw new ArgumentException("The mask is smaller than the pixels.", nameof(mask));
        int i = 0, ink = 0;
        if (vectorize && Vector256.IsHardwareAccelerated)
        {
            ref int origin = ref MemoryMarshal.GetReference(pixels);
            ref byte destination = ref MemoryMarshal.GetReference(mask);
            bool red = color == TargetMarkerColor.Red;
            var one = Vector256.Create(1u);
            var count = Vector256<uint>.Zero;
            for (; i + 32 <= pixels.Length; i += 32)
            {
                var a = MarkerLanes(ref origin, i, red) & one;
                var b = MarkerLanes(ref origin, i + 8, red) & one;
                var c = MarkerLanes(ref origin, i + 16, red) & one;
                var d = MarkerLanes(ref origin, i + 24, red) & one;
                count += a + b + c + d;
                Vector256.Narrow(Vector256.Narrow(a, b), Vector256.Narrow(c, d)).StoreUnsafe(ref destination, (nuint)i);
            }
            ink = (int)Vector256.Sum(count);
        }
        for (; i < pixels.Length; i++)
        {
            byte value = IsTargetPixel(pixels[i], color) ? (byte)1 : (byte)0;
            mask[i] = value;
            ink += value;
        }
        return ink;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> MarkerLanes(ref int origin, int i, bool red)
    {
        var pixel = Vector256.LoadUnsafe(ref origin, (nuint)i);
        var channel = Vector256.Create(255);
        var r = Vector256.ShiftRightLogical(pixel, 16) & channel;
        var g = Vector256.ShiftRightLogical(pixel, 8) & channel;
        var b = pixel & channel;
        if (red)
            return (Vector256.GreaterThan(r, Vector256.Create(58)) & Vector256.GreaterThan(r, g + Vector256.Create(30)) &
                Vector256.GreaterThan(r, b + Vector256.Create(25))).AsUInt32();
        var min = Vector256.Min(Vector256.Min(r, g), b);
        var max = Vector256.Max(Vector256.Max(r, g), b);
        return (Vector256.GreaterThan(min, Vector256.Create(179)) & Vector256.LessThanOrEqual(max - min, Vector256.Create(40))).AsUInt32();
    }

    private static bool WideSearchAccelerated => Vector256.IsHardwareAccelerated;

    private static Point? FindSightWide(ReadOnlySpan<int> pixels, SightContrastMaps maps, bool expandedRing = false) =>
        WideSearchAccelerated
            ? FindSightBoxFast(pixels, maps.For(pixels), Middle - SightTravel, Middle + SightTravel,
                Middle - SightTravel, Middle + SightTravel, expandedRing, minBars: 4)
            : FindSight(pixels, SightTravel, expandedRing);

    private static Point? FindArcSightWide(ReadOnlySpan<int> pixels, SightContrastMaps maps, int radius) =>
        WideSearchAccelerated
            ? FindArcSightBoxFast(pixels, maps.For(pixels), Middle - SightTravel, Middle + SightTravel,
                Middle - SightTravel, Middle + SightTravel, radius, trackedContinuation: false)
            : FindArcSight(pixels, SightTravel, radius);

    /// <summary>
    /// <see cref="FindSightBox"/> on contrast maps. The window must lie within the sight travel, so the bar samples
    /// 52 pixels out and the 32-centre loads past <paramref name="maxX"/> stay inside the 512x512 window.
    /// </summary>
    internal static Point? FindSightBoxFast(ReadOnlySpan<int> pixels, SightContrastMaps maps, int minX, int maxX,
        int minY, int maxY, bool expandedRing, int minBars)
    {
        var best = 0;
        Point? center = null;
        ref byte barH = ref MemoryMarshal.GetArrayDataReference(maps.BarH);
        ref byte barV = ref MemoryMarshal.GetArrayDataReference(maps.BarV);
        var floor = Vector256.Create((byte)44);
        var one = Vector256.Create((byte)1);
        var needed = Vector256.Create((byte)(minBars - 1));
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x += 32)
        {
            nuint i = (nuint)(y * Size + x);
            var top = Vector256.LoadUnsafe(ref barH, i - 52 * Size);
            var bottom = Vector256.LoadUnsafe(ref barH, i + 52 * Size);
            var left = Vector256.LoadUnsafe(ref barV, i - 52);
            var right = Vector256.LoadUnsafe(ref barV, i + 52);
            // Four bars: all must reach 45. Fewer: count the bars that do, with the top or bottom bar among them.
            Vector256<byte> pass;
            if (minBars == 4)
            {
                pass = Vector256.GreaterThan(Vector256.Min(Vector256.Min(top, bottom), Vector256.Min(left, right)), floor);
            }
            else
            {
                var vertical = Vector256.GreaterThan(top, floor);
                var lower = Vector256.GreaterThan(bottom, floor);
                var count = (vertical & one) + (lower & one) +
                    (Vector256.GreaterThan(left, floor) & one) + (Vector256.GreaterThan(right, floor) & one);
                pass = Vector256.GreaterThan(count, needed) & (vertical | lower);
            }
            uint mask = pass.ExtractMostSignificantBits() & ColumnMask(maxX - x + 1);
            while (mask != 0)
            {
                int cx = x + BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                nuint ci = (nuint)(y * Size + cx);
                int score = Unsafe.Add(ref barH, ci - 52 * Size) + Unsafe.Add(ref barH, ci + 52 * Size) +
                    Unsafe.Add(ref barV, ci - 52) + Unsafe.Add(ref barV, ci + 52);
                if (score > best && (minBars == 4
                    ? HasRing(pixels, cx, y, expandedRing)
                    : HasRing(pixels, cx, y, expandedRing, strict: true)))
                {
                    best = score;
                    center = new(cx, y);
                }
            }
        }
        return center;
    }

    /// <summary><see cref="FindArcSightBox"/> on contrast maps, under the same window limits as <see cref="FindSightBoxFast"/>.</summary>
    internal static Point? FindArcSightBoxFast(ReadOnlySpan<int> pixels, SightContrastMaps maps, int minX, int maxX,
        int minY, int maxY, int radius, bool trackedContinuation)
    {
        Point? best = null;
        int bestScore = 0;
        int minArcHits = trackedContinuation ? 10 : 12;
        ref byte arc = ref MemoryMarshal.GetArrayDataReference(maps.ArcH);
        Span<int> taps = stackalloc int[2 * ArcSampleRows];
        for (int row = 0, t = 0; row < ArcSampleRows; row++)
        {
            int dy = -24 + 8 * row;
            int dx = (int)Math.Round(Math.Sqrt(radius * radius - dy * dy));
            taps[t++] = dy * Size - dx;
            taps[t++] = dy * Size + dx;
        }
        var floor = Vector256.Create((byte)39);
        var one = Vector256.Create((byte)1);
        var needed = Vector256.Create((byte)(minArcHits - 1));
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x += 32)
        {
            nuint i = (nuint)(y * Size + x);
            var leftMid = Vector256.GreaterThan(Vector256.LoadUnsafe(ref arc, i - (nuint)radius), floor);
            var rightMid = Vector256.GreaterThan(Vector256.LoadUnsafe(ref arc, i + (nuint)radius), floor);
            var gate = trackedContinuation ? leftMid | rightMid : leftMid & rightMid;
            if (gate == Vector256<byte>.Zero) continue;
            var hits = Vector256<byte>.Zero;
            foreach (int tap in taps)
                hits += Vector256.GreaterThan(Vector256.LoadUnsafe(ref arc, (nuint)((nint)i + tap)), floor) & one;
            uint mask = (Vector256.GreaterThan(hits, needed) & gate).ExtractMostSignificantBits() & ColumnMask(maxX - x + 1);
            while (mask != 0)
            {
                int cx = x + BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                nint ci = y * Size + cx;
                int score = 0;
                foreach (int tap in taps)
                {
                    int contrast = Unsafe.Add(ref arc, ci + tap);
                    if (contrast >= 40) score += contrast;
                }
                if (score > bestScore &&
                    (!trackedContinuation ? HasRing(pixels, cx, y) : score >= 720 && HasRing(pixels, cx, y, relaxed: true)))
                {
                    best = new(cx, y);
                    bestScore = score;
                }
            }
        }
        return best;
    }

    /// <summary>
    /// The coarse pass of <see cref="FindRolledSightBox"/> with step 2. Eight consecutive centres share each vector
    /// (the even lanes are candidates); a centre's angle is scored only when enough of its arm midpoints reach the
    /// contrast floor, which is the scalar scorer's own first test.
    /// </summary>
    private static void CoarseRolledSightFast(ReadOnlySpan<int> pixels, int minX, int maxX, int minY, int maxY,
        bool allowExpanded, int minArms, bool strictRing, ref Point? coarseBest, ref int coarseAngle, ref int coarseScore)
    {
        ref uint origin = ref Unsafe.As<int, uint>(ref MemoryMarshal.GetReference(pixels));
        var floor = Vector256.Create(44u);
        var needed = Vector256.Create((uint)minArms);
        Span<uint> angleMasks = stackalloc uint[RolledContrastBars.Length];
        for (int y = minY; y <= maxY; y += 2)
        for (int x0 = minX; x0 <= maxX; x0 += 8)
        {
            int i0 = y * Size + x0;
            uint lanes = 0x55u & ColumnMask(maxX - x0 + 1);
            uint any = 0;
            for (int a = 1; a < RolledContrastBars.Length; a += 3)
            {
                var arms = RolledContrastBars[a];
                var count = Vector256<uint>.Zero;
                for (int arm = 0; arm < 4; arm++)
                    count -= Vector256.GreaterThan(ContrastLanes(ref origin, i0 + arms[arm].MidOffset, arms[arm].PerpOffset), floor);
                uint mask = Vector256.GreaterThanOrEqual(count, needed).ExtractMostSignificantBits() & lanes;
                angleMasks[a] = mask;
                any |= mask;
            }
            while (any != 0)
            {
                int lane = BitOperations.TrailingZeroCount(any);
                any &= any - 1;
                int x = x0 + lane, i = i0 + lane;
                int localBest = coarseScore;
                int localAngle = -1;
                for (int a = 1; a < RolledContrastBars.Length; a += 3)
                {
                    if ((angleMasks[a] & (1u << lane)) == 0) continue;
                    int score = ScoreRolledArms(pixels, i, RolledContrastBars[a], minContrast: 45, minArms);
                    if (score > localBest)
                    {
                        localBest = score;
                        localAngle = a;
                    }
                }
                if (localAngle >= 0 && (HasRing(pixels, x, y, strict: strictRing) ||
                    (allowExpanded && HasRing(pixels, x, y, expanded: true, strict: strictRing))))
                {
                    coarseScore = localBest;
                    coarseBest = new(x, y);
                    coarseAngle = localAngle;
                }
            }
        }
    }

    private const int ArcSampleRows = 7; // dy = -24..24 in steps of 8.

    /// <summary>Lanes 0..<paramref name="columns"/>-1 of a 32-lane mask.</summary>
    private static uint ColumnMask(int columns) => columns >= 32 ? uint.MaxValue : (1u << columns) - 1;

    /// <summary><see cref="ContrastOffset"/> for eight consecutive pixels, clamped at zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> ContrastLanes(ref uint origin, int i, int offset)
    {
        var pixel = Vector256.LoadUnsafe(ref origin, (nuint)i).AsByte();
        var before = Vector256.LoadUnsafe(ref origin, (nuint)(i - offset)).AsByte();
        var after = Vector256.LoadUnsafe(ref origin, (nuint)(i + offset)).AsByte();
        return MaxChannel(Vector256.SubtractSaturate(pixel, Vector256.Max(before, after)).AsUInt32());
    }

    /// <summary>The largest of the red, green and blue bytes in each lane; alpha is ignored.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> MaxChannel(Vector256<uint> difference)
    {
        var low = Vector256.Create(0xFFu);
        return Vector256.Max(Vector256.Max(difference & low, (difference >> 8) & low), (difference >> 16) & low);
    }

    /// <summary>
    /// Contrast maps of one 512x512 sight window, built on first use after <see cref="Invalidate"/>. The scalar
    /// <see cref="Contrast"/> clamped to 0..255 gives the same answers for every threshold and score the sight
    /// searches use: each one requires at least 40, or clamps negative contrast to zero itself.
    /// </summary>
    internal sealed class SightContrastMaps
    {
        private const int Pixels = Size * Size;
        private readonly byte[] _horizontal = new byte[Pixels];
        private readonly byte[] _vertical = new byte[Pixels];
        private bool _built;

        /// <summary><c>BarContrast(p, i, 1)</c>: horizontal contrast, the least of i and 7 rows either side.</summary>
        public byte[] BarH { get; } = new byte[Pixels];

        /// <summary><c>BarContrast(p, i, Size)</c>: vertical contrast, the least of i and 7 pixels either side.</summary>
        public byte[] BarV { get; } = new byte[Pixels];

        /// <summary>Horizontal contrast, the greatest of i and its neighbours: the arc search's 1 px jitter.</summary>
        public byte[] ArcH { get; } = new byte[Pixels];

        public void Invalidate() => _built = false;

        public SightContrastMaps For(ReadOnlySpan<int> pixels)
        {
            if (!_built)
            {
                Build(pixels);
                _built = true;
            }
            return this;
        }

        internal void Build(ReadOnlySpan<int> pixels)
        {
            if (pixels.Length != Pixels) throw new ArgumentException("A sight window is 512x512 pixels.", nameof(pixels));
            ContrastMap(pixels, 6, _horizontal);
            ContrastMap(pixels, 6 * Size, _vertical);
            Combine(_horizontal, 7 * Size, BarH, minimum: true);
            Combine(_vertical, 7, BarV, minimum: true);
            Combine(_horizontal, 1, ArcH, minimum: false);
        }

        private static void ContrastMap(ReadOnlySpan<int> pixels, int offset, byte[] map)
        {
            int end = Pixels - offset;
            map.AsSpan(0, offset).Clear();
            map.AsSpan(end).Clear();
            ref uint origin = ref Unsafe.As<int, uint>(ref MemoryMarshal.GetReference(pixels));
            ref byte destination = ref MemoryMarshal.GetArrayDataReference(map);
            int i = offset;
            for (; i + 32 <= end; i += 32)
            {
                var low = Vector256.Narrow(ContrastLanes(ref origin, i, offset), ContrastLanes(ref origin, i + 8, offset));
                var high = Vector256.Narrow(ContrastLanes(ref origin, i + 16, offset), ContrastLanes(ref origin, i + 24, offset));
                Vector256.Narrow(low, high).StoreUnsafe(ref destination, (nuint)i);
            }
            for (; i < end; i++) map[i] = (byte)Math.Max(0, Contrast(pixels, i, offset / 6));
        }

        private static void Combine(byte[] source, int offset, byte[] destination, bool minimum)
        {
            int end = Pixels - offset;
            destination.AsSpan(0, offset).Clear();
            destination.AsSpan(end).Clear();
            ref byte from = ref MemoryMarshal.GetArrayDataReference(source);
            ref byte to = ref MemoryMarshal.GetArrayDataReference(destination);
            int i = offset;
            for (; i + 32 <= end; i += 32)
            {
                var before = Vector256.LoadUnsafe(ref from, (nuint)(i - offset));
                var at = Vector256.LoadUnsafe(ref from, (nuint)i);
                var after = Vector256.LoadUnsafe(ref from, (nuint)(i + offset));
                (minimum ? Vector256.Min(at, Vector256.Min(before, after)) : Vector256.Max(at, Vector256.Max(before, after)))
                    .StoreUnsafe(ref to, (nuint)i);
            }
            for (; i < end; i++)
            {
                byte before = source[i - offset], at = source[i], after = source[i + offset];
                destination[i] = minimum ? Math.Min(at, Math.Min(before, after)) : Math.Max(at, Math.Max(before, after));
            }
        }
    }
}
