namespace StarCitizen.Crewmate.Core;

public sealed partial class TurretHud
{
    // Follow the two parts of a previously confirmed direction marker as they rotate
    // around the game's HUD. A match always needs fresh pixels from both parts.
    private sealed class ArrowAppearance
    {
        private const int Travel = 24;
        private const int Orbit = 126;
        private const int RadiusTolerance = 2;
        private const int RadiiPerAngle = RadiusTolerance * 2 + 1;
        private const int PointerSamples = 56;
        private static readonly int[][] Offsets = Enumerable.Range(0, 360).Select(SampleOffsets).ToArray();
        private static readonly Point[] OrbitCenters = (from angle in Enumerable.Range(0, 360)
            from radius in Enumerable.Range(Orbit - RadiusTolerance, RadiiPerAngle)
            select OnOrbit(angle, radius)).ToArray();
        // Sampled across and then outward along the red HUD marker when the tip
        // nearly touches its box. Intensities are relative to the local mean during matching.
        private static readonly float[] CompactRed =
        [
            // Pyramid
            0, 37, 66,  67,  44, 12, 0,
            4, 21, 134, 151, 131, 15, 0,
            0, 18, 43,  150, 46, 11, 0,
            0, 3,  14,  115, 21, 1,  0,
            0, 0,  2,   8,   2,  0,  0,
            0, 0,  0,   0,   1,  0,  0,
            0, 0,  0,   0,   0,  0,  0,
            0, 0,  0,   0,   0,  0,  0,
            // Box
            0, 0, 0,   0,  0,  0,  0,  0, 0,
            0, 0, 0,   0,  0,  0,  0,  0, 0,
            0, 0, 0,   0,  0,  0,  0,  0, 0,
            0, 0, 0,   1,  1,  0,  0,  0, 0,
            0, 0, 0,   23, 42, 22, 1,  0, 0,
            0, 2, 24,  17, 36, 35, 20, 0, 0,
            0, 0, 117, 49, 39, 55, 23, 2, 0,
            0, 0, 37,  66, 67, 44, 12, 0, 0,
        ];
        private static readonly double CompactPointerEnergy = Center(CompactRed.AsSpan(0, PointerSamples));
        private static readonly double CompactBoxEnergy = Center(CompactRed.AsSpan(PointerSamples));
        private readonly float[] _reference = new float[Offsets[0].Length];
        private readonly short[] _ink = new short[Size * Size];
        private double _pointerEnergy, _boxEnergy;
        private Point _position;
        private long? _time;
        private TargetMarkerColor _color;
        private bool _large;
        public bool Confirmed { get; private set; }

        public void Clear() => (_time, Confirmed) = (null, false);

        public bool Current(TargetMarkerColor? color, long? time, bool large) =>
            _time.HasValue && time.HasValue && color == _color && large == _large && Recent(_time, time);

        public bool Near(Point point, TargetMarkerColor? color, long? time, bool large) =>
            Current(color, time, large) && DistanceSquared(_position, point) <= Travel * Travel;

        public void Follow(Point point, long time) => (_position, _time, Confirmed) = (point, time, true);

        public void Remember(ReadOnlySpan<int> pixels, Point point, long time, TargetMarkerColor color, bool large, bool confirmed)
        {
            int angle = Angle(point.X - Middle, point.Y - Middle);
            (_position, _time, _color, _large) = (OrbitCenters[angle * RadiiPerAngle + RadiusTolerance], time, color, large);
            Confirmed = confirmed;
            ReadInk(pixels, _position, 32, color);
            var offsets = Offsets[angle];
            int origin = _position.Y * Size + _position.X;
            for (int i = 0; i < offsets.Length; i++) _reference[i] = Smoothed(origin + offsets[i]);
            _pointerEnergy = Center(_reference.AsSpan(0, PointerSamples));
            _boxEnergy = Center(_reference.AsSpan(PointerSamples));
        }

        public Point? Match(ReadOnlySpan<int> pixels)
        {
            if (_pointerEnergy < PointerSamples * 9 || _boxEnergy < (_reference.Length - PointerSamples) * 9) return null;
            ReadInk(pixels, _position, Travel + 32, _color);
            Point? best = null;
            double bestScore = 0.73;
            for (int y = _position.Y - Travel; y <= _position.Y + Travel; y++)
            for (int x = _position.X - Travel; x <= _position.X + Travel; x++)
            {
                var point = new Point(x, y);
                if (DistanceSquared(point, _position) > Travel * Travel) continue;
                int dx = x - Middle, dy = y - Middle, radiusSquared = dx * dx + dy * dy;
                if (radiusSquared < (Orbit - 4) * (Orbit - 4) || radiusSquared > (Orbit + 4) * (Orbit + 4)) continue;
                double score = Score(point, Angle(dx, dy), _reference, _pointerEnergy, _boxEnergy, _color);
                if (score <= bestScore) continue;
                best = point;
                bestScore = score;
            }
            return best;
        }

