namespace StarCitizen.Crewmate.Core;

public sealed partial class TurretHud
{
    /// <summary>
    /// Locates the four inward-pointing neon-green auto-gimbal lock chevrons inside an active green firing ring.
    /// Runs in native capture pixels to stay sharp on both standard and enlarged sights.
    /// </summary>
    private sealed class GreenLockReticle
    {
        private const int MaxRadius = 80;
        private const int MaxSide = MaxRadius * 2 + 1;
        private readonly byte[] _mask = new byte[MaxSide * MaxSide];
        private readonly int[] _queue = new int[MaxSide * MaxSide];
        private readonly List<Blob> _blobs = [];

        private readonly record struct Blob(double X, double Y, int Pixels);

        public Point? Find(ReadOnlySpan<int> frame, int width, int height, Point sightCenter, double scale)
        {
            int innerRadius = Math.Min(MaxRadius, (int)Math.Round((RingRadius - 9) * scale));
            int left = sightCenter.X - innerRadius;
            int top = sightCenter.Y - innerRadius;
            int side = innerRadius * 2 + 1;
            if (left < 6 || top < 6 || left + side + 6 >= width || top + side + 6 >= height) return null;

            int radiusSquared = innerRadius * innerRadius;
            Array.Clear(_mask, 0, side * side);
            int totalGreen = 0;
            for (int v = 0; v < side; v++)
            {
                int dy = v - innerRadius;
                int rowOffset = (top + v) * width + left;
                int maskRow = v * side;
                for (int u = 0; u < side; u++)
                {
                    int dx = u - innerRadius;
                    if (dx * dx + dy * dy > radiusSquared) continue;
                    int i = rowOffset + u;
                    int pixel = frame[i];
                    var (r, g, b) = Channels(pixel);
                    if (g < 145) continue;
                    int excess = g - Math.Max(r, b);
                    if (excess < 40 || g - r < 55) continue;
                    // Reject green-tinted scenery or nebulae by requiring strong local contrast on at least one axis.
                    int bgH = Math.Max(GreenExcess(frame[i - 6]), GreenExcess(frame[i + 6]));
                    int bgV = Math.Max(GreenExcess(frame[i - 6 * width]), GreenExcess(frame[i + 6 * width]));
                    if (excess < Math.Min(bgH, bgV) + 28) continue;
                    _mask[maskRow + u] = 1;
                    totalGreen++;
                }
            }

            // A green lock reticle has 3-4 compact chevrons (roughly 16-360 px total), never an empty or flooded disk.
            if (totalGreen < 12 || totalGreen > 600) return null;

            _blobs.Clear();
            int maxSpan = (int)Math.Ceiling(26 * scale);
            for (int v = 0; v < side; v++)
            for (int u = 0; u < side; u++)
            {
                int seed = v * side + u;
                if (_mask[seed] != 1) continue;
                var blob = CollectBlob(seed, side, maxSpan);
                if (blob.HasValue)
                {
                    _blobs.Add(blob.Value);
                    if (_blobs.Count > 24) return null;
                }
            }

            if (_blobs.Count < 3) return null;
            return MatchSymmetricCross(left, top, scale);
        }

        private Blob? CollectBlob(int seed, int side, int maxSpan)
        {
            int head = 0, tail = 1;
            _mask[seed] = 2;
            _queue[0] = seed;
            double sumX = 0, sumY = 0;
            int minX = seed % side, maxX = minX, minY = seed / side, maxY = minY;
            while (head < tail)
            {
                int current = _queue[head++];
                int x = current % side, y = current / side;
                sumX += x;
                sumY += y;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                // Bridge up to 3 pixels so double-chevrons (>> / <<) merge into one clean chevron component.
                int y0 = Math.Max(0, y - 3), y1 = Math.Min(side - 1, y + 3);
                int x0 = Math.Max(0, x - 3), x1 = Math.Min(side - 1, x + 3);
                for (int ny = y0; ny <= y1; ny++)
                for (int nx = x0; nx <= x1; nx++)
                {
                    int next = ny * side + nx;
                    if (_mask[next] != 1) continue;
                    _mask[next] = 2;
                    _queue[tail++] = next;
                }
            }
            if (tail < 3 || tail > 160 || maxX - minX > maxSpan || maxY - minY > maxSpan) return null;
            return new Blob(sumX / tail, sumY / tail, tail);
        }

