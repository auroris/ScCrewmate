using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace StarCitizen.Crewmate.Core;

/// <summary>Finds the rotating four-corner ship box and nameplate in the same HUD color.</summary>
internal sealed partial class ShipTargetBox
{
    // Join broken strokes in a corner or a line of text without joining the four corners.
    private const int Cell = 4;
    /// <summary>The longest box diagonal the rectangle matcher accepts.</summary>
    public const int MaxDiagonal = 850;
    private int[] _counts = [], _queue = [];
    // Per-cell red and white pixel counts for the current capture, filled by one pass for both colors.
    private int[] _redCells = [], _whiteCells = [];
    private bool _frameCached, _cellsValid;
    private int _cellsWidth, _cellsHeight;
    private readonly List<Mark> _corners = [];
    private readonly List<Mark> _glyphs = [];
    private readonly List<Mark> _candidates = [];
    private readonly List<Label> _labels = [];
    private readonly List<Diagonal> _diagonals = [];
    public (int X, int Y, int Width)? Nameplate { get; private set; }

    internal readonly record struct Box(int X, int Y, double Diagonal);
    private readonly record struct Mark(int X, int Y, bool Faint = false);
    private readonly record struct Label(int Left, int Right, int Y, int Ink)
    {
        public int X => (Left + Right) / 2;
        public bool Contains(Mark mark) => mark.X >= Left && mark.X <= Right && Math.Abs(mark.Y - Y) <= 9;
    }
    private readonly record struct Diagonal(int First, int Second, int X, int Y, int Dx, int Dy, double Length, bool Faint);

    /// <summary>
    /// Starts a new capture. Until the next call, every search of a capture of the same size reuses one
    /// counting pass over its pixels for both colors. Callers that never call this recount on every search.
    /// </summary>
    public void BeginFrame()
    {
        _frameCached = true;
        _cellsValid = false;
    }

    private bool CollectComponents(ReadOnlySpan<int> pixels, int width, int height, TargetMarkerColor color,
        (int Left, int Top, int Right, int Bottom)? region = null)
    {
        Nameplate = null;
        int stride = (width + Cell - 1) / Cell + 2;
        int cellRows = (height + Cell - 1) / Cell + 2;
        int length = stride * cellRows;
        if (_counts.Length != length)
        {
            _counts = new int[length];
            _queue = new int[length];
            _redCells = new int[length];
            _whiteCells = new int[length];
            _cellsValid = false;
        }
        _labels.Clear();
        _corners.Clear();
        if (!_cellsValid || _cellsWidth != width || _cellsHeight != height)
        {
            CountCells(pixels, width, height, stride, _redCells, _whiteCells);
            (_cellsValid, _cellsWidth, _cellsHeight) = (_frameCached, width, height);
        }
        (color == TargetMarkerColor.Red ? _redCells : _whiteCells).AsSpan().CopyTo(_counts);
        if (region is { } area)
        {
            // Start components only in the requested window. A component that crosses its edge is still read whole.
            int x0 = Math.Clamp(area.Left / Cell + 1, 1, stride - 2), x1 = Math.Clamp(area.Right / Cell + 1, 1, stride - 2);
            int y0 = Math.Clamp(area.Top / Cell + 1, 1, cellRows - 2), y1 = Math.Clamp(area.Bottom / Cell + 1, 1, cellRows - 2);
            for (int cy = y0; cy <= y1; cy++)
            for (int cx = x0; cx <= x1; cx++)
            {
                int i = cy * stride + cx;
                if (_counts[i] > 0) CollectMark(i, stride);
            }
        }
        else
        {
            for (int i = stride; i < length - stride; i++)
                if (_counts[i] > 0) CollectMark(i, stride);
        }
        if (_corners.Count > 256 || _labels.Count > 192)
        {
            _labels.Clear();
            _corners.Clear();
            return false;
        }
        return true;
    }