        public Point? FindCompactRed(ReadOnlySpan<int> pixels)
        {
            ReadInk(pixels, new(Middle, Middle), Orbit + 25, TargetMarkerColor.Red);
            Span<double> bearings = stackalloc double[360];
            bearings.Clear();
            Point? best = null;
            int bestAngle = 0;
            double bestScore = 0.76;
            for (int i = 0; i < OrbitCenters.Length; i++)
            {
                var point = OrbitCenters[i];
                int origin = point.Y * Size + point.X;
                if (_ink[origin] < RedArrowCore && _ink[origin - 1] < RedArrowCore && _ink[origin + 1] < RedArrowCore &&
                    _ink[origin - Size] < RedArrowCore && _ink[origin + Size] < RedArrowCore) continue;
                int angle = i / RadiiPerAngle;
                double score = Score(point, angle, CompactRed, CompactPointerEnergy, CompactBoxEnergy, TargetMarkerColor.Red);
                bearings[angle] = Math.Max(bearings[angle], score);
                if (score <= bestScore) continue;
                (best, bestAngle, bestScore) = (point, angle, score);
            }
            if (best is null) return null;
            for (int angle = 0; angle < bearings.Length; angle++)
            {
                int difference = Math.Abs(bestAngle - angle);
                if (difference > 10 && difference < 350 && bearings[angle] >= bestScore - 0.04) return null;
            }
            return best;
        }

        private double Score(Point point, int angle, float[] reference, double pointerEnergy, double boxEnergy, TargetMarkerColor color)
        {
            int origin = point.Y * Size + point.X;
            var offsets = Offsets[angle].AsSpan();
            int core = color == TargetMarkerColor.Red ? RedArrowCore : 110;
            double pointer = Similarity(origin, offsets[..PointerSamples], reference.AsSpan(0, PointerSamples), pointerEnergy, core);
            if (pointer < 0.65) return 0;
            double box = Similarity(origin, offsets[PointerSamples..], reference.AsSpan(PointerSamples), boxEnergy, core);
            return box >= 0.65 ? (pointer + box) / 2 : 0;
        }

        private void ReadInk(ReadOnlySpan<int> pixels, Point center, int half, TargetMarkerColor color)
        {
            for (int y = center.Y - half; y <= center.Y + half; y++)
            for (int x = center.X - half; x <= center.X + half; x++)
            {
                int i = y * Size + x;
                var (r, g, b) = Channels(pixels[i]);
                int min = Math.Min(r, Math.Min(g, b));
                _ink[i] = (short)(color == TargetMarkerColor.Red ? RedMarkerStrength(r, g, b)
                    : Math.Max(0, 2 * min - Math.Max(r, Math.Max(g, b))));
            }
        }

        private float Smoothed(int i) => (4 * _ink[i] + _ink[i - 1] + _ink[i + 1] + _ink[i - Size] + _ink[i + Size]) / 8f;

        // Normalized correlation makes the same HUD strokes comparable on dark sky and a lit planet.
        private double Similarity(int origin, ReadOnlySpan<int> offsets, ReadOnlySpan<float> reference, double energy, int coreStrength)
        {
            double sum = 0, sumSquares = 0, cross = 0;
            int cores = 0;
            for (int i = 0; i < offsets.Length; i++)
            {
                int index = origin + offsets[i];
                if (_ink[index] >= coreStrength) cores++;
                float value = Smoothed(index);
                sum += value;
                sumSquares += value * value;
                cross += value * reference[i];
            }
            double currentEnergy = sumSquares - sum * sum / offsets.Length;
            if (cores < 2 || currentEnergy < Math.Max(offsets.Length * 9, energy * 0.06)) return 0;
            return cross / Math.Sqrt(energy * currentEnergy);
        }

        private static double Center(Span<float> samples)
        {
            float mean = 0;
            foreach (var sample in samples) mean += sample;
            mean /= samples.Length;
            double energy = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] -= mean;
                energy += samples[i] * samples[i];
            }
            return energy;
        }

        private static int Angle(int dx, int dy) => ((int)Math.Round(Math.Atan2(dy, dx) * 180 / Math.PI) + 360) % 360;

        private static Point OnOrbit(int angle, int radius) => new(Middle + (int)Math.Round(radius * Math.Cos(angle * Math.PI / 180)),
            Middle + (int)Math.Round(radius * Math.Sin(angle * Math.PI / 180)));

        private static int[] SampleOffsets(int degrees)
        {
            double angle = degrees * Math.PI / 180, ux = Math.Cos(angle), uy = Math.Sin(angle);
            List<int> offsets = [];
            Add(-2, 12, 6);  // Pointed end of the HUD marker.
            Add(-16, -2, 8); // Inner box on the same bearing.
            return [.. offsets];

            void Add(int from, int to, int halfWidth)
            {
                for (int along = from; along <= to; along += 2)
                for (int across = -halfWidth; across <= halfWidth; across += 2)
                    offsets.Add((int)Math.Round(uy * along + ux * across) * Size + (int)Math.Round(ux * along - uy * across));
            }
        }
    }
}
