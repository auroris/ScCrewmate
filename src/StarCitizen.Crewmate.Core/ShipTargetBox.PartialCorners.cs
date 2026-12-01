namespace StarCitizen.Crewmate.Core;

internal sealed partial class ShipTargetBox
{
    // The native-pixel red ship marker has four outward-facing chevrons. A HUD bar
    // can split a chevron into several components or join it to a passing tracer.
    private const int PatchStride = 192, MaxTipRadius = 42;
    private readonly byte[] _redPatch = new byte[PatchStride * PatchStride];
    private readonly byte[] _nearRed = new byte[PatchStride * PatchStride];
    private readonly List<Chevron> _tips = [];
    private readonly record struct Chevron(int X, int Y, Pattern Facing, int Score);
    private sealed record Pattern(double X, double Y, int[] Left, int[] Right, int[] Outside);

    private static readonly Pattern[] TipPatterns = Enumerable.Range(0, 16).Select(i =>
    {
        double x = Math.Cos(i * Math.Tau / 16), y = Math.Sin(i * Math.Tau / 16);
        int Offset(int outward, int across) => (int)Math.Round(y * outward + x * across) * PatchStride
            + (int)Math.Round(x * outward - y * across);
        int[] Wing(int side) => [Offset(-2, side * 2), Offset(-4, side * 4), Offset(-6, side * 6)];
        return new Pattern(x, y, Wing(-1), Wing(1), [Offset(3, 0), Offset(2, -5), Offset(2, 5)]);
    }).ToArray();

    private static bool HasLetterStrokes(ReadOnlySpan<int> frame, int width, int height, Label line, bool requireRedText = false)
    {
        int rows = 0;
        for (int y = Math.Max(0, line.Y - 5); y <= Math.Min(height - 1, line.Y + 5); y++)
        {
            int run = 0, strokes = 0;
            for (int x = Math.Max(0, line.Left); x < Math.Min(width, line.Right); x++)
            {
                int pixel = frame[y * width + x], g = pixel >> 8 & 255, b = pixel & 255;
                int r = pixel >> 16 & 255;
                if (g <= b + 10 && TurretHud.IsTargetPixel(pixel, TargetMarkerColor.Red) &&
                    (!requireRedText || (r >= 110 && r >= 2 * Math.Max(g, b)))) run++;
                else
                {
                    if (run is >= 1 and <= 5) strokes++;
                    run = 0;
                }
            }
            if (strokes >= 4 && ++rows >= 3) return true;
        }
        return false;
    }

    public Box? FindPartialNamed(ReadOnlySpan<int> frame, int width, int height)
    {
        if (_labels.Count > 64) return null;
        Box? found = null;
        Label name = default;
        foreach (var range in _labels)
        {
            if (InInstrumentPanel(range.X, range.Y, width, height) || !HasLetterStrokes(frame, width, height, range, requireRedText: true)) continue;
            // A muzzle flash can merge the upper text with the sight. The range still
            // anchors the search, provided the name's letter strokes are visible above it.
            var plate = range with { Y = range.Y - 18 };
            int nameIndex = _labels.FindIndex(line => Math.Abs(line.Y - (range.Y - 18)) <= 4 &&
                Math.Abs(line.X - range.X) <= 24);
            if (nameIndex >= 0) plate = _labels[nameIndex];
            if (!HasLetterStrokes(frame, width, height, plate, requireRedText: true)) continue;
            var box = FindPartialCorners(frame, width, height, plate.X, plate.Y - 78, 6, 36);
            if (box is not { } candidate) continue;
            if (found.HasValue && DifferentCenters(found.Value, candidate)) return null;
            found = candidate;
            name = plate;
        }
        if (found.HasValue) Nameplate = (name.X, name.Y, name.Right - name.Left);
        return found;
    }

    public Box? FindPartialNear(ReadOnlySpan<int> frame, int width, int height, Box expected) =>
        FindPartialCorners(frame, width, height, expected.X, expected.Y, 14, 14, expected.Diagonal);

