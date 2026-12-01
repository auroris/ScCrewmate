using System.Numerics;

namespace StarCitizen.Crewmate.Core;

internal sealed partial class ShipTargetBox
{
    // Native capture pixels. The normal reader supplies the previous measured box and its size.
    internal sealed class CornerContinuation
    {
        private const int Side = 288;
        private const int CenterTolerance = 14;
        private readonly ShipTargetBox _reader = new();
        private readonly int[] _crop = new int[Side * Side];
        private readonly List<Complex> _marks = [];
        private readonly List<Shape> _shapes = [];
        private static readonly double MinCosine = Math.Cos(20 * Math.PI / 180);

        // The first diagonal and the third corner were observed. The fourth may have been covered.
        private readonly record struct Shape(Complex Arm, Complex Third, bool SawFourth)
        {
            public Complex Corner(int i) => i switch { 0 => Arm, 1 => -Arm, 2 => Third, _ => -Third };
        }

        /// <summary>Forgets the remembered corner shapes so they cannot continue a box measured another way.</summary>
        public void Clear() => _shapes.Clear();

        public void Remember(ReadOnlySpan<int> frame, int width, int height, TargetMarkerColor color, Box box)
        {
            _shapes.Clear();
            double radius = box.Diagonal / 2;
            if (radius is < 14 or > 140) return;
            ReadMarks(frame, width, height, color, box.X, box.Y, radius);
            for (int i = 0; i < _marks.Count; i++)
            for (int j = i + 1; j < _marks.Count; j++)
            {
                var middle = (_marks[i] + _marks[j]) / 2;
                var arm = (_marks[j] - _marks[i]) / 2;
                double r = arm.Magnitude, tolerance = Math.Max(4.5, 0.12 * r);
                if (middle.Magnitude > CenterTolerance || Math.Abs(r - radius) > Math.Max(4, radius * 0.12)) continue;
                foreach (var mark in _marks)
                {
                    var third = mark - middle;
                    if (Math.Abs(third.Magnitude - r) > tolerance ||
                        Math.Abs((third / arm).Real) >= 0.92 * third.Magnitude / r) continue;
                    bool fourth = NearMark(middle - third, tolerance);
                    _shapes.Add(new(arm, third, fourth));
                }
            }
        }

        public Box? Find(ReadOnlySpan<int> frame, int width, int height, TargetMarkerColor color, Box expected)
        {
            if (_shapes.Count == 0 || expected.X < 0 || expected.Y < 0 || expected.X >= width || expected.Y >= height)
                return null;
            ReadMarks(frame, width, height, color, expected.X, expected.Y, expected.Diagonal / 2);
            return MatchPairs(expected, diagonal: true) ?? MatchPairs(expected, diagonal: false);
        }

        private Box? MatchPairs(Box expected, bool diagonal)
        {
            Complex? first = null, best = null;
            double diameter = 0;
            foreach (var shape in _shapes)
            for (int i = 0; i < _marks.Count; i++)
            for (int j = i + 1; j < _marks.Count; j++)
            for (int a = 0; a < 4; a++)
            for (int b = 0; b < 4; b++)
            {
                if (a == b || (diagonal ? a >= 2 || b >= 2 : a / 2 == b / 2)) continue;
                // A pair of current glyphs can be a side or a diagonal. Its complex ratio gives
                // the scale and roll since the last measurement; translating either endpoint gives the center.
                var alignment = (_marks[j] - _marks[i]) / (shape.Corner(b) - shape.Corner(a));
                double scale = alignment.Magnitude;
                if (scale is < 0.80 or > 1.25 || alignment.Real < MinCosine * scale) continue;
                var center = _marks[i] - alignment * shape.Corner(a);
                if (center.Magnitude > CenterTolerance) continue;
                double radius = shape.Arm.Magnitude * scale;
                if (!shape.SawFourth && a != 3 && b != 3 &&
                    !NearMark(center + alignment * shape.Corner(3), Math.Max(4.5, 0.12 * radius), i, j)) continue;
                if (first is { } previous && (previous - center).Magnitude > 10) return null;
                first ??= center;
                if (best is null || center.Magnitude < best.Value.Magnitude)
                    (best, diameter) = (center, 2 * radius);
            }
            return best is { } offset
                ? new Box(expected.X + (int)Math.Round(offset.Real), expected.Y + (int)Math.Round(offset.Imaginary), diameter)
                : null;
        }

        private bool NearMark(Complex point, double tolerance, int skipA = -1, int skipB = -1)
        {
            for (int i = 0; i < _marks.Count; i++)
                if (i != skipA && i != skipB && (_marks[i] - point).Magnitude <= tolerance) return true;
            return false;
        }

        private void ReadMarks(ReadOnlySpan<int> frame, int width, int height, TargetMarkerColor color,
            int x, int y, double radius)
        {
            _marks.Clear();
            int left = Math.Clamp(x - Side / 2, 0, width - Side), top = Math.Clamp(y - Side / 2, 0, height - Side);
            for (int row = 0; row < Side; row++)
                frame.Slice((top + row) * width + left, Side).CopyTo(_crop.AsSpan(row * Side));
            if (!_reader.CollectComponents(_crop, Side, Side, color)) return;
            foreach (var mark in _reader._corners)
            {
                var offset = new Complex(left + mark.X - x, top + mark.Y - y);
                if (mark.Faint || Math.Abs(offset.Magnitude - radius) > CenterTolerance + radius * 0.25 ||
                    !HasCornerStrokes(_crop, Side, Side, mark, color, tracked: true)) continue;
                _marks.Add(offset);
                // Dense instrument text supplies too many competing pairs for a unique continuation.
                if (_marks.Count > 12) { _marks.Clear(); return; }
            }
        }
    }
}
