using System.Diagnostics;

namespace StarCitizen.Crewmate.Core;

public enum TargetCue { None, DirectionArrow, Brackets, Predicted, LockReticle }
public enum AimRing { Unseen, Idle, Green }
public enum TargetMarkerColor { Red, White }

/// <summary>Joystick corrections are relative to the moving sight. Positive Y points down on screen.</summary>
public readonly record struct TurretSight(TargetCue Cue, double X, double Y, AimRing Ring)
{
    public bool HasTarget => Cue is TargetCue.DirectionArrow or TargetCue.Brackets or TargetCue.LockReticle;
    public bool GreenRing => Ring == AimRing.Green;
    public bool TargetCentered { get; init; }
    public bool MatchedPreviousBox { get; init; }
    public bool TemporalBox { get; init; }
    public bool PanelConfirmedBox { get; init; }
    public bool SelectedContactVisible { get; init; }
    public bool NoTargetVisible { get; init; }
    public bool SightLimitReached { get; init; }
    public bool NeuralDetection { get; init; }
    public double SightScale { get; init; } = 1;
    public TargetMarkerColor? MarkerColor { get; init; }
    public (int X, int Y)? TargetOffset { get; init; }
    public (int X, int Y)? AimOffset { get; init; }
    public (int X, int Y)? SightOffset { get; init; }
    public long? CapturedAt { get; init; }
}