    private Box? FindPartialCorners(ReadOnlySpan<int> frame, int width, int height, int x, int y,
        int travelX, int travelY, double? previousSize = null)
    {
        const int margin = MaxTipRadius + 12;
        int left = Math.Max(0, x - travelX - margin), top = Math.Max(0, y - travelY - margin);
        int w = Math.Min(width, x + travelX + margin + 1) - left, h = Math.Min(height, y + travelY + margin + 1) - top;
        if (w < 23 || h < 23) return null;
        Array.Clear(_redPatch, 0, h * PatchStride);
        Array.Clear(_nearRed, 0, h * PatchStride);
        for (int v = 1; v < h - 1; v++)
        for (int u = 1; u < w - 1; u++)
        {
            int pixel = frame[(top + v) * width + left + u], r = pixel >> 16 & 255, g = pixel >> 8 & 255, b = pixel & 255;
            if (r < 54 || r <= g + 14 || r <= b + 12 || g > b + 14) continue;
            int at = v * PatchStride + u;
            _redPatch[at] = 1;
            for (int row = at - PatchStride; row <= at + PatchStride; row += PatchStride)
                _nearRed[row - 1] = _nearRed[row] = _nearRed[row + 1] = 1;
        }
        _tips.Clear();
        for (int v = 11; v < h - 11; v++)
        for (int u = 11; u < w - 11; u++)
        {
            int at = v * PatchStride + u;
            if (_nearRed[at] == 0) continue;
            // A thick sight bar has corners of its own. A bracket tip has only
            // two thin outlines in this patch, even when its apex is covered.
            int ink = 0;
            for (int row = at - 7 * PatchStride; row <= at + 7 * PatchStride; row += PatchStride)
                for (int off = -7; off <= 7; off++) ink += _redPatch[row + off];
            if (ink > 55) continue;
            foreach (var facing in TipPatterns)
            {
                // The tip faces away from the ship. Discard lettering and other edges
                // whose inward ray cannot reach the candidate center region.
                double mx = left + u - x - 27 * facing.X, my = top + v - y - 27 * facing.Y;
                if (Math.Abs(mx) > travelX + 18 || Math.Abs(my) > travelY + 18) continue;
                if (_nearRed[at + facing.Outside[0]] + _nearRed[at + facing.Outside[1]] + _nearRed[at + facing.Outside[2]] > 1) continue;
                int a = WingScore(at, facing.Left), b = WingScore(at, facing.Right);
                if (a < 2 || b < 2 || a + b < 5) continue;
                var tip = new Chevron(left + u, top + v, facing, a + b + _redPatch[at]);
                RememberTip(tip);
                if (_tips.Count > 120) return null;
            }
        }

        return MatchOpposingTips(x, y, travelX, travelY, previousSize);
    }

    private Box? MatchOpposingTips(int x, int y, int travelX, int travelY, double? previousSize)
    {
        Box? best = null;
        int bestScore = 0;
        bool ambiguous = false;
        foreach (var a in _tips)
        foreach (var b in _tips)
        {
            if (b.Y < a.Y || (b.Y == a.Y && b.X <= a.X)) continue;
            int cx = (a.X + b.X) / 2, cy = (a.Y + b.Y) / 2;
            if (Math.Abs(cx - x) > travelX || Math.Abs(cy - y) > travelY) continue;
            double dx = a.X - b.X, dy = a.Y - b.Y, length = Math.Sqrt(dx * dx + dy * dy);
            if (length is < 27 or > 2 * MaxTipRadius || (previousSize is { } size && Math.Abs(length - size) > size * 0.4)) continue;
            if (dx * a.Facing.X + dy * a.Facing.Y < length * 0.85 ||
                dx * b.Facing.X + dy * b.Facing.Y > -length * 0.85) continue;
            int leftScore = 0, rightScore = 0;
            foreach (var c in _tips)
            {
                double vx = c.X - cx, vy = c.Y - cy, r = Math.Sqrt(vx * vx + vy * vy);
                if (r < length * 0.28 || r > length * 0.86 || Math.Abs(vx * dx + vy * dy) > r * length * 0.5 ||
                    vx * c.Facing.X + vy * c.Facing.Y < r * 0.85) continue;
                if (dx * vy - dy * vx < 0) leftScore = Math.Max(leftScore, c.Score);
                else rightScore = Math.Max(rightScore, c.Score);
            }
            // Three tips and fresh lettering locate a named ship. Searching from
            // its previous position alone needs evidence on both remaining sides.
            if (leftScore + rightScore == 0 || (previousSize.HasValue && (leftScore == 0 || rightScore == 0))) continue;
            int score = a.Score + b.Score + leftScore + rightScore;
            var candidate = new Box(cx, cy, length);
            if (score > bestScore) { best = candidate; bestScore = score; ambiguous = false; }
            else if (score == bestScore && best is { } other && DifferentCenters(other, candidate)) ambiguous = true;
        }
        return ambiguous ? null : best;
    }

    private int WingScore(int at, int[] wing) => _nearRed[at + wing[0]] + _nearRed[at + wing[1]] + _nearRed[at + wing[2]];

    private void RememberTip(Chevron tip)
    {
        for (int i = 0; i < _tips.Count; i++)
        {
            var old = _tips[i];
            if (Math.Abs(tip.X - old.X) > 4 || Math.Abs(tip.Y - old.Y) > 4 ||
                old.Facing.X * tip.Facing.X + old.Facing.Y * tip.Facing.Y < 0.8) continue;
            if (tip.Score > old.Score) _tips[i] = tip;
            return;
        }
        _tips.Add(tip);
    }
}