        private Point? MatchSymmetricCross(int left, int top, double scale)
        {
            double minRadius = 6.0;
            double maxRadius = 28.0 * scale;
            (double X, double Y)? best = null;
            double bestScore = 0;
            bool ambiguous = false;

            for (int i = 0; i < _blobs.Count; i++)
            for (int j = i + 1; j < _blobs.Count; j++)
            {
                var a = _blobs[i];
                var b = _blobs[j];
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double span = Math.Sqrt(dx * dx + dy * dy);
                double radius = span / 2;
                if (radius < minRadius || radius > maxRadius) continue;

                double mx = (a.X + b.X) / 2, my = (a.Y + b.Y) / 2;
                int bestLeft = -1, bestRight = -1;
                double leftErr = double.MaxValue, rightErr = double.MaxValue;
                double radiusTol = Math.Max(6.0, radius * 0.45);

                for (int k = 0; k < _blobs.Count; k++)
                {
                    if (k == i || k == j) continue;
                    var c = _blobs[k];
                    double vx = c.X - mx, vy = c.Y - my;
                    double r = Math.Sqrt(vx * vx + vy * vy);
                    if (Math.Abs(r - radius) > radiusTol) continue;
                    double cos = Math.Abs(vx * dx + vy * dy) / (r * span);
                    if (cos > 0.45) continue;
                    double err = Math.Abs(r - radius) / radius + cos;
                    double cross = dx * vy - dy * vx;
                    if (cross > 0)
                    {
                        if (err < leftErr) { leftErr = err; bestLeft = k; }
                    }
                    else
                    {
                        if (err < rightErr) { rightErr = err; bestRight = k; }
                    }
                }

                if (bestLeft < 0 && bestRight < 0) continue;

                bool allFour = bestLeft >= 0 && bestRight >= 0;
                double cx, cy;
                int pixels = a.Pixels + b.Pixels;
                double fitError;
                if (allFour)
                {
                    var c1 = _blobs[bestLeft];
                    var c2 = _blobs[bestRight];
                    // Ensure the orthogonal pair is also symmetric around the same center.
                    double omx = (c1.X + c2.X) / 2, omy = (c1.Y + c2.Y) / 2;
                    if ((omx - mx) * (omx - mx) + (omy - my) * (omy - my) > radiusTol * radiusTol) continue;
                    cx = (mx + omx) / 2;
                    cy = (my + omy) / 2;
                    pixels += c1.Pixels + c2.Pixels;
                    fitError = (leftErr + rightErr) / 2;
                }
                else
                {
                    var c = _blobs[bestLeft >= 0 ? bestLeft : bestRight];
                    cx = mx;
                    cy = my;
                    pixels += c.Pixels;
                    fitError = bestLeft >= 0 ? leftErr : rightErr;
                }

                // Prefer 4-chevron matches strongly over 3-chevron subsets, then stronger ink & tighter symmetry.
                double score = (allFour ? 1000.0 : 200.0) + Math.Min(pixels, 150) - fitError * 80.0;
                if (score > bestScore)
                {
                    if (best is { } prev && ((prev.X - cx) * (prev.X - cx) + (prev.Y - cy) * (prev.Y - cy) > 16 * 16) &&
                        Math.Abs(score - bestScore) < 120)
                        ambiguous = true;
                    else
                        ambiguous = false;
                    best = (cx, cy);
                    bestScore = score;
                }
                else if (best is { } current && ((current.X - cx) * (current.X - cx) + (current.Y - cy) * (current.Y - cy) > 16 * 16) &&
                    bestScore - score < 120)
                {
                    ambiguous = true;
                }
            }

            if (ambiguous || best is not { } hit) return null;
            return new Point(left + (int)Math.Round(hit.X), top + (int)Math.Round(hit.Y));
        }
    }
}