/// <summary>Reads the selected-target markers and central sight of a Star Citizen turret HUD at 1080p scale.</summary>
public sealed partial class TurretHud(
    TargetMarkerColor? selectedColor = null,
    INeuralHudDetector? neuralDetector = null,
    HudDetectionMode detectionMode = HudDetectionMode.Hybrid)
{
    public const int Size = 512;
    private const int Middle = Size / 2;
    private const int RingRadius = 57;
    private const double LargeSightScale = 1.6;
    private const int ExpandedLargeRingRadius = 98;
    private const double ExpandedSightRadius = ExpandedLargeRingRadius / LargeSightScale;
    private const double MaxPredictionAgeMs = 150;
    private const double TargetColorHoldMs = 2000;
    private static readonly double[] SightScales = [.. YoloCropHelper.SupportedSightScales];
    private readonly byte[] _markerPixels = new byte[Size * Size];
    private readonly int[] _centerPixels = new int[Size * Size];
    private double _sightScale = 1.0;
    private readonly ShipTargetBox _shipBox = new();
    private readonly ShipTargetBox.CornerContinuation _cornerContinuation = new();
    private readonly GreenLockReticle _greenLock = new();
    private readonly TargetTrackFilter _trackFilter = new(
        acquireConfidence: NeuralBracketAcquireConfidence,
        continueConfidence: NeuralBracketContinueConfidence,
        arrowAcquireConfidence: NeuralArrowAcquireConfidence,
        arrowContinueConfidence: NeuralArrowContinueConfidence);
    private long _lastFullBoxTime;
    private readonly List<Point> _left = [], _right = [], _bottom = [];
    private readonly List<(Point Position, int Score)> _arrows = [];
    private readonly ArrowAppearance _trackedArrow = new();

    internal readonly record struct Point(int X, int Y);
    private readonly record struct Viewport(int Width, int Height, double Scale)
    {
        public bool Large => Scale > 1.01;
        public Point ToSight(int x, int y) => new(Middle + (int)Math.Round((x - Width / 2) / Scale),
            Middle + (int)Math.Round((y - Height / 2) / Scale));
        public Point ToFrame(Point point) => new(Width / 2 + (int)Math.Round((point.X - Middle) * Scale),
            Height / 2 + (int)Math.Round((point.Y - Middle) * Scale));
    }
    private readonly record struct BoxReading(Point Center, double? Diagonal, (int X, int Y, int Width)? NameOffset, long Time);
    private readonly record struct MarkerReading(TurretSight Sight, Point Position, BoxReading? Measurement = null,
        bool NamedBox = false, bool MatchedArrow = false);
    private BoxReading? _previousBox, _lastBox;
    private long _lastPositionTime;
    private TargetMarkerColor? _lastColor;
    // Early-latched target color for the current engagement in auto mode; held until proven otherwise
    // (explicit NO TARGET, sustained absence, or a fresh authoritative opposite-color NamedBox).
    private TargetMarkerColor? _activeTargetColor;
    private long _activeTargetLastSeenAt;
    private SelectedContactPanel.Anchor _contactAnchor;
    private MarkerReading? _pendingMarker, _lastMarker;
    private (Point Center, double Scale, long Time)? _lastSight;
    // When the rule reader last saw the selected ship's nameplate. Neural boxes carry its offset only briefly.
    private long? _nameplateSeenAt;
    private TargetMarkerColor? EffectiveTargetColor => selectedColor ?? _activeTargetColor;
    private static readonly Point[] RingSamples = MakeRingSamples(RingRadius);
    private static readonly Point[] ExpandedSightSamples = MakeRingSamples(ExpandedSightRadius);
    private static readonly Dictionary<double, (Point[] Normal, Point[] Expanded)> ScaledRingSamples =
        SightScales.ToDictionary(
            s => s,
            s => (MakeRingSamples(RingRadius * s), MakeRingSamples(ExpandedSightRadius * s)));
    private static Point[] MakeRingSamples(double radius) => Enumerable.Range(0, 32)
        .Where(i => i % 8 != 0) // The four crosshair bars cover the circumference here.
        .Select(i => new Point((int)Math.Round(radius * Math.Cos(i * Math.Tau / 32)),
                               (int)Math.Round(radius * Math.Sin(i * Math.Tau / 32))))
        .ToArray();
    private readonly record struct RolledArm(int MidOffset, int InnerOffset, int OuterOffset, int PerpOffset);
    private static readonly RolledArm[][] RolledContrastBars = Enumerable.Range(0, 45).Select(angle =>
        Enumerable.Range(0, 4).Select(quarter =>
        {
            double rad = (angle * 2 + quarter * 90) * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            int mx = (int)Math.Round(51 * cos), my = (int)Math.Round(51 * sin);
            int ix = (int)Math.Round(44 * cos), iy = (int)Math.Round(44 * sin);
            int ox = (int)Math.Round(58 * cos), oy = (int)Math.Round(58 * sin);
            int px = (int)Math.Round(-6 * sin), py = (int)Math.Round(6 * cos);
            return new RolledArm(my * Size + mx, iy * Size + ix, oy * Size + ox, py * Size + px);
        }).ToArray()
    ).ToArray();

    public TurretSight Read(ReadOnlySpan<int> pixels) => Read(pixels, Size, Size);

    public TurretSight Read(ReadOnlySpan<int> frame, int width, int height, long? capturedAt = null)
    {
        if (width < Size || height < Size || frame.Length != (long)width * height)
            throw new ArgumentException("The HUD frame must contain the complete central sight.", nameof(frame));
        _shipBox.BeginFrame();
        var viewport = new Viewport(width, height, _sightScale);
        var pixels = PrepareCenter(frame, viewport);
        Point? prior = PriorSight(viewport, capturedAt);
        Point? center = pixels.IsEmpty ? null : LocateSight(pixels, _sightMaps, viewport, prior);
        if (center is null)
        {
            // Dynamic FOV / zoom turrets smoothly expand the sight ring between 1.0x and ~2.1x. While a recent
            // sight is tracked, probe the other scales only around its last position: an obscured frame stays
            // cheap and the probes cannot discard the track. Without a tracked sight, search each scale fully.
            foreach (var candidateScale in SightScales)
            {
                if (Math.Abs(candidateScale - _sightScale) < 0.01) continue;
                var candidateViewport = new Viewport(width, height, candidateScale);
                var candidatePixels = PrepareCenter(frame, candidateViewport);
                if (candidatePixels.IsEmpty) continue;
                var found = prior is { } tracked
                    ? LocateSightNear(candidatePixels, candidateViewport, Rescale(tracked, viewport, candidateViewport))
                    : LocateSight(candidatePixels, _sightMaps, candidateViewport, null);
                if (found is null) continue;
                _sightScale = candidateScale;
                viewport = candidateViewport;
                pixels = candidatePixels;
                center = found;
                break;
            }
        }
        if (center is not { } c)
        {
            ForgetMarkers(trackedSight: prior.HasValue);
            return default;
        }
        var sight = ReadNormalized(frame, viewport, pixels, c, capturedAt);
        if (!viewport.Large) return sight;
        // CSV positions stay in the original 1080p screenshot's pixel coordinates.
        double scale = viewport.Scale;
        return sight with { SightOffset = ToCapturePixels(sight.SightOffset, scale),
            TargetOffset = ToCapturePixels(sight.TargetOffset, scale), AimOffset = ToCapturePixels(sight.AimOffset, scale) };
    }

    /// <summary>Forgets every tracked marker, sight and color. Call when capture stops or the game window changes.</summary>
    public void Reset()
    {
        ClearActiveTarget();
        _lastSight = null;
        _contactAnchor = default;
        _lastFullSweepAt = 0;
    }

    private void ClearActiveTarget()
    {
        _lastBox = _previousBox = null;
        _pendingMarker = _lastMarker = null;
        _lastColor = null;
        _activeTargetColor = null;
        _activeTargetLastSeenAt = 0;
        _lastPositionTime = _lastFullBoxTime = 0;
        _nameplateSeenAt = null;
        _trackFilter.Reset();
        _trackedArrow.Clear();
        _cornerContinuation.Clear();
    }

    /// <summary>
    /// Samples the central 512x512 sight window at <paramref name="viewport"/>'s scale. Enlarged/zoomed turrets
    /// scale the sight ring, bars and direction pointer proportionally while the ship name, range text and four
    /// corners remain in the original capture. Returns an empty span when the frame is too small for that scale.
    /// </summary>
    private ReadOnlySpan<int> PrepareCenter(ReadOnlySpan<int> frame, Viewport viewport)
    {
        _sightMaps.Invalidate();
        int width = viewport.Width, height = viewport.Height;
        double scale = viewport.Scale;
        bool scaled = viewport.Large;
        int w = scaled ? (int)Math.Floor(width / scale) : width;
        int h = scaled ? (int)Math.Floor(height / scale) : height;
        if (w < Size || h < Size) return [];
        int left = (w - Size) / 2, top = (h - Size) / 2;
        if (scaled)
        {
            Span<int> sourceX = stackalloc int[Size];
            bool exactEightFifths = Math.Abs(scale - LargeSightScale) < 0.01;
            if (exactEightFifths)
            {
                for (int x = 0; x < Size; x++) sourceX[x] = ((left + x) * 8 + 4) / 5;
                for (int y = 0; y < Size; y++)
                {
                    int row = ((top + y) * 8 + 4) / 5 * width;
                    int dest = y * Size;
                    for (int x = 0; x < Size; x++)
                        _centerPixels[dest + x] = frame[row + sourceX[x]];
                }
            }
            else
            {
                // Sample symmetrically about the capture center, the same mapping as Viewport.ToFrame, so the sight
                // center lands on the capture center at every scale (flooring the crop shifted 1.85x by 2 pixels).
                for (int x = 0; x < Size; x++)
                    sourceX[x] = Math.Clamp(width / 2 + (int)Math.Round((x - Middle) * scale), 0, width - 1);
                for (int y = 0; y < Size; y++)
                {
                    int sy = Math.Clamp(height / 2 + (int)Math.Round((y - Middle) * scale), 0, height - 1);
                    int row = sy * width;
                    int dest = y * Size;
                    for (int x = 0; x < Size; x++)
                        _centerPixels[dest + x] = frame[row + sourceX[x]];
                }
            }
            return _centerPixels;
        }
        if (width == Size && height == Size) return frame;
        for (int y = 0; y < Size; y++)
            frame.Slice((top + y) * width + left, Size).CopyTo(_centerPixels.AsSpan(y * Size, Size));
        return _centerPixels;
    }

    private Point? PriorSight(Viewport viewport, long? capturedAt) =>
        _lastSight is { } trackedSight && Math.Abs(trackedSight.Scale - viewport.Scale) < 0.01 &&
        capturedAt.HasValue && Recent(trackedSight.Time, capturedAt) ? trackedSight.Center : null;

    private static Point Rescale(Point point, Viewport from, Viewport to)
    {
        var native = from.ToFrame(point);
        return to.ToSight(native.X, native.Y);
    }

    // Under joystick input the sight swings with the turret, well beyond its idle
    // position and its inner arcs can expand from 50 to 53 pixels. The direction
    // arrow continues to orbit the center of the viewport.
    private const int SightTravel = Middle - 70;

    private static Point? LocateSight(ReadOnlySpan<int> pixels, SightContrastMaps maps, Viewport viewport, Point? priorSight)
    {
        const int travel = SightTravel;
        int arcRadius = viewport.Large ? 47 : 50;
        // Strict local match first, then relaxed local continuity around the tracked sight
        // BEFORE searching the entire screen — prevents 1-frame jumps to distant cockpit clutter
        // and eliminates 1-frame Unseen dropouts when one bar or arc edge crosses an MFD bezel.
        Point? center = priorSight is { } near
            ? FindSightNear(pixels, viewport, near) ?? FindRelaxedSightNear(pixels, viewport, near)
            : null;
        center ??= FindSight(pixels, 28) ?? FindArcSight(pixels, 28, arcRadius)
            ?? FindSightWide(pixels, maps)
            ?? (viewport.Large ? FindSightWide(pixels, maps, expandedRing: true) : null)
            ?? FindArcSightWide(pixels, maps, arcRadius)
            ?? (arcRadius == 50 ? null : FindArcSightWide(pixels, maps, 50))
            ?? FindArcSightWide(pixels, maps, 53)
            ?? FindRolledSight(pixels, travel, viewport.Large);
        // When a canopy strut, bright cockpit LED, orange hull, or tracer momentarily obscures one of the four bars
        // or softens the outer ring on an already-tracked sight, keep lock with relaxed arcs anchored on it.
        if (center is null && priorSight is { } recent)
        {
            center = FindArcSightAround(pixels, recent, 28, travel, arcRadius, trackedContinuation: true)
                ?? (arcRadius == 50 ? null : FindArcSightAround(pixels, recent, 28, travel, 50, trackedContinuation: true))
                ?? FindArcSightAround(pixels, recent, 28, travel, 53, trackedContinuation: true);
        }
        return center;
    }

    /// <summary>
    /// Searches the neighbourhood of a tracked sight and the resting position at the viewport center, with the
    /// normal (not relaxed) checks. A turret seat change shows a resting sight; the full travel search waits
    /// until the tracked sight is no longer recent.
    /// </summary>
    private static Point? LocateSightNear(ReadOnlySpan<int> pixels, Viewport viewport, Point anchor) =>
        FindSightNear(pixels, viewport, anchor) ?? FindSight(pixels, 28) ?? FindArcSight(pixels, 28, viewport.Large ? 47 : 50);

    private static Point? FindSightNear(ReadOnlySpan<int> pixels, Viewport viewport, Point near)
    {
        const int travel = SightTravel;
        int arcRadius = viewport.Large ? 47 : 50;
        return FindSightAround(pixels, near, 28, travel)
            ?? (viewport.Large ? FindSightAround(pixels, near, 28, travel, expandedRing: true) : null)
            ?? FindArcSightAround(pixels, near, 28, travel, arcRadius)
            ?? (arcRadius == 50 ? null : FindArcSightAround(pixels, near, 28, travel))
            ?? FindArcSightAround(pixels, near, 28, travel, 53)
            ?? FindRolledSightAround(pixels, near, 28, travel, viewport.Large);
    }

    /// <summary>Relaxed continuity checks in a tighter window around a tracked sight: three bars, one arc side or three rolled arms.</summary>
    private static Point? FindRelaxedSightNear(ReadOnlySpan<int> pixels, Viewport viewport, Point near)
    {
        const int travel = SightTravel;
        int arcRadius = viewport.Large ? 47 : 50;
        return FindSightAround(pixels, near, 20, travel, minBars: 3)
            ?? (viewport.Large ? FindSightAround(pixels, near, 20, travel, expandedRing: true, minBars: 3) : null)
            ?? FindArcSightAround(pixels, near, 20, travel, arcRadius, trackedContinuation: true)
            ?? (arcRadius == 50 ? null : FindArcSightAround(pixels, near, 20, travel, 50, trackedContinuation: true))
            ?? FindArcSightAround(pixels, near, 20, travel, 53, trackedContinuation: true)
            ?? FindRolledSightAround(pixels, near, 20, travel, viewport.Large, minArms: 3);
    }

    /// <summary>No sight in this capture. A recent tracked sight keeps its position and the target track.</summary>
    private void ForgetMarkers(bool trackedSight)
    {
        _lastBox = _previousBox = null;
        _pendingMarker = _lastMarker = null;
        if (!trackedSight)
        {
            _lastSight = null;
            _trackFilter.Reset();
        }
        if (!_trackedArrow.Confirmed) _trackedArrow.Clear();
    }

    private static (int X, int Y)? ToCapturePixels((int X, int Y)? point, double scale) => point is { } p
        ? ((int)Math.Round(p.X * scale), (int)Math.Round(p.Y * scale)) : null;

    private TurretSight ReadNormalized(ReadOnlySpan<int> frame, Viewport viewport, ReadOnlySpan<int> pixels, Point c, long? capturedAt)
    {
        if (capturedAt is { } sightTime) _lastSight = (c, viewport.Scale, sightTime);
        if (_lastBox.HasValue && (capturedAt is not { } now || now <= _lastPositionTime ||
            Stopwatch.GetElapsedTime(_lastPositionTime, now).TotalMilliseconds > MaxPredictionAgeMs))
            _lastBox = _previousBox = null;
        ContactPanelState panelState = capturedAt.HasValue
            ? SelectedContactPanel.Read(frame, viewport.Width, viewport.Height, ref _contactAnchor)
            : ContactPanelState.Unknown;
        bool selectedContactVisible = false;
        bool noTargetVisible = false;
        if (capturedAt is { } panelTime)
        {
            if (panelState == ContactPanelState.Selected)
            {
                selectedContactVisible = true;
                if (_activeTargetColor.HasValue) _activeTargetLastSeenAt = panelTime;
            }
            else if (panelState == ContactPanelState.NoTarget)
            {
                noTargetVisible = true;
                ClearActiveTarget();
            }
            else if (_activeTargetColor.HasValue && _activeTargetLastSeenAt != 0 &&
                (panelTime < _activeTargetLastSeenAt ||
                 Stopwatch.GetElapsedTime(_activeTargetLastSeenAt, panelTime).TotalMilliseconds > TargetColorHoldMs))
            {
                _activeTargetColor = null;
                _activeTargetLastSeenAt = 0;
            }
        }
        var sight = new TurretSight
        {
            Ring = IsRingGreen(frame, viewport, c) ? AimRing.Green : AimRing.Idle,
            SelectedContactVisible = selectedContactVisible,
            NoTargetVisible = noTargetVisible,
            SightLimitReached = HasRedSightBars(pixels, c),
            SightOffset = (c.X - Middle, c.Y - Middle),
            SightScale = viewport.Scale,
            CapturedAt = capturedAt,
        };
        if (noTargetVisible) return sight;
        var pending = _pendingMarker;
        var last = _lastMarker;
        MarkerReading? candidate = null;
        bool withheld = false;

        // A failed neural detector drops YoloOnly to the rule reader. Its hybrid fallback retries the detector later.
        if (neuralDetector is not null && detectionMode == HudDetectionMode.YoloOnly && !NeuralDisabled)
        {
            candidate = ReadNeural(frame, viewport, pixels, c, sight, last, capturedAt);
            if (candidate is null && sight.GreenRing && capturedAt.HasValue &&
                ReadGreenLock(frame, viewport, c, sight, last, capturedAt) is { } locked)
            {
                candidate = locked;
                withheld = NeedsConfirmation(locked, last, capturedAt, viewport.Scale) && !AgreesWith(pending, locked);
            }
        }
        else
        {
            var preferred = EffectiveTargetColor ?? _lastColor ?? TargetMarkerColor.Red;
            bool contactPanel = sight.SelectedContactVisible;
            candidate = ReadMarkers(frame, viewport, pixels, c, sight, preferred, contactPanel);
            if (!selectedColor.HasValue && (candidate is null || (_lastColor is null && !candidate.Value.NamedBox &&
                candidate.Value.Sight.Cue != TargetCue.DirectionArrow)))
            {
                var other = preferred == TargetMarkerColor.Red ? TargetMarkerColor.White : TargetMarkerColor.Red;
                var alternate = ReadMarkers(frame, viewport, pixels, c, sight, other, contactPanel);
                // In auto mode, rules may prove an opposite-color target switch via an authoritative NamedBox
                // or two consecutive agreeing opposite-color sightings (enforced by NeedsConfirmation + AgreesWith).
                if (candidate is null || alternate is { NamedBox: true }) candidate = alternate;
            }
            withheld = candidate is { } proposed && NeedsConfirmation(proposed, last, capturedAt, viewport.Scale) &&
                !AgreesWith(pending, proposed);
            if (last is { Sight.Cue: TargetCue.Brackets or TargetCue.Predicted or TargetCue.LockReticle } &&
                (candidate is null || (candidate.Value.Sight.MarkerColor == _lastColor &&
                (candidate.Value.Sight.Cue != TargetCue.Brackets || (withheld && !candidate.Value.NamedBox)))) &&
                RecoverBox(frame, viewport, c, sight, contactPanel) is { } recovered)
            {
                candidate = recovered;
                withheld = false;
            }
            if ((candidate is null || withheld) && sight.GreenRing && capturedAt.HasValue &&
                ReadGreenLock(frame, viewport, c, sight, last, capturedAt) is { } locked)
            {
                candidate = locked;
                withheld = NeedsConfirmation(locked, last, capturedAt, viewport.Scale) && !AgreesWith(pending, locked);
            }
            // Hybrid fallback: when rule-based misses or withholds, invoke the native 512x512 moving-crop YOLO detector.
            // A withheld rule reading is a jump, a green-ring jump, a color change or a first weak sighting. YOLO may
            // settle it at once only by continuing the confirmed marker; any other change still waits for agreement.
            if ((candidate is null || withheld) && neuralDetector is not null && detectionMode != HudDetectionMode.RulesOnly &&
                ReadNeural(frame, viewport, pixels, c, sight, last, capturedAt) is { } neuralHit &&
                (!withheld || ContinuesMarker(last, neuralHit, capturedAt)))
            {
                candidate = neuralHit;
                withheld = false;
            }
        }
        _pendingMarker = _lastMarker = null;
        if (candidate is not { } marker)
        {
            _lastBox = _previousBox = null;
            if (!_trackedArrow.Confirmed) _trackedArrow.Clear();
            return sight;
        }
        bool changingColor = _lastColor.HasValue && marker.Sight.MarkerColor != _lastColor;
        if (withheld)
        {
            // The next capture can corroborate this first complete icon by its
            // appearance as it turns. A pending bearing never steers on its own.
            if (marker.Sight.Cue == TargetCue.DirectionArrow && !marker.MatchedArrow && capturedAt is { } stamp &&
                marker.Sight.MarkerColor is { } pendingColor &&
                !(_trackedArrow.Confirmed && _trackedArrow.Current(pendingColor, stamp, viewport.Large)))
                _trackedArrow.Remember(pixels, marker.Position, stamp, pendingColor, viewport.Large, confirmed: false);
            _pendingMarker = marker;
            _lastMarker = last;
            _lastBox = _previousBox = null;
            return sight;
        }
        if (marker.Measurement is { } measurement)
        {
            _previousBox = changingColor ? null : _lastBox;
            _lastBox = measurement;
            if (!marker.Sight.TemporalBox && marker.Sight.Cue != TargetCue.LockReticle) _lastFullBoxTime = measurement.Time;
            if (marker.Sight.NeuralDetection)
            {
                // Corner shapes from an earlier rule measurement no longer describe the box YOLO is following.
                _cornerContinuation.Clear();
            }
            else if (marker.Sight.Cue != TargetCue.LockReticle &&
                measurement.Diagonal is { } diameter && marker.Sight.MarkerColor is { } boxColor)
            {
                var p = viewport.ToFrame(measurement.Center);
                _cornerContinuation.Remember(frame, viewport.Width, viewport.Height, boxColor, new(p.X, p.Y, diameter));
            }
            if (marker.NamedBox && capturedAt is { } namedAt) _nameplateSeenAt = namedAt;
        }
        else if (marker.Sight.Cue == TargetCue.DirectionArrow) _lastBox = _previousBox = null;
        if (marker.Sight.Cue == TargetCue.DirectionArrow && !marker.Sight.NeuralDetection &&
            capturedAt is { } tick && marker.Sight.MarkerColor is { } color)
        {
            if (marker.MatchedArrow) _trackedArrow.Follow(marker.Position, tick);
            else _trackedArrow.Remember(pixels, marker.Position, tick, color, viewport.Large, confirmed: true);
        }
        else if (!marker.Sight.NeuralDetection) _trackedArrow.Clear();
        if (marker.Sight.Cue != TargetCue.DirectionArrow && capturedAt.HasValue) _lastPositionTime = capturedAt.Value;
        if (capturedAt is { } trackTime && !marker.Sight.NeuralDetection)
        {
            var framePos = viewport.ToFrame(marker.Position);
            ReadOnlySpan<TargetCandidate> confirmedCandidate =
            [
                new TargetCandidate(framePos.X, framePos.Y, marker.Sight.Cue, 1.0, marker.Sight.MarkerColor,
                    marker.Measurement?.Diagonal, ImmediateConfirm: true),
            ];
            _trackFilter.Update(confirmedCandidate, trackTime);
        }
        if (marker.Sight.MarkerColor is { } acceptedColor)
        {
            _lastColor = acceptedColor;
            if (capturedAt is { } colorTime)
            {
                _activeTargetColor = acceptedColor;
                _activeTargetLastSeenAt = colorTime;
            }
        }
        _lastMarker = marker;
        return marker.Sight;
    }

    /// <summary>
    /// Whether a neural reading continues the last accepted marker: the same ship or bearing within the jump
    /// tolerance, or the designed handoff from a bearing arrow to the ship box it points at.
    /// </summary>
    private static bool ContinuesMarker(MarkerReading? last, MarkerReading neural, long? capturedAt)
    {
        if (last is not { } prior || prior.Sight.Cue == TargetCue.None || !Recent(prior.Sight.CapturedAt, capturedAt)) return false;
        bool priorShip = prior.Sight.Cue is TargetCue.Brackets or TargetCue.LockReticle or TargetCue.Predicted;
        bool neuralShip = neural.Sight.Cue is TargetCue.Brackets or TargetCue.LockReticle or TargetCue.Predicted;
        if (!priorShip && neuralShip) return true;
        return priorShip == neuralShip && DistanceSquared(prior.Position, neural.Position) <= 64 * 64;
    }

    private static bool AgreesWith(MarkerReading? previous, MarkerReading current)
    {
        if (previous is not { } prior || prior.Sight.MarkerColor != current.Sight.MarkerColor) return false;
        bool sameCue = prior.Sight.Cue == current.Sight.Cue ||
            (prior.Sight.Cue == TargetCue.LockReticle && current.Sight.Cue == TargetCue.Brackets);
        if (!sameCue) return false;
        if (prior.Measurement?.Diagonal is { } before && current.Measurement?.Diagonal is { } after &&
            Math.Abs(after - before) > before * 0.25) return false;
        if (current.Sight.PanelConfirmedBox && !prior.Sight.PanelConfirmedBox && prior.Sight.Cue != TargetCue.LockReticle) return false;
        return Recent(prior.Sight.CapturedAt, current.Sight.CapturedAt) &&
            DistanceSquared(prior.Position, current.Position) <= 24 * 24;
    }

    private bool NeedsConfirmation(MarkerReading marker, MarkerReading? last, long? capturedAt, double scale)
    {
        bool large = scale > 1.01;
        if (marker.Sight.Cue == TargetCue.LockReticle)
        {
            // Confirm immediately when continuing an active nearby track or arrow handoff;
            // require two agreeing frames on a cold start or large jump.
            if (!capturedAt.HasValue) return false;
            if (last is { Sight.HasTarget: true } active && Recent(active.Sight.CapturedAt, capturedAt) &&
                (active.Sight.Cue == TargetCue.DirectionArrow || DistanceSquared(active.Position, marker.Position) <= 48 * 48))
                return false;
            return true;
        }
        bool changingColor = _lastColor.HasValue && marker.Sight.MarkerColor != _lastColor;
        bool weak = (marker.Sight.Cue == TargetCue.DirectionArrow &&
                !(_trackedArrow.Confirmed && _trackedArrow.Near(marker.Position, marker.Sight.MarkerColor, capturedAt, large))) ||
            (marker.Sight.Cue == TargetCue.Brackets && !marker.NamedBox && !marker.Sight.MatchedPreviousBox);
        // Check jump distance in native pixels so enlarged 1.9x/2.1x sights don't allow 100+ px tracer snaps.
        double nativeJumpLimit = 72.0 / Math.Max(1.0, scale);
        bool jumped = capturedAt.HasValue && marker.NamedBox &&
            last is { Sight.Cue: TargetCue.Brackets or TargetCue.Predicted or TargetCue.LockReticle } prior &&
            !changingColor && Recent(prior.Sight.CapturedAt, capturedAt) &&
            DistanceSquared(prior.Position, marker.Position) > nativeJumpLimit * nativeJumpLimit;
        // Require 2-frame agreement when a NamedBox suddenly balloons or shrinks in diagonal size
        // (guards against 1-frame spurious corner pairings with distant specks or unselected markers).
        bool sizeJumped = capturedAt.HasValue && marker.NamedBox && !changingColor &&
            last is { Sight.Cue: TargetCue.Brackets or TargetCue.Predicted or TargetCue.LockReticle, Measurement.Diagonal: { } prevDiag } priorSized &&
            marker.Measurement?.Diagonal is { } curDiag && Recent(priorSized.Sight.CapturedAt, capturedAt) &&
            Math.Abs(curDiag - prevDiag) > Math.Max(prevDiag * 0.45, 24.0);
        // Never snap to a distant ship on a single frame while the auto-gimbal ring is actively locked green.
        bool greenJump = capturedAt.HasValue && marker.Sight.GreenRing && marker.Sight.Cue == TargetCue.Brackets &&
            marker.Sight.TargetOffset is { } off && (off.X * off.X + off.Y * off.Y) > 85 * 85 &&
            !AgreesWith(last, marker);
        return jumped || sizeJumped || greenJump || (weak && (changingColor || (capturedAt.HasValue && !AgreesWith(last, marker))));
    }

    private MarkerReading? ReadGreenLock(ReadOnlySpan<int> frame, Viewport viewport, Point c, TurretSight sight,
        MarkerReading? last, long? capturedAt)
    {
        var nativeSight = viewport.ToFrame(c);
        var found = _greenLock.Find(frame, viewport.Width, viewport.Height, nativeSight, viewport.Scale);
        if (found is not { } lockPoint) return null;
        // Respect pinned or latched target color: do not lock onto a clearly named opposing-color ship inside the ring.
        if (EffectiveTargetColor is { } expectedColor)
        {
            var other = expectedColor == TargetMarkerColor.Red ? TargetMarkerColor.White : TargetMarkerColor.Red;
            // Only a box centered within 48 px of the lock matters. Its corners and nameplate lie within the
            // largest box's half diagonal of that center, so search that window rather than the whole capture.
            const int reach = 48 + ShipTargetBox.MaxDiagonal / 2 + 96;
            var window = (lockPoint.X - reach, lockPoint.Y - reach, lockPoint.X + reach, lockPoint.Y + reach);
            if (_shipBox.Find(frame, viewport.Width, viewport.Height, other, region: window) is { } opposite &&
                (opposite.X - lockPoint.X) * (opposite.X - lockPoint.X) + (opposite.Y - lockPoint.Y) * (opposite.Y - lockPoint.Y) <= 48 * 48)
                return null;
        }
        var target = viewport.ToSight(lockPoint.X, lockPoint.Y);
        var aim = target;
        BoxReading? measurement = null;
        if (capturedAt is { } time)
        {
            var prior = last?.Measurement is { } prev && Recent(prev.Time, time) ? prev : _lastBox;
            var current = new BoxReading(target, prior?.Diagonal, prior?.NameOffset, time);
            aim = Project(prior, current);
            measurement = current;
        }
        var lockedSight = FollowBrackets(target, aim, c, sight with { MarkerColor = EffectiveTargetColor ?? _lastColor }) with
        {
            Cue = TargetCue.LockReticle,
        };
        return new MarkerReading(lockedSight, target, measurement);
    }

    private MarkerReading? RecoverBox(ReadOnlySpan<int> frame, Viewport viewport, Point c, TurretSight sight, bool contactPanel)
    {
        if (sight.CapturedAt is not { } now || _lastColor is not { } color || _lastBox is not { Diagonal: { } size } prior ||
            (!prior.NameOffset.HasValue && !contactPanel) || now <= prior.Time ||
            Stopwatch.GetElapsedTime(_lastFullBoxTime, now).TotalMilliseconds > MaxPredictionAgeMs) return null;
        var expected = viewport.ToFrame(prior.Center);
        if (_previousBox is { } earlier && Recent(earlier.Time, prior.Time) &&
            DistanceSquared(earlier.Center, prior.Center) <= 4 * RingRadius * RingRadius)
        {
            // Project in native pixels so the enlarged sight doesn't round the crop origin twice.
            var before = viewport.ToFrame(earlier.Center);
            double ratio = (now - prior.Time) / (double)(prior.Time - earlier.Time);
            expected = new((int)Math.Round(expected.X + (expected.X - before.X) * ratio),
                (int)Math.Round(expected.Y + (expected.Y - before.Y) * ratio));
        }
        var box = _cornerContinuation.Find(frame, viewport.Width, viewport.Height, color, new(expected.X, expected.Y, size));
        if (box is null && color == TargetMarkerColor.Red && size <= 96 && _lastMarker is { Sight.TemporalBox: false })
            box = _shipBox.FindPartialNear(frame, viewport.Width, viewport.Height, new(expected.X, expected.Y, size));
        if (box is not { } found) return null;
        var target = viewport.ToSight(found.X, found.Y);
        var measurement = new BoxReading(target, found.Diagonal, prior.NameOffset, now);
        sight = sight with { MarkerColor = color, MatchedPreviousBox = true, TemporalBox = true, PanelConfirmedBox = !prior.NameOffset.HasValue };
        return new(FollowBrackets(target, Project(prior, measurement), c, sight), target, measurement);
    }

    private static bool Recent(long? earlier, long? current) => earlier is not { } a || current is not { } b ||
        (b > a && Stopwatch.GetElapsedTime(a, b).TotalMilliseconds <= MaxPredictionAgeMs);

    private static int DistanceSquared(Point a, Point b) => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);

    private MarkerReading? ReadMarkers(ReadOnlySpan<int> frame, Viewport viewport, ReadOnlySpan<int> pixels,
        Point c, TurretSight sight, TargetMarkerColor color, bool contactPanel)
    {
        var capturedAt = sight.CapturedAt;
        sight = sight with { MarkerColor = color };
        var lastBox = color == _lastColor ? _lastBox : null;
        int ink = FillMarkerMask(pixels, color, _markerPixels);
        bool redSightBars = color == TargetMarkerColor.Red && sight.SightLimitReached;
        if (redSightBars)
        {
            // When the turret hits its mechanical/hull traversal limit, its 4 crosshair bars turn bright red/orange
            // (upright or rolled 45 deg). Mask the bar annulus around sight center c so FindBrackets and FindArrow
            // never mistake our own red crosshair bars for a downward bearing arrow or target brackets (self-lock).
            ink -= MaskRedSightBarAnnulus(pixels, c);
        }
        bool warmScene = color == TargetMarkerColor.Red && ink > pixels.Length / 16;
        (int X, int Y, double Radius)? shipLocality = null;
        if (capturedAt is { } locTime && _trackFilter.PredictLocality(locTime) is { } pred &&
            pred.Cue is TargetCue.Brackets or TargetCue.LockReticle or TargetCue.Predicted &&
            (!pred.Color.HasValue || pred.Color == color))
        {
            shipLocality = ((int)Math.Round(pred.PredictedX), (int)Math.Round(pred.PredictedY), pred.Radius);
        }
        var ship = _shipBox.Find(frame, viewport.Width, viewport.Height, color, shipLocality);
        bool checkedUnnamed = false;
        // Prefer the four corners near the last measured ship when its label disappears.
        if (ship is null && lastBox is { Diagonal: { } diagonal } previous && capturedAt is { } tick &&
            (previous.NameOffset.HasValue || contactPanel))
        {
            var expected = viewport.ToFrame(Project(_previousBox, previous, Stopwatch.GetElapsedTime(previous.Time, tick).TotalMilliseconds));
            checkedUnnamed = !previous.NameOffset.HasValue;
            ship = checkedUnnamed
                ? _shipBox.FindUnnamed(frame, viewport.Width, viewport.Height, color, (expected.X, expected.Y, diagonal))
                : _shipBox.FindNear(expected.X, expected.Y, diagonal);
            if (ship.HasValue) sight = sight with { MatchedPreviousBox = true, PanelConfirmedBox = !previous.NameOffset.HasValue };
        }
        if (ship is null && color == TargetMarkerColor.Red)
            ship = _shipBox.FindPartialNamed(frame, viewport.Width, viewport.Height);
        if (ship is null && lastBox is { NameOffset: { } name } last && capturedAt is { } stamp &&
            Stopwatch.GetElapsedTime(last.Time, stamp).TotalMilliseconds <= MaxPredictionAgeMs)
        {
            double age = Stopwatch.GetElapsedTime(last.Time, stamp).TotalMilliseconds;
            var expected = viewport.ToFrame(Project(_previousBox, last, age));
            var plate = _shipBox.MatchNameplate(expected.X + name.X, expected.Y + name.Y, name.Width);
            if (plate is { } match)
            {
                // A matching nameplate belongs to the already tracked box.
                var next = Project(_previousBox, last);
                var fromName = viewport.ToSight(match.X - name.X, match.Y - name.Y);
                var aim = new Point(fromName.X + next.X - last.Center.X, fromName.Y + next.Y - last.Center.Y);
                return new(FollowBrackets(null, aim, c, sight), aim);
            }
        }
        if (ship is null && contactPanel && !checkedUnnamed)
        {
            ship = _shipBox.FindUnnamed(frame, viewport.Width, viewport.Height, color);
            if (ship.HasValue) sight = sight with { PanelConfirmedBox = true };
        }
        Point? measured = ship is { } box ? viewport.ToSight(box.X, box.Y) : warmScene ? null : FindBrackets(c);
        if (measured is { } target)
        {
            var aim = target;
            BoxReading? measurement = null;
            if (capturedAt is { } time)
            {
                (int X, int Y, int Width)? nameOffset = null;
                if (ship is { } measuredBox)
                    nameOffset = _shipBox.Nameplate is { } plate
                        ? (plate.X - measuredBox.X, plate.Y - measuredBox.Y, plate.Width)
                        : sight.MatchedPreviousBox ? lastBox?.NameOffset : null;
                var current = new BoxReading(target, ship?.Diagonal, nameOffset, time);
                aim = Project(lastBox, current);
                measurement = current;
            }
            return new(FollowBrackets(target, aim, c, sight), target, measurement, ship.HasValue && _shipBox.Nameplate.HasValue);
        }

        // A green firing ring places the ship at the sight. A mark at the
        // arrow radius in this frame cannot give a bearing to an off-screen ship.
        if (sight.GreenRing) return null;
        // If we JUST tracked an on-screen ship near the center of the viewport (< 150 ms ago), it cannot have
        // teleported off-screen in one frame; suppress spurious bearing arrows that would whip the turret away.
        if (capturedAt is { } nowTime && _lastBox is { } recentShip &&
            Stopwatch.GetElapsedTime(recentShip.Time, nowTime).TotalMilliseconds <= MaxPredictionAgeMs &&
            DistanceSquared(recentShip.Center, new Point(Middle, Middle)) <= 120 * 120)
            return null;
        if (color == TargetMarkerColor.White) AddWhiteArrowEdges(pixels);
        if (warmScene) SeparateRedArrowFromScenery(pixels);
        var previousMarker = _lastMarker ?? _pendingMarker;
        Point? bearing = previousMarker is { Sight.Cue: TargetCue.DirectionArrow } known &&
            known.Sight.MarkerColor == color && Recent(known.Sight.CapturedAt, capturedAt) ? known.Position : null;
        if (capturedAt is { } arrowTime && _trackFilter.PredictLocality(arrowTime) is { Cue: TargetCue.DirectionArrow } arrowPred &&
            (!arrowPred.Color.HasValue || arrowPred.Color == color))
        {
            bearing = viewport.ToSight((int)Math.Round(arrowPred.PredictedX), (int)Math.Round(arrowPred.PredictedY));
        }
        var arrow = FindArrow(c, pixels, color, warmScene, bearing);
        if (arrow is { } candidateArrow && redSightBars && DistanceSquared(candidateArrow, c) <= 82 * 82)
            arrow = null;
        if (_trackedArrow.Current(color, capturedAt, viewport.Large) &&
            (arrow is null || !_trackedArrow.Near(arrow.Value, color, capturedAt, viewport.Large)) &&
            _trackedArrow.Match(pixels) is { } matched &&
            !(redSightBars && DistanceSquared(matched, c) <= 82 * 82))
            return FollowArrow(matched, sight) with { MatchedArrow = true };
        if (arrow is null && color == TargetMarkerColor.Red && contactPanel && _arrows.Count == 0)
        {
            arrow = _trackedArrow.FindCompactRed(pixels);
            if (arrow is { } compactArrow && redSightBars && DistanceSquared(compactArrow, c) <= 82 * 82)
                arrow = null;
        }
        if (arrow is { } found) return FollowArrow(found, sight);
        return null;
    }

    private static MarkerReading FollowArrow(Point arrow, TurretSight sight)
    {
        int dx = arrow.X - Middle, dy = arrow.Y - Middle;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        return new(sight with { Cue = TargetCue.DirectionArrow, X = dx / distance * 0.8, Y = dy / distance * 0.8 }, arrow);
    }

    private static Point Project(BoxReading? previous, BoxReading current, double? milliseconds = null)
    {
        if (previous is not { } prior) return current.Center;
        double dt = Stopwatch.GetElapsedTime(prior.Time, current.Time).TotalMilliseconds;
        int dx = current.Center.X - prior.Center.X, dy = current.Center.Y - prior.Center.Y;
        double step = Math.Sqrt((double)dx * dx + (double)dy * dy);
        // A sudden jump to another marker gives no reliable ship velocity.
        if (dt <= 0 || dt > MaxPredictionAgeMs || step > RingRadius * 2 || step == 0) return current.Center;
        double horizon = milliseconds ?? Math.Min(50, dt);
        double scale = Math.Min(horizon / dt, RingRadius / step);
        return new(current.Center.X + (int)Math.Round(dx * scale), current.Center.Y + (int)Math.Round(dy * scale));
    }

    private static TurretSight FollowBrackets(Point? target, Point aim, Point sight, TurretSight reading)
    {
        const double deadZone = RingRadius / 5.0;
        // In the live HUD, 80% stick displaced the sight by about 170 pixels at 1080p.
        // Keep that turn rate when aligned with a moving ship. At rest the sight sits
        // near screen center and small HUD movements should leave the stick neutral.
        const double fullStickTravel = 212.0;
        double x = sight.X - Middle, y = sight.Y - Middle;
        if (x * x + y * y <= deadZone * deadZone) x = y = 0;
        x /= fullStickTravel;
        y /= fullStickTravel;

        int dx = aim.X - sight.X, dy = aim.Y - sight.Y;
        var distance = Math.Sqrt((double)dx * dx + (double)dy * dy);
        if (distance > deadZone)
        {
            double gain = (distance - deadZone) / (distance * 6 * RingRadius);
            x += dx * gain;
            y += dy * gain;
        }
        double scale = Math.Max(1, Math.Sqrt(x * x + y * y) / 0.8);
        return reading with
        {
            Cue = target.HasValue ? TargetCue.Brackets : TargetCue.Predicted,
            X = x / scale, Y = y / scale, AimOffset = (dx, dy),
            TargetOffset = target is { } measured ? (measured.X - sight.X, measured.Y - sight.Y) : null,
            TargetCentered = distance <= deadZone,
        };
    }

    internal static bool IsTargetPixel(int pixel, TargetMarkerColor color, int whiteMinimum = 180)
    {
        var (r, g, b) = Channels(pixel);
        if (color == TargetMarkerColor.Red) return r > 58 && r > g + 30 && r > b + 25;
        int min = Math.Min(r, Math.Min(g, b));
        return min >= whiteMinimum && Math.Max(r, Math.Max(g, b)) - min <= 40;
    }

    // In the alternate sight, the two bright arcs are just inside the auto-aim ring.
    private static Point? FindArcSight(ReadOnlySpan<int> pixels, int travel, int radius = 50, bool trackedContinuation = false) =>
        FindArcSightBox(pixels, Middle - travel, Middle + travel, Middle - travel, Middle + travel, radius, trackedContinuation);

    private static Point? FindArcSightAround(ReadOnlySpan<int> pixels, Point anchor, int halfWindow, int travel, int radius = 50,
        bool trackedContinuation = false) =>
        FindArcSightBox(pixels,
            Math.Max(Middle - travel, anchor.X - halfWindow), Math.Min(Middle + travel, anchor.X + halfWindow),
            Math.Max(Middle - travel, anchor.Y - halfWindow), Math.Min(Middle + travel, anchor.Y + halfWindow), radius, trackedContinuation);

    internal static Point? FindArcSightBox(ReadOnlySpan<int> pixels, int minX, int maxX, int minY, int maxY, int radius, bool trackedContinuation)
    {
        Point? best = null;
        int bestScore = 0;
        int minArcHits = trackedContinuation ? 10 : 12;
        int minCenterContrast = 40;
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            int i = y * Size + x;
            // Allow +/- 1 px horizontal jitter on the 1-px arc stroke (e.g., 1.6x downsampling rounding)
            // just like the vertical arc samples below.
            int leftMid = Math.Max(Contrast(pixels, i - radius, 1),
                Math.Max(Contrast(pixels, i - radius - 1, 1), Contrast(pixels, i - radius + 1, 1)));
            int rightMid = Math.Max(Contrast(pixels, i + radius, 1),
                Math.Max(Contrast(pixels, i + radius - 1, 1), Contrast(pixels, i + radius + 1, 1)));
            if (trackedContinuation)
            {
                if (leftMid < minCenterContrast && rightMid < minCenterContrast) continue;
            }
            else if (leftMid < minCenterContrast || rightMid < minCenterContrast)
            {
                continue;
            }
            int hits = 0, score = 0;
            for (int dy = -24; dy <= 24; dy += 8)
            {
                int dx = (int)Math.Round(Math.Sqrt(radius * radius - dy * dy));
                for (int side = -1; side <= 1; side += 2)
                {
                    int arc = i + dy * Size + side * dx;
                    int contrast = Math.Max(Contrast(pixels, arc, 1),
                        Math.Max(Contrast(pixels, arc - 1, 1), Contrast(pixels, arc + 1, 1)));
                    if (contrast >= 40) { hits++; score += contrast; }
                }
            }
            if (hits >= minArcHits && score > bestScore &&
                (!trackedContinuation ? HasRing(pixels, x, y) : (score >= 720 && HasRing(pixels, x, y, relaxed: true))))
            {
                best = new(x, y);
                bestScore = score;
            }
        }
        return best;
    }

    private static Point? FindSight(ReadOnlySpan<int> pixels, int travel, bool expandedRing = false) =>
        FindSightBox(pixels, Middle - travel, Middle + travel, Middle - travel, Middle + travel, expandedRing, minBars: 4);

    private static Point? FindSightAround(ReadOnlySpan<int> pixels, Point anchor, int halfWindow, int travel,
        bool expandedRing = false, int minBars = 4) =>
        FindSightBox(pixels,
            Math.Max(Middle - travel, anchor.X - halfWindow), Math.Min(Middle + travel, anchor.X + halfWindow),
            Math.Max(Middle - travel, anchor.Y - halfWindow), Math.Min(Middle + travel, anchor.Y + halfWindow),
            expandedRing, minBars);

    internal static Point? FindSightBox(ReadOnlySpan<int> pixels, int minX, int maxX, int minY, int maxY,
        bool expandedRing, int minBars)
    {
        // Each cardinal bar is about 26 x 5 pixels. Find their shared center by contrast,
        // regardless of the manufacturer's idle HUD color or the scene behind it.
        var best = 0;
        Point? center = null;
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            var i = y * Size + x;
            var top = BarContrast(pixels, i - 52 * Size, 1);
            if (minBars == 4)
            {
                if (top < 45) continue;
                var bottom = BarContrast(pixels, i + 52 * Size, 1);
                var left = BarContrast(pixels, i - 52, Size);
                var right = BarContrast(pixels, i + 52, Size);
                if (Math.Min(bottom, Math.Min(left, right)) < 45) continue;
                var score = top + bottom + left + right;
                if (score > best && HasRing(pixels, x, y, expandedRing))
                {
                    best = score;
                    center = new(x, y);
                }
            }
            else
            {
                var bottom = BarContrast(pixels, i + 52 * Size, 1);
                int hits = (top >= 45 ? 1 : 0) + (bottom >= 45 ? 1 : 0);
                if (hits == 0) continue;
                var left = BarContrast(pixels, i - 52, Size);
                var right = BarContrast(pixels, i + 52, Size);
                hits += (left >= 45 ? 1 : 0) + (right >= 45 ? 1 : 0);
                if (hits < minBars) continue;
                var score = Math.Max(0, top) + Math.Max(0, bottom) + Math.Max(0, left) + Math.Max(0, right);
                if (score > best && HasRing(pixels, x, y, expandedRing, strict: true))
                {
                    best = score;
                    center = new(x, y);
                }
            }
        }
        return center;
    }

    private static Point? FindRolledSightAround(ReadOnlySpan<int> pixels, Point anchor, int halfWindow, int travel, bool allowExpanded,
        int minArms = 4) =>
        FindRolledSightBox(pixels,
            Math.Max(Middle - travel, anchor.X - halfWindow), Math.Min(Middle + travel, anchor.X + halfWindow),
            Math.Max(Middle - travel, anchor.Y - halfWindow), Math.Min(Middle + travel, anchor.Y + halfWindow),
            step: 2, allowExpanded, minArms);

    private static Point? FindRolledSight(ReadOnlySpan<int> pixels, int travel, bool allowExpanded) =>
        FindRolledSightBox(pixels, Middle - travel, Middle + travel, Middle - travel, Middle + travel,
            step: 2, allowExpanded, minArms: 4);

    internal static Point? FindRolledSightBox(ReadOnlySpan<int> pixels, int minX, int maxX, int minY, int maxY, int step, bool allowExpanded,
        int minArms, bool vectorize = true)
    {
        // Rolled turret crosshairs (white, cyan, orange, or red) keep four symmetric 90-degree bars at
        // radius ~44..58 px joined by the outer solution ring. Coarse-to-fine search with flat offsets stays < 2 ms.
        Point? coarseBest = null;
        int coarseAngle = 0;
        int coarseScore = 0;
        bool strictRing = minArms < 4;

        if (vectorize && step == 2 && WideSearchAccelerated)
        {
            CoarseRolledSightFast(pixels, minX, maxX, minY, maxY, allowExpanded, minArms, strictRing,
                ref coarseBest, ref coarseAngle, ref coarseScore);
        }
        else for (int y = minY; y <= maxY; y += step)
        for (int x = minX; x <= maxX; x += step)
        {
            int i = y * Size + x;
            int localBest = coarseScore;
            int localAngle = -1;
            for (int a = 1; a < RolledContrastBars.Length; a += 3) // Skip 0 deg (already checked by upright FindSight)
            {
                int score = ScoreRolledArms(pixels, i, RolledContrastBars[a], minContrast: 45, minArms);
                if (score > localBest)
                {
                    localBest = score;
                    localAngle = a;
                }
            }
            if (localAngle >= 0 && (HasRing(pixels, x, y, strict: strictRing) || (allowExpanded && HasRing(pixels, x, y, expanded: true, strict: strictRing))))
            {
                coarseScore = localBest;
                coarseBest = new(x, y);
                coarseAngle = localAngle;
            }
        }

        if (coarseBest is not { } seed) return null;

        // Refine to 1 px center accuracy and 2-degree angle resolution around the coarse hit.
        Point best = seed;
        int bestScore = coarseScore;
        int rx0 = Math.Max(minX, seed.X - step), rx1 = Math.Min(maxX, seed.X + step);
        int ry0 = Math.Max(minY, seed.Y - step), ry1 = Math.Min(maxY, seed.Y + step);
        for (int y = ry0; y <= ry1; y++)
        for (int x = rx0; x <= rx1; x++)
        {
            int i = y * Size + x;
            int localBest = bestScore;
            for (int da = -2; da <= 2; da++)
            {
                int a = (coarseAngle + da + RolledContrastBars.Length) % RolledContrastBars.Length;
                int score = ScoreRolledArms(pixels, i, RolledContrastBars[a], minContrast: 45, minArms);
                if (score > localBest) localBest = score;
            }
            if (localBest > bestScore && (HasRing(pixels, x, y, strict: strictRing) || (allowExpanded && HasRing(pixels, x, y, expanded: true, strict: strictRing))))
            {
                bestScore = localBest;
                best = new(x, y);
            }
        }
        return best;
    }

    private static int ScoreRolledArms(ReadOnlySpan<int> pixels, int centerIndex, RolledArm[] arms, int minContrast, int minArms)
    {
        int totalScore = 0;
        int totalHits = 0;
        int matchedArms = 0;
        for (int arm = 0; arm < 4; arm++)
        {
            var a = arms[arm];
            int mid = ContrastOffset(pixels, centerIndex + a.MidOffset, a.PerpOffset);
            if (mid < minContrast)
            {
                if (minArms == 4) return 0;
                continue;
            }
            int inner = ContrastOffset(pixels, centerIndex + a.InnerOffset, a.PerpOffset);
            int outer = ContrastOffset(pixels, centerIndex + a.OuterOffset, a.PerpOffset);
            int armHits = 1 + (inner >= minContrast ? 1 : 0) + (outer >= minContrast ? 1 : 0);
            if (armHits < 2)
            {
                if (minArms == 4) return 0;
                continue;
            }
            matchedArms++;
            totalHits += armHits;
            totalScore += mid + Math.Max(0, inner) + Math.Max(0, outer);
        }
        int requiredHits = minArms < 4 ? 8 : 10;
        return matchedArms >= minArms && totalHits >= requiredHits ? totalScore : 0;
    }

    private static int ContrastOffset(ReadOnlySpan<int> p, int i, int offset)
    {
        var (r, g, b) = Channels(p[i]);
        var (r1, g1, b1) = Channels(p[i - offset]);
        var (r2, g2, b2) = Channels(p[i + offset]);
        return Math.Max(r - Math.Max(r1, r2), Math.Max(g - Math.Max(g1, g2), b - Math.Max(b1, b2)));
    }

    private static int BarContrast(ReadOnlySpan<int> p, int i, int across)
    {
        var along = across == 1 ? Size : 1;
        return Math.Min(Contrast(p, i, across),
            Math.Min(Contrast(p, i - 7 * along, across), Contrast(p, i + 7 * along, across)));
    }

    private static int Contrast(ReadOnlySpan<int> p, int i, int across)
    {
        var (r, g, b) = Channels(p[i]);
        var (r1, g1, b1) = Channels(p[i - 6 * across]);
        var (r2, g2, b2) = Channels(p[i + 6 * across]);
        return Math.Max(r - Math.Max(r1, r2), Math.Max(g - Math.Max(g1, g2), b - Math.Max(b1, b2)));
    }

    private static int RadialComponent(int offset, double radius) =>
        Math.Abs(offset) > radius / 2 ? Math.Sign(offset) : 0;

    // In a wide search, menu artwork or text can resemble four short bars. Confirm that
    // a thin circumference joins them, including when its idle color blends into scenery.
    private static bool HasRing(ReadOnlySpan<int> pixels, int x, int y, bool expanded = false, bool strict = false, bool relaxed = false)
    {
        var samples = expanded ? ExpandedSightSamples : RingSamples;
        double radius = expanded ? ExpandedSightRadius : RingRadius;
        int hits = 0;
        foreach (var sample in samples)
        {
            int i = (y + sample.Y) * Size + x + sample.X;
            int step = RadialComponent(sample.X, radius) + RadialComponent(sample.Y, radius) * Size;
            var (r1, g1, b1) = Channels(pixels[i - 7 * step]);
            var (r2, g2, b2) = Channels(pixels[i + 7 * step]);
            for (int d = -4; d <= 4; d++)
            {
                var (r, g, b) = Channels(pixels[i + d * step]);
                if (r >= Math.Max(r1, r2) + 18 || g >= Math.Max(g1, g2) + 18 || b >= Math.Max(b1, b2) + 18)
                {
                    hits++;
                    break;
                }
            }
        }
        int required = strict ? samples.Length * 3 / 4 : relaxed ? samples.Length / 3 : samples.Length / 2;
        return hits >= required;
    }

    private static bool IsRingGreen(ReadOnlySpan<int> frame, Viewport viewport, Point sight)
    {
        // Downsampling enlarged sights can drop their one-pixel green stroke.
        // Check the circumference in the capture, around the moving sight center.
        var center = viewport.ToFrame(sight);
        var (normalSamples, expandedSamples) = ScaledRingSamples.TryGetValue(viewport.Scale, out var cached)
            ? cached
            : (RingSamples, ExpandedSightSamples);
        if (HasGreenRing(frame, viewport, center, RingRadius * viewport.Scale, normalSamples)) return true;
        // Enlarged turret rings can expand by ~7.5% during combat; confirm independently at the expanded radius.
        return viewport.Large && HasGreenRing(frame, viewport, center, ExpandedSightRadius * viewport.Scale, expandedSamples);
    }

    private static bool HasGreenRing(ReadOnlySpan<int> frame, Viewport viewport, Point center, double radius, Point[] samples)
    {
        int reach = (int)Math.Round(4 * viewport.Scale), backgroundGap = (int)Math.Round(7 * viewport.Scale);
        int side = viewport.Large ? 1 : 0, hits = 0;
        int minPad = reach + backgroundGap + side + 2;
        foreach (var sample in samples)
        {
            int px = center.X + sample.X, py = center.Y + sample.Y;
            if (px < minPad || px >= viewport.Width - minPad || py < minPad || py >= viewport.Height - minPad) continue;
            int sx = RadialComponent(sample.X, radius), sy = RadialComponent(sample.Y, radius);
            int radial = sy * viewport.Width + sx, tangent = sx * viewport.Width - sy;
            int i = py * viewport.Width + px;
            for (int offset = -side; offset <= side; offset++)
            {
                if (HasGreenStroke(frame, i + offset * tangent, radial, reach, backgroundGap, viewport.Large))
                {
                    hits++;
                    break;
                }
            }
        }
        return hits >= samples.Length * 3 / 4;
    }

    private static bool HasGreenStroke(ReadOnlySpan<int> frame, int i, int step, int reach, int backgroundGap, bool large)
    {
        int inside = frame[i - backgroundGap * step], outside = frame[i + backgroundGap * step];
        int minimumExcess = Math.Max(50, Math.Max(GreenExcess(inside), GreenExcess(outside)) + 30);
        int backgroundGreen = Math.Max(inside >> 8 & 255, outside >> 8 & 255);
        for (int offset = -reach; offset <= reach; offset++)
        {
            int pixel = frame[i + offset * step];
            int green = pixel >> 8 & 255, excess = GreenExcess(pixel);
            if (excess < minimumExcess) continue;
            // Against dark space the Starfarer's bright green stroke can peak in
            // the 170s. Require stronger saturation and contrast on both sides.
            if (green >= 185 || (large && green >= 165 && excess >= 70 && green >= backgroundGreen + 100))
                return true;
        }
        return false;
    }

    private static bool HasRedSightBars(ReadOnlySpan<int> pixels, Point center)
    {
        // Detect bright red/orange turret limit crosshair bars at any roll angle (upright or 45-deg rotated).
        // Require at least 3 of 4 symmetric 90-degree arms at radius 44..58 px to contain bright red/orange bar pixels.
        int centerIndex = center.Y * Size + center.X;
        for (int a = 0; a < RolledContrastBars.Length; a++)
        {
            var arms = RolledContrastBars[a];
            int redArms = 0;
            for (int arm = 0; arm < 4; arm++)
            {
                var bar = arms[arm];
                int hits = 0;
                if (IsRedSightBarPixel(pixels[centerIndex + bar.MidOffset])) hits++;
                if (IsRedSightBarPixel(pixels[centerIndex + bar.InnerOffset])) hits++;
                if (IsRedSightBarPixel(pixels[centerIndex + bar.OuterOffset])) hits++;
                if (hits >= 2) redArms++;
            }
            if (redArms >= 3) return true;
        }
        return false;
    }

    private static bool IsRedSightBarPixel(int pixel)
    {
        var (r, g, b) = Channels(pixel);
        return r >= 165 && r - g >= 55 && r - b >= 95;
    }

    private int MaskRedSightBarAnnulus(ReadOnlySpan<int> pixels, Point center)
    {
        int removed = 0;
        int y0 = Math.Max(0, center.Y - 72), y1 = Math.Min(Size - 1, center.Y + 72);
        int x0 = Math.Max(0, center.X - 72), x1 = Math.Min(Size - 1, center.X + 72);
        for (int y = y0; y <= y1; y++)
        {
            int dy = y - center.Y, dy2 = dy * dy, row = y * Size;
            for (int x = x0; x <= x1; x++)
            {
                int dx = x - center.X;
                int d2 = dx * dx + dy2;
                if (d2 < 32 * 32 || d2 > 72 * 72) continue;
                int i = row + x;
                if (_markerPixels[i] != 0 && IsRedSightBarPixel(pixels[i]))
                {
                    _markerPixels[i] = 0;
                    removed++;
                }
            }
        }
        return removed;
    }

    private static (int R, int G, int B) Channels(int pixel) =>
        ((pixel >> 16) & 255, (pixel >> 8) & 255, pixel & 255);

    private static int GreenExcess(int pixel)
    {
        var (r, g, b) = Channels(pixel);
        return g - Math.Max(r, b);
    }

    private Point? FindBrackets(Point center)
    {
        _left.Clear();
        _right.Clear();
        _bottom.Clear();
        for (int y = 10; y < Size - 10; y++)
        for (int x = 10; x < Size - 10; x++)
        {
            var i = y * Size + x;
            if (_markerPixels[i] == 0) continue;
            bool left = IsChevron(i, 1, Size), right = IsChevron(i, -1, Size), bottom = IsChevron(i, -Size, 1);
            if (!(left || right || bottom) || !IsCompactStroke(i)) continue;
            if (left) _left.Add(new(x, y));
            if (right) _right.Add(new(x, y));
            if (bottom) _bottom.Add(new(x, y));
            // A frame full of text or bright scenery is ambiguous. Keep the frame loop responsive.
            if (_left.Count > 128 || _right.Count > 128 || _bottom.Count > 128) return null;
        }

        // The name and range can overlap the top bracket. The opposed side chevrons and
        // the bottom chevron still identify the selected ship, including when it is tilted.
        Point? best = null;
        var bestError = double.MaxValue;
        foreach (var l in _left)
        foreach (var r in _right)
        {
            var width = r.X - l.X;
            if (width < 24 || Math.Abs(r.Y - l.Y) > width * 0.55) continue;
            var mid = new Point((r.X + l.X) / 2, (r.Y + l.Y) / 2);
            foreach (var b in _bottom)
            {
                var vertical = b.Y - mid.Y;
                if (vertical < width * 0.28 || vertical > width * 0.72) continue;
                var error = (Math.Abs(b.X - mid.X) + Math.Abs(vertical - width / 2.0)) / width;
                if (error > 0.32) continue;
                // Prefer the marker nearest the sight when several chevron pixels fit.
                var score = error + (Math.Abs(mid.X - center.X) + Math.Abs(mid.Y - center.Y)) * 0.0001;
                if (score < bestError)
                {
                    bestError = score;
                    best = mid;
                }
            }
        }
        return best;
    }

    // Match the two arms of an outlined chevron from its tip towards its open end.
    // The empty spaces distinguish it from the text above the target.
    private bool IsChevron(int i, int inward, int across)
    {
        if (_markerPixels[i - 3 * inward] != 0 || _markerPixels[i + 8 * inward] != 0) return false;
        for (var side = -1; side <= 1; side += 2)
        {
            var diagonal = inward + side * across;
            if (!NearMarker(i + 3 * diagonal) || !NearMarker(i + 6 * diagonal)) return false;
        }
        return true;
    }

    private bool NearMarker(int i) => _markerPixels[i] != 0 || _markerPixels[i - 1] != 0 || _markerPixels[i + 1] != 0
        || _markerPixels[i - Size] != 0 || _markerPixels[i + Size] != 0;

    // HUD strokes occupy a small patch. A tracer can cross every sample of a
    // pointer or chevron but its stroke extends well beyond the icon. Bridge one
    // missing pixel because anti-aliased tracer lines can appear dashed.
    private bool IsCompactStroke(int seed)
    {
        const byte visited = 4;
        Span<int> cells = stackalloc int[256];
        int count = 1, minX = seed % Size, maxX = minX, minY = seed / Size, maxY = minY;
        cells[0] = seed;
        _markerPixels[seed] |= visited;
        bool fits = true;
        for (int head = 0; head < count && fits; head++)
        {
            int x = cells[head] % Size, y = cells[head] / Size;
            for (int yy = Math.Max(0, y - 2); yy <= Math.Min(Size - 1, y + 2) && fits; yy++)
            for (int xx = Math.Max(0, x - 2); xx <= Math.Min(Size - 1, x + 2); xx++)
            {
                int at = yy * Size + xx;
                if (_markerPixels[at] is not (1 or 2)) continue;
                minX = Math.Min(minX, xx); maxX = Math.Max(maxX, xx);
                minY = Math.Min(minY, yy); maxY = Math.Max(maxY, yy);
                if (maxX - minX > 42 || maxY - minY > 42 || count == cells.Length)
                {
                    fits = false;
                    break;
                }
                _markerPixels[at] |= visited;
                cells[count++] = at;
            }
        }
        for (int n = 0; n < count; n++) _markerPixels[cells[n]] ^= visited;
        return fits;
    }

    private void AddWhiteArrowEdges(ReadOnlySpan<int> pixels)
    {
        // The white box and pointer have gray strokes that stand out from their
        // surroundings. Both shapes must also contain bright white cores.
        for (int y = Middle - 156; y <= Middle + 156; y++)
        for (int x = Middle - 156; x <= Middle + 156; x++)
        {
            int dx = x - Middle, dy = y - Middle, i = y * Size + x;
            int radial = dx * dx + dy * dy;
            if (radial < 85 * 85 || radial > 156 * 156 || _markerPixels[i] != 0) continue;
            var (r, g, b) = Channels(pixels[i]);
            int value = Math.Min(r, Math.Min(g, b));
            if (value < 78 || Math.Max(r, Math.Max(g, b)) - value > 55) continue;
            int background = Math.Min(
                Math.Max(MinChannel(pixels[i - 4]), MinChannel(pixels[i + 4])),
                Math.Max(MinChannel(pixels[i - 4 * Size]), MinChannel(pixels[i + 4 * Size])));
            if (value >= background + 25) _markerPixels[i] = 2;
        }
    }

    private static int MinChannel(int pixel)
    {
        var (r, g, b) = Channels(pixel);
        return Math.Min(r, Math.Min(g, b));
    }

    private static bool HasWhiteAmmoReadout(ReadOnlySpan<int> pixels, Point center, int side)
    {
        int ink = 0;
        for (int y = center.Y - 8; y <= center.Y + 8; y++)
        for (int dx = 98; dx <= 140; dx++)
        {
            int x = center.X + side * dx;
            if ((uint)x >= Size) continue;
            var (r, g, b) = Channels(pixels[y * Size + x]);
            int min = Math.Min(r, Math.Min(g, b));
            if (min >= 95 && Math.Max(r, Math.Max(g, b)) - min <= 70 && ++ink >= 65) return true;
        }
        return false;
    }

    private static int RedExcess(int pixel)
    {
        var (r, g, b) = Channels(pixel);
        return r - Math.Max(g, b);
    }

    // The HUD adds red even over orange scenery. Rock and hull highlights tend
    // to increase green above blue along with their increase in red.
    private static int RedMarkerStrength(int r, int g, int b) => Math.Max(0, r - g - 3 * Math.Max(0, g - b) / 2);
    private const int RedArrowCore = 40;

    private static bool IsArrowCore(byte mask, int pixel, TargetMarkerColor color)
    {
        if (mask != 1) return false;
        if (color == TargetMarkerColor.White) return true;
        var (r, g, b) = Channels(pixel);
        return RedMarkerStrength(r, g, b) >= RedArrowCore;
    }

    private void SeparateRedArrowFromScenery(ReadOnlySpan<int> pixels)
    {
        // Against an orange planet, the pointer is redder than its immediate background.
        // Compare to eight surrounding samples so a lit surface isn't one solid red marker.
        const int d = 8, row = d * Size;
        for (int y = Middle - 156; y <= Middle + 156; y++)
        for (int x = Middle - 156; x <= Middle + 156; x++)
        {
            int i = y * Size + x;
            if (_markerPixels[i] == 0) continue;
            var (r, g, b) = Channels(pixels[i]);
            int around = RedExcess(pixels[i-d]) + RedExcess(pixels[i+d]) + RedExcess(pixels[i-row]) + RedExcess(pixels[i+row])
                + RedExcess(pixels[i-row-d]) + RedExcess(pixels[i-row+d]) + RedExcess(pixels[i+row-d]) + RedExcess(pixels[i+row+d]);
            if (2 * (r - g) <= 3 * Math.Max(0, g - b) + 6 || RedExcess(pixels[i]) <= around / 8 + 6)
                _markerPixels[i] = 0;
        }
    }

    private Point? FindArrow(Point sight, ReadOnlySpan<int> pixels, TargetMarkerColor color, bool rankContrast, Point? previous)
    {
        // A swung white sight can put one of its own bars directly at the
        // direction-pointer radius. The turret's measured sight supplies this mask.
        if (color == TargetMarkerColor.White && HasWhiteSightStrokes(pixels, sight))
        {
            for (int dy = -67; dy <= 67; dy++)
            for (int dx = -67; dx <= 67; dx++)
            {
                int x = Math.Abs(dx), y = Math.Abs(dy), r2 = dx * dx + dy * dy;
                if ((x >= 35 && y <= 6) || (y >= 35 && x <= 6) ||
                    (r2 >= 53 * 53 && r2 <= 62 * 62) || (y <= 28 && r2 >= 44 * 44 && r2 <= 54 * 54))
                    _markerPixels[(sight.Y + dy) * Size + sight.X + dx] = 0;
            }
        }
        // The white ammo readouts flank the Starfarer sight at the pointer's radius.
        var c = new Point(Middle, Middle);
        bool ammo = HasWhiteAmmoReadout(pixels, sight, -1) && HasWhiteAmmoReadout(pixels, sight, 1);
        _arrows.Clear();
        // In the extended projection the pyramid tapers outward, with its box
        // farther inward on the same bearing.
        for (int y = c.Y - 149; y <= c.Y + 149; y++)
        for (int x = c.X - 149; x <= c.X + 149; x++)
        {
            if (_markerPixels[y * Size + x] == 0) continue;
            int dx = x - c.X, dy = y - c.Y;
            bool overReadout = ammo && Math.Abs(y - sight.Y) <= 11 && Math.Abs(x - sight.X) is >= 95 and <= 142;
            if (overReadout && color == TargetMarkerColor.White) continue;
            var squared = dx * dx + dy * dy;
            if (squared < 117 * 117 || squared > 145 * 145) continue;
            var length = Math.Sqrt(squared);
            double ux = dx / length, uy = dy / length;
            int At(int along, int across) => (y + (int)Math.Round(uy * along + ux * across)) * Size
                + x + (int)Math.Round(ux * along - uy * across);

            if (_markerPixels[At(0, 6)] != 0 || _markerPixels[At(0, -6)] != 0) continue;
            // The fine pointer can appear as an outline or be partly crossed by a cyan
            // sight bar. Count its length along this bearing across several parallel rows.
            int occupied = 0, ink = 0, brightPointer = 0;
            for (int along = -4; along <= 8; along++)
            {
                int row = 0;
                for (int across = -2; across <= 2; across++)
                {
                    int i = At(along, across);
                    var value = _markerPixels[i];
                    if (value != 0) row++;
                    if (IsArrowCore(value, pixels[i], color)) brightPointer++;
                }
                if (row > 0) occupied++;
                ink += row;
            }
            if (occupied < 9 || ink < 14 || brightPointer < 3) continue;
            int boxPixels = 0, brightBox = 0;
            int minAlong = 0, maxAlong = -26, minAcross = 6, maxAcross = -6;
            for (int along = -26; along <= -12; along++)
            for (int across = -6; across <= 6; across++)
            {
                int i = At(along, across);
                var value = _markerPixels[i];
                if (value == 0) continue;
                boxPixels++;
                if (IsArrowCore(value, pixels[i], color)) brightBox++;
                if (overReadout)
                {
                    minAlong = Math.Min(minAlong, along); maxAlong = Math.Max(maxAlong, along);
                    minAcross = Math.Min(minAcross, across); maxAcross = Math.Max(maxAcross, across);
                }
            }
            // Where the last digit crosses the pointer, an edge-on red backing box
            // can survive as a short transverse bar. It must be separate from the pointer.
            bool edgeOn = overReadout && color == TargetMarkerColor.Red && boxPixels is >= 9 and <= 35 &&
                brightBox >= 6 && maxAlong - minAlong <= 3 && maxAcross - minAcross >= 6;
            if (edgeOn)
            {
                bool gap = false;
                for (int along = -11; along <= -5 && !gap; along++)
                    gap = _markerPixels[At(along, -1)] == 0 && _markerPixels[At(along, 0)] == 0 && _markerPixels[At(along, 1)] == 0;
                edgeOn = gap;
            }
            if ((!edgeOn && boxPixels < 20) || brightBox < 3 || !IsCompactStroke(y * Size + x)) continue;
            // The backing box has ink on both sides of an opening. A single
            // bright streak can fill both search windows without having a box.
            bool hasOpening = edgeOn;
            for (int offset = -3; offset <= 3 && !hasOpening; offset++)
            {
                int openRows = 0;
                for (int along = -27; along < -7; along++)
                {
                    int middle = At(along, offset), low = At(along, offset - 1), high = At(along, offset + 1);
                    bool open = _markerPixels[middle] == 0 && _markerPixels[low] == 0 && _markerPixels[high] == 0;
                    if (!open && color != TargetMarkerColor.Red) continue;
                    // Viewed edge-on, the box has two red ends separated by a dimmer red face.
                    int edge = open ? 0 : Math.Max(75,
                        40 + Math.Max(RedExcess(pixels[middle]), Math.Max(RedExcess(pixels[low]), RedExcess(pixels[high]))));
                    bool left = false, right = false;
                    for (int side = 3; side <= 8 && !(left && right); side++)
                    {
                        int l = At(along, offset - side), r = At(along, offset + side);
                        left |= _markerPixels[l] != 0 && (open || RedExcess(pixels[l]) >= edge);
                        right |= _markerPixels[r] != 0 && (open || RedExcess(pixels[r]) >= edge);
                    }
                    if (left && right && ++openRows >= 2) { hasOpening = true; break; }
                }
            }
            if (!hasOpening) continue;
            int contrast = 0;
            if (rankContrast)
            {
                for (int along = -3; along <= 6; along++)
                {
                    int peak = int.MinValue;
                    for (int across = -2; across <= 2; across++) peak = Math.Max(peak, RedExcess(pixels[At(along, across)]));
                    contrast += peak - Math.Max(RedExcess(pixels[At(along, -7)]), RedExcess(pixels[At(along, 7)]));
                }
                if (contrast <= 220) continue;
            }
            var point = new Point(x, y);
            // A plain loop: a lambda capturing this iteration's locals allocated a closure for every scanned pixel.
            int group = -1;
            for (int a = 0; a < _arrows.Count; a++)
                if (DistanceSquared(_arrows[a].Position, point) <= 24 * 24) { group = a; break; }
            if (group < 0) _arrows.Add((point, contrast));
            else if (contrast > _arrows[group].Score) _arrows[group] = (point, contrast);
        }
        if (_arrows.Count == 0) return null;
        if (_arrows.Count == 1) return _arrows[0].Position;
        if (previous is { } last)
        {
            var nearest = _arrows[0];
            for (int a = 1; a < _arrows.Count; a++)
                if (DistanceSquared(_arrows[a].Position, last) < DistanceSquared(nearest.Position, last)) nearest = _arrows[a];
            if (DistanceSquared(nearest.Position, last) <= 24 * 24) return nearest.Position;
        }
        if (!rankContrast) return null;
        _arrows.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        return _arrows[0].Score - _arrows[1].Score >= 80 ? _arrows[0].Position : null;
    }

    private static bool HasWhiteSightStrokes(ReadOnlySpan<int> pixels, Point center)
    {
        int origin = center.Y * Size + center.X, hits = 0;
        ReadOnlySpan<int> directions = [1, -1, Size, -Size];
        foreach (int direction in directions)
        for (int distance = 46; distance <= 54; distance++)
        {
            if (!IsTargetPixel(pixels[origin + direction * distance], TargetMarkerColor.White)) continue;
            hits++;
            break;
        }
        return hits >= 2;
    }
}