    /// <summary>
    /// Counts red and white marker pixels in each 4x4 cell in one pass. Red is a HUD red stroke
    /// (R above 58 and well above G and B); white includes the gray where white strokes and the
    /// smaller range text fade across the cyan sight (all channels at least 110, within 40 of each other).
    /// </summary>
    internal static void CountCells(ReadOnlySpan<int> pixels, int width, int height, int stride, Span<int> red, Span<int> white,
        bool vectorize = true)
    {
        red.Clear();
        white.Clear();
        // One 8-pixel vector spans two cells of one row.
        int pairs = vectorize && Vector256.IsHardwareAccelerated ? width / (2 * Cell) : 0;
        ref int origin = ref MemoryMarshal.GetReference(pixels);
        var channel = Vector256.Create(255);
        var redFloor = Vector256.Create(58);
        var redOverGreen = Vector256.Create(30);
        var redOverBlue = Vector256.Create(25);
        var whiteFloor = Vector256.Create(109);
        var whiteSpread = Vector256.Create(40);
        for (int cellY = 0; cellY * Cell < height; cellY++)
        {
            int y0 = cellY * Cell, rows = Math.Min(Cell, height - y0);
            int row = (cellY + 1) * stride + 1;
            for (int pair = 0; pair < pairs; pair++)
            {
                // Sum the cells' rows lane-wise, then each half across its lanes once.
                Vector256<int> redSum = Vector256<int>.Zero, whiteSum = Vector256<int>.Zero;
                for (int dy = 0; dy < rows; dy++)
                {
                    var p = Vector256.LoadUnsafe(ref origin, (nuint)((y0 + dy) * width + pair * 2 * Cell));
                    var r = Vector256.ShiftRightLogical(p, 16) & channel;
                    var g = Vector256.ShiftRightLogical(p, 8) & channel;
                    var b = p & channel;
                    // Reject warm orange/brown sunlit cockpit struts and planet surfaces where G >> B.
                    var greenOverBlue = g - b;
                    redSum += Vector256.GreaterThan(r, redFloor) & Vector256.GreaterThan(r, g + redOverGreen) &
                        Vector256.GreaterThan(r, b + redOverBlue) &
                        (Vector256.LessThanOrEqual(g, b) | Vector256.GreaterThanOrEqual(r - g, greenOverBlue + greenOverBlue));
                    var min = Vector256.Min(Vector256.Min(r, g), b);
                    var max = Vector256.Max(Vector256.Max(r, g), b);
                    whiteSum += Vector256.GreaterThan(min, whiteFloor) & Vector256.LessThanOrEqual(max - min, whiteSpread);
                }
                // Each matching lane holds -1.
                int cell = row + 2 * pair;
                red[cell] = -Vector128.Sum(redSum.GetLower());
                red[cell + 1] = -Vector128.Sum(redSum.GetUpper());
                white[cell] = -Vector128.Sum(whiteSum.GetLower());
                white[cell + 1] = -Vector128.Sum(whiteSum.GetUpper());
            }
            for (int dy = 0; dy < rows; dy++)
            {
                var scan = pixels.Slice((y0 + dy) * width, width);
                for (int x = pairs * 2 * Cell; x < width; x++)
                {
                    int p = scan[x];
                    int r = (p >> 16) & 255, g = (p >> 8) & 255, b = p & 255;
                    if (IsRedCell(r, g, b)) red[row + (x >> 2)]++;
                    if (IsWhiteCell(r, g, b)) white[row + (x >> 2)]++;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsRedCell(int r, int g, int b) =>
        r > 58 && r > g + 30 && r > b + 25 && (g <= b || r - g >= (g - b) * 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWhiteCell(int r, int g, int b)
    {
        int min = Math.Min(r, Math.Min(g, b)), max = Math.Max(r, Math.Max(g, b));
        return min >= 110 && max - min <= 40;
    }

    public Box? Find(ReadOnlySpan<int> pixels, int width, int height, TargetMarkerColor color,
        (int X, int Y, double Radius)? preferredLocality = null, (int Left, int Top, int Right, int Bottom)? region = null)
    {
        if (!CollectComponents(pixels, width, height, color, region)) return null;
        JoinLabelWords();
        if (_labels.Count > 64) return null;

        Box? found = null;
        Label name = default;
        double bestPreferredDistSq = double.MaxValue;
        bool hasPreferredMatch = false;
        foreach (var label in _labels)
        {
            // On a full widescreen capture the side instrument panels contain rows
            // of text and outlined icons. Acquire from the world view. FindNear can
            // still follow an already measured ship into these panels.
            if (InInstrumentPanel(label.X, label.Y, width, height)) continue;
            // Ship name and range are two adjacent lines. Requiring both avoids using
            // a lone HUD label as evidence of a selected ship.
            var rangeIndex = _labels.FindIndex(line => Math.Abs(line.X - label.X) <= 36 &&
                line.Y - label.Y is >= 12 and <= 25);
            if (rangeIndex < 0) continue;
            var range = _labels[rangeIndex];
            if (color == TargetMarkerColor.Red && !HasLetterStrokes(pixels, width, height, label) &&
                !HasLetterStrokes(pixels, width, height, range)) continue;
            if (!TryMatchRectangle(_corners,
                mark => Math.Abs(mark.X - label.X) <= 560 && Math.Abs(mark.Y - label.Y) <= 768 &&
                    !label.Contains(mark) && !range.Contains(mark),
                d => Math.Abs(d.X - label.X) <= Math.Clamp((int)(d.Length * 0.04), 15, 24) &&
                    Math.Abs(d.Y - label.Y) >= d.Length * 0.3 &&
                    Math.Abs(d.Y - label.Y) <= d.Length * 3 + 48, out var candidate)) return null;
            if (candidate is not { } box) continue;

            if (preferredLocality is { } loc)
            {
                double dx = box.X - loc.X, dy = box.Y - loc.Y;
                double d2 = dx * dx + dy * dy;
                if (d2 <= loc.Radius * loc.Radius)
                {
                    if (d2 < bestPreferredDistSq)
                    {
                        bestPreferredDistSq = d2;
                        found = box;
                        name = label;
                        hasPreferredMatch = true;
                    }
                    continue;
                }
                if (hasPreferredMatch) continue;
            }

            if (found is { } old && DifferentCenters(old, box)) return null;
            found = box;
            name = label;
        }
        if (found.HasValue) Nameplate = (name.X, name.Y, name.Right - name.Left);
        return found;
    }

    public Box? FindNear(int x, int y, double previousDiagonal) => FindNear(_corners, x, y, previousDiagonal, excludeText: true);

    private Box? FindNear(List<Mark> marks, int x, int y, double previousDiagonal, bool excludeText)
    {
        if (_corners.Count > 256 || _labels.Count > 64) return null;
        double travel = Math.Clamp(previousDiagonal / 2, 24, 64);
        double radius = travel + previousDiagonal * 0.65;
        return TryMatchRectangle(marks,
            mark => Math.Abs(mark.X - x) <= radius && Math.Abs(mark.Y - y) <= radius &&
                (!excludeText || !_labels.Exists(label => label.Contains(mark))),
            d => Math.Abs(d.Length - previousDiagonal) <= previousDiagonal * 0.25 &&
                (d.X - x) * (d.X - x) + (d.Y - y) * (d.Y - y) <= travel * travel,
            out var found) ? found : null;
    }

    public Box? FindUnnamed(ReadOnlySpan<int> pixels, int width, int height, TargetMarkerColor color,
        (int X, int Y, double Diagonal)? expected = null)
    {
        _glyphs.Clear();
        foreach (var mark in _corners)
        {
            if (mark.Faint || InInstrumentPanel(mark.X, mark.Y, width, height) ||
                (!expected.HasValue && _labels.Exists(line => line.Contains(mark))) ||
                !HasCornerStrokes(pixels, width, height, mark, color, expected.HasValue)) continue;
            _glyphs.Add(mark);
        }
        // More than one plausible rectangle is ambiguous. The same four corner
        // glyphs must also be confirmed on the next capture before acquisition.
        // A HUD label can pass directly over a previously measured corner. All four
        // marks still need corner strokes and must fit the predicted box.
        if (expected is { } last) return FindNear(_glyphs, last.X, last.Y, last.Diagonal, excludeText: false);
        return _glyphs.Count >= 4 && TryMatchRectangle(_glyphs, static _ => true, static _ => true, out var box) ? box : null;
    }

    internal static bool InInstrumentPanel(int x, int y, int width, int height) =>
        width * 3 > height * 4 &&
        ((x < width / 5 && (y < height * 2 / 5 || y > height * 3 / 5)) ||
         (x > width - width * 19 / 100 && y >= height * 16 / 100 && y <= height * 88 / 100));

    /// <summary>Returns true when a point lands directly on a two-line ship nameplate + range label.</summary>
    internal bool IsOnNameplate(double x, double y)
    {
        for (int i = 0; i < _labels.Count; i++)
        {
            var label = _labels[i];
            if (x < label.Left - 10 || x > label.Right + 10) continue;
            if (y < label.Y - 14 || y > label.Y + 34) continue;
            for (int j = 0; j < _labels.Count; j++)
            {
                if (j == i) continue;
                var range = _labels[j];
                if (Math.Abs(range.X - label.X) <= 36 && range.Y - label.Y is >= 12 and <= 25 &&
                    y <= range.Y + 10)
                    return true;
            }
        }
        return false;
    }

    private static bool HasCornerStrokes(ReadOnlySpan<int> pixels, int width, int height, Mark mark, TargetMarkerColor color, bool tracked)
    {
        // Each game corner is a pair of nested elbows. Both horizontal and vertical
        // slices cross two thin strokes with a gap, even when the ship rolls.
        const int half = 10, side = 2 * half + 1;
        if (mark.X < half || mark.Y < half || mark.X + half >= width || mark.Y + half >= height) return false;
        Span<uint> rows = stackalloc uint[side], columns = stackalloc uint[side];
        rows.Clear();
        columns.Clear();
        int count = 0;
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            int i = (mark.Y - half + y) * width + mark.X - half + x;
            if (!TurretHud.IsTargetPixel(pixels[i], color, whiteMinimum: 110)) continue;
            if (++count > 95) return false;
            rows[y] |= 1u << x;
            columns[x] |= 1u << y;
        }
        if (count < 10) return false;
        if (HasStrokePairs(rows) && HasStrokePairs(columns)) return true;
        if (!tracked) return false;

        // Near a known ship the same nested elbows can be checked along both
        // diagonals when turret roll makes one horizontal or vertical stroke edge-on.
        Span<uint> rising = stackalloc uint[2 * side - 1], falling = stackalloc uint[2 * side - 1];
        rising.Clear();
        falling.Clear();
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            uint bit = rows[y] & (1u << x);
            rising[x + y] |= bit;
            falling[x - y + side - 1] |= bit;
        }
        return HasStrokePairs(rising) && HasStrokePairs(falling);
    }

    private static bool HasStrokePairs(ReadOnlySpan<uint> lines)
    {
        int hits = 0;
        foreach (uint line in lines)
        {
            uint starts = line & ~(line << 1), ends = line & ~(line >> 1);
            // A stroke begins one to four empty pixels after the previous stroke ends.
            if ((starts & ((ends << 2) | (ends << 3) | (ends << 4) | (ends << 5))) != 0 && ++hits >= 3) return true;
        }
        return false;
    }

    private bool TryMatchRectangle(List<Mark> marks, Predicate<Mark> inRegion, Predicate<Diagonal> fits, out Box? found)
    {
        found = null;
        _candidates.Clear();
        foreach (var mark in marks)
            if (inRegion(mark)) _candidates.Add(mark);
        _diagonals.Clear();
        for (int i = 0; i < _candidates.Count; i++)
        for (int j = i + 1; j < _candidates.Count; j++)
        {
            var a = _candidates[i];
            var b = _candidates[j];
            if (a.Faint && b.Faint) continue;
            int dx = b.X - a.X, dy = b.Y - a.Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 28 || length > MaxDiagonal) continue;
            var d = new Diagonal(i, j, (a.X + b.X) / 2, (a.Y + b.Y) / 2, dx, dy, length, a.Faint || b.Faint);
            if (!fits(d)) continue;
            // Large capital-ship boxes (350-850 px) exhibit 8-15 px 3D perspective foreshortening between diagonal midpoints.
            int centerTol = Math.Clamp((int)(length * 0.035), 5, 18);
            foreach (var other in _diagonals)
            {
                // Four separate corners, up to one faint, must form equal diagonals around one midpoint
                // with a plausible ship-box aspect ratio (|cos| <= 0.75 => aspect <= ~2.65:1, rejecting
                // skinny vertical false rectangles formed with stray specks above a ship).
                if (i == other.First || i == other.Second || j == other.First || j == other.Second ||
                    (d.Faint && other.Faint) || Math.Abs(d.X - other.X) > centerTol || Math.Abs(d.Y - other.Y) > centerTol ||
                    Math.Abs(length - other.Length) > length * 0.25 ||
                    Math.Abs(dx * other.Dx + dy * other.Dy) > length * other.Length * 0.75) continue;
                var box = new Box((d.X + other.X) / 2, (d.Y + other.Y) / 2, (length + other.Length) / 2);
                if (found is { } old && DifferentCenters(old, box)) return false;
                found = box;
            }
            _diagonals.Add(d);
            if (_diagonals.Count > 256) return false;
        }
        return true;
    }

    private static bool DifferentCenters(Box a, Box b) => Math.Abs(a.X - b.X) > 10 || Math.Abs(a.Y - b.Y) > 10;

    public (int X, int Y)? MatchNameplate(int x, int y, int width)
    {
        if (_labels.Count > 64) return null;
        Label? closest = null;
        int best = 48 * 48;
        foreach (var line in _labels)
        {
            int dx = line.X - x, dy = line.Y - y, distance = dx * dx + dy * dy;
            if (distance > best || Math.Abs(line.Right - line.Left - width) > 10) continue;
            // A name has no line immediately above it. Its range row may be under the gun-count display.
            if (_labels.Exists(other => Math.Abs(other.X - line.X) <= 36 && line.Y - other.Y is >= 12 and <= 25)) continue;
            best = distance;
            closest = line;
        }
        return closest is { } name ? (name.X, name.Y) : null;
    }

    private void JoinLabelWords()
    {
        // A space or a sight bar crossing the text splits one nameplate into separate
        // components. Use the center of the whole line to match its ship box.
        _labels.Sort((a, b) => a.Left.CompareTo(b.Left));
        for (int i = 0; i < _labels.Count; i++)
        {
            var line = _labels[i];
            for (int j = i + 1; j < _labels.Count; j++)
            {
                var word = _labels[j];
                if (word.Left > line.Right + 12) break;
                if (Math.Abs(word.Y - line.Y) > 3) continue;
                line = line with { Right = Math.Max(line.Right, word.Right), Ink = line.Ink + word.Ink };
                _labels.RemoveAt(j--);
            }
            _labels[i] = line;
        }
        _labels.RemoveAll(line => line.Right - line.Left is < 32 or > 220 || line.Ink < 75);
    }

    private void CollectMark(int first, int stride)
    {
        int head = 0, tail = 1, total = 0;
        long sumX = 0, sumY = 0;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = 0, maxY = 0;
        _counts[first] = -_counts[first];
        _queue[0] = first;
        while (head < tail)
        {
            var i = _queue[head++];
            int count = -_counts[i], x = (i % stride - 1) * Cell, y = (i / stride - 1) * Cell;
            // Leave visited cells marked until their component has been traversed.
            total += count;
            sumX += (long)(x + Cell / 2) * count;
            sumY += (long)(y + Cell / 2) * count;
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                var next = i + dy * stride + dx;
                if (_counts[next] <= 0) continue;
                _counts[next] = -_counts[next];
                _queue[tail++] = next;
            }
        }
        for (int n = 0; n < tail; n++) _counts[_queue[n]] = 0;
        int w = maxX - minX + Cell, h = maxY - minY + Cell;
        var mark = new Mark((int)(sumX / total), (int)(sumY / total), total < 7);
        if (w is >= 8 and <= 220 && h is >= 6 and <= 24 && total >= 16)
            _labels.Add(new(minX, maxX + Cell, mark.Y, total));
        if (w <= 28 && h <= 28 && w + h >= 12 && total is >= 4 and <= 160) _corners.Add(mark);
    }
}
