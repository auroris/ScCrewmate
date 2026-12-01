using System.Diagnostics;
using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

public sealed class YoloHudTests
{
    private const int Width = 1920;
    private const int Height = 1080;

    [Fact]
    public void MovingCropOriginTracksAnywhereOnScreenWithoutCenterLockIn()
    {
        Assert.Equal((0, 0), YoloCropHelper.ComputeCropOrigin(Width, Height, 50, 40));
        Assert.Equal((Width - 512, Height - 512), YoloCropHelper.ComputeCropOrigin(Width, Height, 1890, 1050));
        Assert.Equal((1400 - 256, 300 - 256), YoloCropHelper.ComputeCropOrigin(Width, Height, 1400, 300));
    }

    [Fact]
    public void SweepTilesCoverEntireScreenWithOverlap()
    {
        var tiles = YoloCropHelper.ComputeSweepTiles(Width, Height);
        Assert.Equal(12, tiles.Length);
        Assert.Contains((0, 0), tiles);
        Assert.Contains((Width - 512, Height - 512), tiles);

        // Verify every pixel of 1920x1080 is inside at least one tile.
        for (int y = 0; y < Height; y += 37)
        for (int x = 0; x < Width; x += 41)
        {
            Assert.Contains(tiles, t => x >= t.Left && x < t.Left + 512 && y >= t.Top && y < t.Top + 512);
        }

        // Verify ultrawide scales automatically too.
        var ultrawide = YoloCropHelper.ComputeSweepTiles(2560, 1080);
        Assert.True(ultrawide.Length > 12);
        Assert.Contains((2560 - 512, 1080 - 512), ultrawide);
    }

    [Fact]
    public void PackCropNchwSeparatesRgbPlanesAtArbitraryOffset()
    {
        var frame = new int[Width * Height];
        const int left = 700, top = 300;
        const int px = 123, py = 45;
        frame[(top + py) * Width + (left + px)] = unchecked((int)0xFF_CC_66_33); // R=0xCC, G=0x66, B=0x33

        var buffer = new float[YoloCropHelper.TileFloats];
        YoloCropHelper.PackCropNchw(frame, Width, left, top, buffer, batchIndex: 0);

        int idx = py * YoloCropHelper.CropSize + px;
        Assert.Equal(0xCC / 255f, buffer[idx], 5);
        Assert.Equal(0x66 / 255f, buffer[YoloCropHelper.TilePlanePixels + idx], 5);
        Assert.Equal(0x33 / 255f, buffer[2 * YoloCropHelper.TilePlanePixels + idx], 5);
    }

    [Fact]
    public void BytePackingMatchesFloatPackingScaledBy255()
    {
        // Every channel value at an unaligned origin, so the vector and tail paths both run.
        var frame = new int[Width * Height];
        for (int i = 0; i < frame.Length; i++) frame[i] = (int)((uint)i * 2654435761u) | unchecked((int)0xFF000000);
        const int left = 333, top = 211;

        var floats = new float[2 * YoloCropHelper.TileFloats];
        var bytes = new byte[2 * YoloCropHelper.TileFloats];
        YoloCropHelper.PackCropNchw(frame, Width, left, top, floats, batchIndex: 1);
        YoloCropHelper.PackCropNchw(frame, Width, left, top, bytes, batchIndex: 1);

        for (int i = 0; i < bytes.Length; i++)
            Assert.Equal(floats[i], bytes[i] * (1.0f / 255.0f));
        Assert.Equal(0, bytes[..YoloCropHelper.TileFloats].Max());
        Assert.Equal(255, bytes.Max());
    }

    [Fact]
    public void DecodeBatchOutputAppliesTileOffsetsEdgeFilterArrowRingAndNms()
    {
        // Two overlapping tiles, 4 anchors each, layout [2, 6, 4].
        const int batch = 2, channels = 6, anchors = 4;
        var output = new float[batch * channels * anchors];

        void Set(int b, int a, float cx, float cy, float w, float h, float arrowScore, float bracketScore)
        {
            int o = b * channels * anchors;
            output[o + a] = cx;
            output[o + anchors + a] = cy;
            output[o + 2 * anchors + a] = w;
            output[o + 3 * anchors + a] = h;
            output[o + 4 * anchors + a] = arrowScore;
            output[o + 5 * anchors + a] = bracketScore;
        }

        var origins = new (int Left, int Top)[] { (469, 284), (938, 284) };

        // Tile 0, anchor 0: valid bracket at global (960, 540), conf 0.80
        Set(0, 0, 960 - 469, 540 - 284, 72, 72, 0.01f, 0.80f);
        // Tile 1, anchor 0: overlapping duplicate of same bracket at global (964, 542), lower conf 0.65 -> suppressed by NMS
        Set(1, 0, 964 - 938, 542 - 284, 70, 70, 0.01f, 0.65f);
        // Tile 0, anchor 1: clipped right on tile edge (cx=3 < 6) -> rejected in multi-tile sweep
        Set(0, 1, 3, 200, 50, 50, 0.01f, 0.90f);
        // Tile 1, anchor 2: valid bearing arrow at global (960 + 150, 540), radius=150 (in [96, 255])
        Set(1, 2, 1110 - 938, 540 - 284, 38, 38, 0.42f, 0.01f);
        // Tile 1, anchor 1: spurious arrow far outside bearing ring at global (1400, 540), radius=440 -> rejected
        Set(1, 1, 1400 - 938, 540 - 284, 38, 38, 0.70f, 0.01f);

        var dets = YoloCropHelper.DecodeBatchOutput(output, batch, channels, anchors, origins, Width, Height);

        Assert.Equal(2, dets.Count);
        Assert.Equal(TargetCue.Brackets, dets[0].Cue);
        Assert.Equal(960, dets[0].X, 1);
        Assert.Equal(540, dets[0].Y, 1);
        Assert.Equal(TargetCue.DirectionArrow, dets[1].Cue);
        Assert.Equal(1110, dets[1].X, 1);
        Assert.Equal(540, dets[1].Y, 1);
    }

    [Fact]
    public void HybridModeUsesMovingCropAndLowerContinuationThresholdOnRuleDropout()
    {
        var mock = new StubNeuralDetector();
        var hud = new TurretHud(TargetMarkerColor.Red, mock, HudDetectionMode.Hybrid);
        long t0 = 10_000_000;
        long frameStep = Stopwatch.Frequency / 30;

        // Frame 1 & 2: confirm unnamed red brackets in rule-based detector.
        var frameWithSightAndShip = BuildSyntheticFrame(sightGreen: false, redShipAt: (1060, 540));
        _ = hud.Read(frameWithSightAndShip, Width, Height, t0);
        var s2 = hud.Read(frameWithSightAndShip, Width, Height, t0 + frameStep);
        Assert.Equal(AimRing.Idle, s2.Ring);
        Assert.Equal(TargetCue.Brackets, s2.Cue);
        Assert.False(s2.NeuralDetection);
        int cropsBefore = mock.CropCalls;
        int sweepsBefore = mock.SweepCalls;

        // Frame 3: confirmed rule-based track stays active -> neural detector NOT called (0 ms overhead).
        var s3 = hud.Read(frameWithSightAndShip, Width, Height, t0 + 2 * frameStep);
        Assert.Equal(TargetCue.Brackets, s3.Cue);
        Assert.False(s3.NeuralDetection);
        Assert.Equal(cropsBefore, mock.CropCalls);
        Assert.Equal(sweepsBefore, mock.SweepCalls);

        // Frame 4: ship brackets partially occluded so rule-based misses -> hybrid invokes ONE moving 512x512 crop
        // right on the predicted locality and accepts a lower continuation confidence (0.28 < 0.50 acquire, >= 0.21 continue)!
        var frameOccluded = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        var occludedBox = new NeuralHudDetection(1066, 542, TargetCue.Brackets, Confidence: 0.28, SizePx: 54);
        PaintBracketCorners(frameOccluded, occludedBox, TargetMarkerColor.Red);
        mock.NextCropDetections = [occludedBox];
        var s4 = hud.Read(frameOccluded, Width, Height, t0 + 3 * frameStep);

        Assert.Equal(TargetCue.Brackets, s4.Cue);
        Assert.True(s4.NeuralDetection);
        Assert.Equal(cropsBefore + 1, mock.CropCalls);
        Assert.Equal(sweepsBefore, mock.SweepCalls);
        Assert.InRange(mock.LastCropCenter.X, 1020, 1100);
        Assert.InRange(mock.LastCropCenter.Y, 500, 580);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void BriefSightLossKeepsTheTrackForTheMovingCrop(int missedFrames)
    {
        var mock = new StubNeuralDetector();
        var hud = new TurretHud(TargetMarkerColor.Red, mock, HudDetectionMode.Hybrid);
        long t0 = 60_000_000, frameStep = Stopwatch.Frequency / 30;
        var frameWithShip = BuildSyntheticFrame(sightGreen: false, redShipAt: (1060, 540));
        _ = hud.Read(frameWithShip, Width, Height, t0);
        Assert.Equal(TargetCue.Brackets, hud.Read(frameWithShip, Width, Height, t0 + frameStep).Cue);

        // A canopy strut or a flash hides the whole sight. Probing the other sight scales must not discard the track.
        var hidden = new int[Width * Height];
        for (int n = 0; n < missedFrames; n++)
            Assert.Equal(AimRing.Unseen, hud.Read(hidden, Width, Height, t0 + (2 + n) * frameStep).Ring);

        // The sight returns with the brackets occluded: the moving crop resumes on the predicted ship at once.
        int sweepsBefore = mock.SweepCalls;
        var resumedFrame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        var resumedBox = new NeuralHudDetection(1064, 542, TargetCue.Brackets, Confidence: 0.28, SizePx: 54);
        PaintBracketCorners(resumedFrame, resumedBox, TargetMarkerColor.Red);
        mock.NextCropDetections = [resumedBox];
        var resumed = hud.Read(resumedFrame, Width, Height,
            t0 + (2 + missedFrames) * frameStep);

        Assert.Equal(TargetCue.Brackets, resumed.Cue);
        Assert.True(resumed.NeuralDetection);
        Assert.Equal(sweepsBefore, mock.SweepCalls);
        Assert.InRange(mock.LastCropCenter.X, 1020, 1100);
    }

    [Fact]
    public void CoastingAfterACropMissSweepsTheScreenAboutEveryThirdCapture()
    {
        var mock = new StubNeuralDetector();
        var hud = new TurretHud(selectedColor: null, mock, HudDetectionMode.YoloOnly);
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        long t0 = 70_000_000, slow = Stopwatch.Frequency / 30, fast = Stopwatch.Frequency / 60;
        var b1 = new NeuralHudDetection(1420, 340, TargetCue.Brackets, Confidence: 0.72, SizePx: 64);
        var b2 = new NeuralHudDetection(1430, 344, TargetCue.Brackets, Confidence: 0.68, SizePx: 64);
        PaintBracketCorners(frame, b1, TargetMarkerColor.Red);
        PaintBracketCorners(frame, b2, TargetMarkerColor.Red);
        mock.NextSweepDetections = [b1];
        _ = hud.Read(frame, Width, Height, t0);
        mock.NextCropDetections = [b2];
        Assert.Equal(TargetCue.Brackets, hud.Read(frame, Width, Height, t0 + slow).Cue);

        // The target vanishes. The confirmed locality coasts for 250 ms; fourteen 60 Hz captures fall inside it.
        mock.NextCropDetections = [];
        mock.NextSweepDetections = [];
        int crops = mock.CropCalls, sweeps = mock.SweepCalls;
        for (int n = 1; n <= 14; n++)
            Assert.Equal(TargetCue.None, hud.Read(frame, Width, Height, t0 + slow + n * fast).Cue);

        Assert.Equal(crops + 14, mock.CropCalls);
        Assert.InRange(mock.SweepCalls - sweeps, 1, 5);
    }

    [Fact]
    public void AThrowingDetectorFallsBackToRulesAndRetriesOnceAfterThirtySeconds()
    {
        var detector = new ThrowingNeuralDetector();
        var hud = new TurretHud(TargetMarkerColor.Red, detector, HudDetectionMode.YoloOnly);
        var failures = new List<Exception>();
        hud.NeuralDetectorFailed += failures.Add;
        var frameWithShip = BuildSyntheticFrame(sightGreen: false, redShipAt: (1060, 540));
        long t0 = 80_000_000, frameStep = Stopwatch.Frequency / 30;

        var first = hud.Read(frameWithShip, Width, Height, t0);
        Assert.Equal(AimRing.Idle, first.Ring);
        Assert.True(hud.NeuralDisabled);
        Assert.Single(failures);
        int calls = detector.Calls;

        // YoloOnly drops to the rule reader, which confirms the unnamed brackets over two captures.
        _ = hud.Read(frameWithShip, Width, Height, t0 + frameStep);
        var rules = hud.Read(frameWithShip, Width, Height, t0 + 2 * frameStep);
        Assert.Equal(TargetCue.Brackets, rules.Cue);
        Assert.False(rules.NeuralDetection);
        Assert.Equal(calls, detector.Calls);

        // After 30 s the reader tries the detector once more. A second failure leaves it on rules for good.
        var occluded = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        long later = t0 + 31 * Stopwatch.Frequency;
        Assert.Equal(AimRing.Idle, hud.Read(occluded, Width, Height, later).Ring);
        Assert.Equal(calls + 1, detector.Calls);
        Assert.True(hud.NeuralDisabled);
        Assert.Single(failures);
        _ = hud.Read(occluded, Width, Height, later + 31 * Stopwatch.Frequency);
        Assert.Equal(calls + 1, detector.Calls);
    }

    [Fact]
    public void NeuralMarkerColorOfALargeBoxComesFromItsCornersNotItsHull()
    {
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        const int cx = 1400, cy = 380;
        // A red-lit hull fills the middle of a large white-cornered ship box.
        for (int y = cy - 30; y <= cy + 30; y++) frame.AsSpan(y * Width + cx - 30, 61).Fill(0xE02820);
        foreach (int sx in new[] { -1, 1 })
        foreach (int sy in new[] { -1, 1 })
        for (int arm = 0; arm < 20; arm++)
        for (int w = 0; w < 2; w++)
        {
            frame[(cy + sy * (90 - w)) * Width + cx + sx * (90 - arm)] = 0xEAEAEA;
            frame[(cy + sy * (90 - arm)) * Width + cx + sx * (90 - w)] = 0xEAEAEA;
        }
        var box = new NeuralHudDetection(cx, cy, TargetCue.Brackets, 0.80, 200);
        using var mock = new StubNeuralDetector { NextSweepDetections = [box], NextCropDetections = [box] };
        var hud = new TurretHud(selectedColor: null, mock, HudDetectionMode.YoloOnly);
        _ = hud.Read(frame, Width, Height, Stopwatch.Frequency);
        var sight = hud.Read(frame, Width, Height, Stopwatch.Frequency + Stopwatch.Frequency / 10);

        Assert.Equal(TargetCue.Brackets, sight.Cue);
        Assert.Equal(TargetMarkerColor.White, sight.MarkerColor);
    }

    [Fact]
    public void DecoderKeepsBearingArrowsOfEveryEnlargedSight()
    {
        var decoded = YoloCropHelper.DecodedArrowRadius;
        foreach (double scale in YoloCropHelper.SupportedSightScales)
        {
            var (min, max) = YoloCropHelper.ArrowOrbitRadius(scale);
            Assert.True(min >= decoded.Min && max <= decoded.Max, $"scale {scale}: {min}-{max} outside {decoded}");
        }

        // A 1.85x arrow 280 px out and a 2.1x arrow 320 px out survive decoding; a mark 440 px out does not.
        const int anchors = 3;
        var output = new float[6 * anchors];
        void Set(int a, float cx, float cy, float arrowScore)
        {
            output[a] = cx;
            output[anchors + a] = cy;
            output[2 * anchors + a] = output[3 * anchors + a] = 36;
            output[4 * anchors + a] = arrowScore;
        }
        var origin = new (int Left, int Top)[] { (0, 0) };
        Set(0, 960 + 280, 540, 0.6f);
        Set(1, 960, 540 - 320, 0.5f);
        Set(2, 960 + 440, 540, 0.7f);
        var dets = YoloCropHelper.DecodeBatchOutput(output, 1, 6, anchors, origin, Width, Height);
        Assert.Equal(2, dets.Count);
        Assert.All(dets, d => Assert.Equal(TargetCue.DirectionArrow, d.Cue));
        Assert.DoesNotContain(dets, d => d.X > 1300);
    }

    [Fact]
    public void YoloOnlyModeRequiresTwoFramesOnColdStartThenFollowsWithMovingCrop()
    {
        var mock = new StubNeuralDetector();
        var hud = new TurretHud(selectedColor: null, mock, HudDetectionMode.YoloOnly);
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        long t0 = 20_000_000;
        long frameStep = Stopwatch.Frequency / 30; // ~33 ms

        // Frame 1 (cold start): runs full-screen sweep; single detection seeds tentative track (withheld to reject flashes).
        var d1 = new NeuralHudDetection(1420, 340, TargetCue.Brackets, Confidence: 0.72, SizePx: 64);
        var d2 = new NeuralHudDetection(1430, 344, TargetCue.Brackets, Confidence: 0.68, SizePx: 64);
        var d3 = new NeuralHudDetection(1442, 349, TargetCue.Brackets, Confidence: 0.25, SizePx: 64);
        PaintBracketCorners(frame, d1, TargetMarkerColor.Red);
        PaintBracketCorners(frame, d2, TargetMarkerColor.Red);
        PaintBracketCorners(frame, d3, TargetMarkerColor.Red);
        mock.NextSweepDetections = [d1];
        var s1 = hud.Read(frame, Width, Height, t0);
        Assert.Equal(AimRing.Idle, s1.Ring);
        Assert.Equal(TargetCue.None, s1.Cue);
        Assert.Equal(1, mock.SweepCalls);
        Assert.Equal(0, mock.CropCalls);

        // Frame 2: tentative anchor positions a single moving 512x512 crop at (1420, 340) (far off-center!),
        // confirms the target on frame 2 without another full-screen sweep!
        mock.NextCropDetections = [d2];
        var s2 = hud.Read(frame, Width, Height, t0 + frameStep);
        Assert.Equal(TargetCue.Brackets, s2.Cue);
        Assert.True(s2.NeuralDetection);
        Assert.Equal(1, mock.SweepCalls);
        Assert.Equal(1, mock.CropCalls);
        Assert.InRange(mock.LastCropCenter.X, 1410, 1430);
        Assert.InRange(mock.LastCropCenter.Y, 330, 350);

        // Frame 3: moving target partially dims to confidence 0.25 -> accepted inside predicted locality!
        mock.NextCropDetections = [d3];
        var s3 = hud.Read(frame, Width, Height, t0 + 2 * frameStep);
        Assert.Equal(TargetCue.Brackets, s3.Cue);
        Assert.True(s3.NeuralDetection);
        Assert.Equal(1, mock.SweepCalls);
        Assert.Equal(2, mock.CropCalls);
    }

    [Fact]
    public void GreenRingSuppressesSpuriousNeuralBearingArrows()
    {
        var mock = new StubNeuralDetector();
        var hud = new TurretHud(selectedColor: null, mock, HudDetectionMode.YoloOnly);
        var greenFrame = BuildSyntheticFrame(sightGreen: true, redShipAt: null);
        long t0 = 30_000_000;
        long frameStep = Stopwatch.Frequency / 30;

        mock.NextSweepDetections = [new NeuralHudDetection(1110, 540, TargetCue.DirectionArrow, Confidence: 0.85, SizePx: 36)];
        mock.NextCropDetections = mock.NextSweepDetections;
        var s1 = hud.Read(greenFrame, Width, Height, t0);
        var s2 = hud.Read(greenFrame, Width, Height, t0 + 3 * frameStep);

        Assert.Equal(AimRing.Green, s1.Ring);
        Assert.Equal(TargetCue.None, s1.Cue);
        Assert.Equal(TargetCue.None, s2.Cue);
    }

    [Fact]
    public void PinnedRedAcceptsThinRedBearingArrowBesideBrightTextAndHandsOffToStrongBrackets()
    {
        var mock = new StubNeuralDetector();
        var hud = new TurretHud(TargetMarkerColor.Red, mock, HudDetectionMode.YoloOnly);
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);

        // Draw a tiny 1-px red bearing arrow (~12 red pixels) right beside bright white text pixels (like "1 - GUNS (ALL)")
        const int ax = 966, ay = 661;
        int red = unchecked((int)0xFF_DC_24_20);
        int white = unchecked((int)0xFF_E6_E6_E6);
        for (int i = 0; i < 6; i++)
        {
            frame[(ay + i) * Width + (ax - i)] = red;
            frame[(ay + i) * Width + (ax + i)] = red;
        }
        for (int y = ay + 6; y <= ay + 12; y++)
        for (int x = ax - 10; x <= ax + 10; x++)
            frame[y * Width + x] = white;

        long t0 = 40_000_000, step = Stopwatch.Frequency / 30;
        mock.NextSweepDetections = [new NeuralHudDetection(ax, ay, TargetCue.DirectionArrow, Confidence: 0.25, SizePx: 32)];
        mock.NextCropDetections = [new NeuralHudDetection(ax, ay + 2, TargetCue.DirectionArrow, Confidence: 0.24, SizePx: 32)];

        // Frame 1 seeds tentative, Frame 2 confirms the thin red bearing arrow despite nearby white pixels!
        Assert.Equal(TargetCue.None, hud.Read(frame, Width, Height, t0).Cue);
        var s2 = hud.Read(frame, Width, Height, t0 + step);
        Assert.Equal(TargetCue.DirectionArrow, s2.Cue);
        Assert.True(s2.NeuralDetection);

        // Frame 3: target ship enters the screen far to the left -> immediate handoff from DirectionArrow to strong Brackets!
        var leftShip = new NeuralHudDetection(544, 616, TargetCue.Brackets, Confidence: 0.78, SizePx: 54);
        PaintBracketCorners(frame, leftShip, TargetMarkerColor.Red);
        mock.NextCropDetections = [];
        mock.NextSweepDetections = [leftShip];
        var s3 = hud.Read(frame, Width, Height, t0 + 2 * step);
        Assert.Equal(TargetCue.Brackets, s3.Cue);
        Assert.True(s3.NeuralDetection);
    }

    [Fact]
    public void RedTraversalLimitCrosshairDoesNotSelfLockOnOwnBars()
    {
        var mock = new StubNeuralDetector();
        var hud = new TurretHud(TargetMarkerColor.Red, mock, HudDetectionMode.YoloOnly);
        // Synthetic frame with bright red/orange 45-degree rolled crosshair bars at bottom of sight travel (dx=0, dy=+145)
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        Array.Clear(frame);
        const int cx = Width / 2, cy = Height / 2 + 145;
        int ringColor = unchecked((int)0xFF_90_A8_B8);
        int redBar = unchecked((int)0xFF_F5_38_28);
        for (int a = 0; a < 360; a++)
        {
            double rad = a * Math.PI / 180.0;
            int x = cx + (int)Math.Round(57 * Math.Cos(rad));
            int y = cy + (int)Math.Round(57 * Math.Sin(rad));
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                frame[(y + dy) * Width + (x + dx)] = ringColor;
        }
        // Draw 4 bright red bars rotated 45 degrees at radius 40..62
        for (int q = 0; q < 4; q++)
        {
            double rad = (45 + q * 90) * Math.PI / 180.0;
            double ux = Math.Cos(rad), uy = Math.Sin(rad);
            double px = -uy, py = ux;
            for (int r = 40; r <= 62; r++)
            for (int w = -2; w <= 2; w++)
            {
                int x = cx + (int)Math.Round(r * ux + w * px);
                int y = cy + (int)Math.Round(r * uy + w * py);
                frame[y * Width + x] = redBar;
            }
        }

        long t0 = 50_000_000, step = Stopwatch.Frequency / 30;
        // Fake arrow right on the top red crosshair bar (960, 540+145-50 = 635) AND fake bracket right on crosshair center
        mock.NextSweepDetections =
        [
            new NeuralHudDetection(cx, cy - 50, TargetCue.DirectionArrow, Confidence: 0.80, SizePx: 36),
            new NeuralHudDetection(cx, cy, TargetCue.Brackets, Confidence: 0.85, SizePx: 64),
        ];
        mock.NextCropDetections = mock.NextSweepDetections;

        Assert.Equal(TargetCue.None, hud.Read(frame, Width, Height, t0).Cue);
        var s2 = hud.Read(frame, Width, Height, t0 + 3 * step);
        Assert.Equal(AimRing.Idle, s2.Ring);
        Assert.Equal(TargetCue.None, s2.Cue);
        Assert.True(s2.SightLimitReached);

        // Normal white crosshair does not trigger SightLimitReached.
        var normalFrame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        Assert.False(new TurretHud(TargetMarkerColor.Red, mock, HudDetectionMode.RulesOnly).Read(normalFrame, Width, Height, t0).SightLimitReached);

        // Meanwhile, a REAL enemy ship high in the windshield at (900, 210) is NOT blocked and confirms cleanly!
        var real1 = new NeuralHudDetection(900, 210, TargetCue.Brackets, Confidence: 0.78, SizePx: 54);
        var real2 = new NeuralHudDetection(902, 212, TargetCue.Brackets, Confidence: 0.76, SizePx: 54);
        PaintBracketCorners(frame, real1, TargetMarkerColor.Red);
        mock.NextSweepDetections = [real1];
        mock.NextCropDetections = [real2];
        Assert.Equal(TargetCue.None, hud.Read(frame, Width, Height, t0 + 6 * step).Cue);
        var acquired = hud.Read(frame, Width, Height, t0 + 7 * step);
        Assert.Equal(TargetCue.Brackets, acquired.Cue);
    }

    [Theory]
    [InlineData(TargetMarkerColor.Red, TargetMarkerColor.White, TargetCue.None)]
    [InlineData(TargetMarkerColor.White, TargetMarkerColor.Red, TargetCue.None)]
    [InlineData(TargetMarkerColor.Red, null, TargetCue.None)]
    [InlineData(TargetMarkerColor.Red, TargetMarkerColor.Red, TargetCue.DirectionArrow)]
    [InlineData(TargetMarkerColor.White, TargetMarkerColor.White, TargetCue.DirectionArrow)]
    public void PinnedNeuralArrowRequiresItsOwnColor(TargetMarkerColor pinned, TargetMarkerColor? observed, TargetCue expected)
    {
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        var arrow = new NeuralHudDetection(1110, 540, TargetCue.DirectionArrow, 0.90, 28);
        if (observed is { } color) PaintMarker(frame, arrow, color);

        var sight = ReadRepeatedNeuralFrame(frame, pinned, arrow);

        Assert.Equal(expected, sight.Cue);
        if (expected == TargetCue.DirectionArrow) Assert.Equal(pinned, sight.MarkerColor);
    }

    [Theory]
    [InlineData(TargetMarkerColor.White, true, TargetCue.DirectionArrow)]
    [InlineData(TargetMarkerColor.White, false, TargetCue.DirectionArrow)]
    [InlineData(TargetMarkerColor.Red, true, TargetCue.Brackets)]
    [InlineData(TargetMarkerColor.Red, false, TargetCue.Brackets)]
    public void OnlyEligibleStrongBracketsSuppressRedArrow(TargetMarkerColor boxColor, bool boxFirst, TargetCue expected)
    {
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        var arrow = new NeuralHudDetection(1110, 540, TargetCue.DirectionArrow, 0.90, 28);
        var box = new NeuralHudDetection(1250, 370, TargetCue.Brackets, 0.80, 48);
        PaintMarker(frame, arrow, TargetMarkerColor.Red);
        PaintMarker(frame, box, boxColor);

        var sight = ReadRepeatedNeuralFrame(frame, TargetMarkerColor.Red, boxFirst ? [box, arrow] : [arrow, box]);

        Assert.Equal(expected, sight.Cue);
        Assert.Equal(TargetMarkerColor.Red, sight.MarkerColor);
        Assert.True(sight.NeuralDetection);
    }

    [Fact]
    public void RejectsNeuralBracketsInHudSidePanelsDuringColdStart()
    {
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        var leftAmmo = new NeuralHudDetection(195, 360, TargetCue.Brackets, 0.85, 44);
        var rightHologram = new NeuralHudDetection(1735, 530, TargetCue.Brackets, 0.88, 64);
        PaintMarker(frame, leftAmmo, TargetMarkerColor.Red);
        PaintMarker(frame, rightHologram, TargetMarkerColor.Red);

        Assert.Equal(TargetCue.None, ReadRepeatedNeuralFrame(frame, TargetMarkerColor.Red, leftAmmo).Cue);
        Assert.Equal(TargetCue.None, ReadRepeatedNeuralFrame(frame, TargetMarkerColor.Red, rightHologram).Cue);
    }

    [Fact]
    public void RejectsDistantNeuralBracketsWhileGreenRingIsActive()
    {
        var frame = BuildSyntheticFrame(sightGreen: true, redShipAt: null);
        var distant = new NeuralHudDetection(1480, 420, TargetCue.Brackets, 0.90, 56);
        PaintMarker(frame, distant, TargetMarkerColor.Red);

        var sight = ReadRepeatedNeuralFrame(frame, TargetMarkerColor.Red, distant);
        Assert.Equal(AimRing.Green, sight.Ring);
        Assert.Equal(TargetCue.None, sight.Cue);
    }

    [Fact]
    public void RejectsNeuralBracketsOverWarmOrangeExplosionWithoutPureRed()
    {
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        var explosion = new NeuralHudDetection(1040, 520, TargetCue.Brackets, 0.82, 64);
        // Warm orange fireball (R=220, G=140, B=45): matches broad red threshold but has zero pure HUD red.
        int orange = unchecked((int)0xFF_DC_8C_2D);
        for (int y = (int)explosion.Y - 24; y <= (int)explosion.Y + 24; y++)
            frame.AsSpan(y * Width + (int)explosion.X - 24, 49).Fill(orange);

        Assert.Equal(TargetCue.None, ReadRepeatedNeuralFrame(frame, TargetMarkerColor.Red, explosion).Cue);
    }

    [Fact]
    public void RejectsNeuralBracketsOnEmptyCrosshairWithZeroColorEvidence()
    {
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        // Mimics a large YOLO self-lock centered on the empty crosshair over dark space (0 red/white corner pixels).
        var emptyCrosshair = new NeuralHudDetection(Width / 2, Height / 2, TargetCue.Brackets, 0.75, 224);

        Assert.Equal(TargetCue.None, ReadRepeatedNeuralFrame(frame, TargetMarkerColor.Red, emptyCrosshair).Cue);
        using var mockAuto = new StubNeuralDetector { NextSweepDetections = [emptyCrosshair], NextCropDetections = [emptyCrosshair] };
        var autoHud = new TurretHud(selectedColor: null, mockAuto, HudDetectionMode.YoloOnly);
        _ = autoHud.Read(frame, Width, Height, Stopwatch.Frequency);
        Assert.Equal(TargetCue.None, autoHud.Read(frame, Width, Height, Stopwatch.Frequency + Stopwatch.Frequency / 10).Cue);
    }

    [Fact]
    public void RejectsNeuralBracketsWithRedKillFeedOnlyBelowCenter()
    {
        var frame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        var selfLock = new NeuralHudDetection(Width / 2, Height / 2, TargetCue.Brackets, 0.72, 220);
        // Paint bright red kill-feed text strictly below center (y = +95..+105), zero red in upper half.
        int red = unchecked((int)0xFF_E0_28_20);
        for (int y = Height / 2 + 95; y <= Height / 2 + 105; y++)
            frame.AsSpan(y * Width + Width / 2 - 40, 81).Fill(red);

        Assert.Equal(TargetCue.None, ReadRepeatedNeuralFrame(frame, TargetMarkerColor.Red, selfLock).Cue);
    }

    [Fact]
    public void AutoModeLatchesTargetColorEarlyAndBlocksOppositeColorNeuralDistractor()
    {
        var mock = new StubNeuralDetector();
        var hud = new TurretHud(selectedColor: null, mock, HudDetectionMode.Hybrid);
        long t0 = 90_000_000, step = Stopwatch.Frequency / 30;

        // Frame 1 & 2: acquire a red target in auto mode -> latches _activeTargetColor = Red!
        var redFrame = BuildSyntheticFrame(sightGreen: false, redShipAt: (1060, 540));
        _ = hud.Read(redFrame, Width, Height, t0);
        var acquired = hud.Read(redFrame, Width, Height, t0 + step);
        Assert.Equal(TargetCue.Brackets, acquired.Cue);
        Assert.Equal(TargetMarkerColor.Red, acquired.MarkerColor);

        // Frame 3: red target is momentarily occluded while a bright white distractor appears nearby.
        // Because auto mode holds "current target is red", YOLO rejects the white distractor!
        var whiteDistractorFrame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        var whiteDistractor = new NeuralHudDetection(1064, 542, TargetCue.Brackets, 0.85, 56);
        PaintBracketCorners(whiteDistractorFrame, whiteDistractor, TargetMarkerColor.White);
        mock.NextCropDetections = [whiteDistractor];
        mock.NextSweepDetections = [whiteDistractor];

        var occluded = hud.Read(whiteDistractorFrame, Width, Height, t0 + 2 * step);
        Assert.Equal(TargetCue.None, occluded.Cue);
    }

    [Fact]
    public void ExplicitNoTargetPanelClearsActiveTrackAndColorImmediately()
    {
        var mock = new StubNeuralDetector();
        var hud = new TurretHud(selectedColor: null, mock, HudDetectionMode.Hybrid);
        long t0 = 100_000_000, step = Stopwatch.Frequency / 30;

        // Acquire red target.
        var redFrame = BuildSyntheticFrame(sightGreen: false, redShipAt: (1060, 540));
        _ = hud.Read(redFrame, Width, Height, t0);
        var acquired = hud.Read(redFrame, Width, Height, t0 + step);
        Assert.Equal(TargetCue.Brackets, acquired.Cue);
        Assert.Equal(TargetMarkerColor.Red, acquired.MarkerColor);

        // Target explodes and right contact panel displays "NO TARGET" while residual red pixels/YOLO detection linger.
        var deadFrame = BuildSyntheticFrame(sightGreen: false, redShipAt: (1060, 540));
        PaintNoTargetPanel(deadFrame, originX: 1676, originY: 377);
        var lingering = new NeuralHudDetection(1060, 540, TargetCue.Brackets, 0.85, 56);
        mock.NextCropDetections = [lingering];
        mock.NextSweepDetections = [lingering];

        var cleared = hud.Read(deadFrame, Width, Height, t0 + 2 * step);
        Assert.True(cleared.NoTargetVisible);
        Assert.False(cleared.SelectedContactVisible);
        Assert.Equal(TargetCue.None, cleared.Cue);

        // Because NO TARGET cleared the latched red color state, a subsequent white target can now acquire immediately!
        var whiteFrame = BuildSyntheticFrame(sightGreen: false, redShipAt: null);
        var whiteShip = new NeuralHudDetection(1220, 420, TargetCue.Brackets, 0.82, 56);
        PaintBracketCorners(whiteFrame, whiteShip, TargetMarkerColor.White);
        mock.NextSweepDetections = [whiteShip];
        mock.NextCropDetections = [whiteShip];

        _ = hud.Read(whiteFrame, Width, Height, t0 + 4 * step);
        var nextTarget = hud.Read(whiteFrame, Width, Height, t0 + 5 * step);
        Assert.Equal(TargetCue.Brackets, nextTarget.Cue);
        Assert.Equal(TargetMarkerColor.White, nextTarget.MarkerColor);
    }

    private static TurretSight ReadRepeatedNeuralFrame(int[] frame, TargetMarkerColor pinned, params NeuralHudDetection[] detections)
    {
        using var mock = new StubNeuralDetector { NextSweepDetections = detections, NextCropDetections = detections };
        var hud = new TurretHud(pinned, mock, HudDetectionMode.YoloOnly);
        _ = hud.Read(frame, Width, Height, Stopwatch.Frequency);
        return hud.Read(frame, Width, Height, Stopwatch.Frequency + Stopwatch.Frequency / 10);
    }

    private static void PaintMarker(int[] frame, NeuralHudDetection detection, TargetMarkerColor color)
    {
        if (detection.Cue == TargetCue.Brackets)
        {
            PaintBracketCorners(frame, detection, color);
            return;
        }
        int pixel = color == TargetMarkerColor.Red ? 0xE02820 : 0xEAEAEA;
        for (int y = (int)detection.Y - 5; y <= (int)detection.Y + 5; y++)
            frame.AsSpan(y * Width + (int)detection.X - 5, 11).Fill(pixel);
    }

    private static void PaintBracketCorners(int[] frame, NeuralHudDetection detection, TargetMarkerColor color)
    {
        int pixel = color == TargetMarkerColor.Red ? 0xE02820 : 0xEAEAEA;
        int cx = (int)Math.Round(detection.X), cy = (int)Math.Round(detection.Y);
        int half = Math.Clamp((int)Math.Round(detection.SizePx * 0.45), 10, 180);
        foreach (int sx in new[] { -1, 1 })
        foreach (int sy in new[] { -1, 1 })
        for (int k = 0; k < 5; k++)
        {
            int x1 = cx + sx * (half - k), y1 = cy + sy * half;
            int x2 = cx + sx * half, y2 = cy + sy * (half - k);
            if (x1 >= 0 && x1 < Width && y1 >= 0 && y1 < Height) frame[y1 * Width + x1] = pixel;
            if (x2 >= 0 && x2 < Width && y2 >= 0 && y2 < Height) frame[y2 * Width + x2] = pixel;
        }
    }

    private static void PaintNoTargetPanel(int[] frame, int originX, int originY)
    {
        // Paint cyan pixels at the NO TARGET stroke positions with dark gaps beside them.
        (int X, int Y)[] strokes =
        [
            (0, 5), (3, 7), (9, 5), (15, 7), (23, 5), (36, 6), (43, 12), (46, 5),
            (50, 10), (55, 6), (62, 10), (69, 3), (77, 2), (88, 7), (97, 4), (101, 1),
        ];
        int cyan = unchecked((int)0xFF_38_C8_F0);
        foreach (var (sx, sy) in strokes)
            frame[(originY + sy) * Width + originX + sx] = cyan;
    }

    private static int[] BuildSyntheticFrame(bool sightGreen, (int X, int Y)? redShipAt)
    {
        var pixels = new int[Width * Height];
        const int cx = Width / 2, cy = Height / 2;
        int ringColor = sightGreen ? unchecked((int)0xFF_20_E8_20) : unchecked((int)0xFF_90_A8_B8);
        int barColor = unchecked((int)0xFF_C8_D8_E0);

        // Draw 57 px sight ring
        for (int a = 0; a < 360; a++)
        {
            double rad = a * Math.PI / 180.0;
            int x = cx + (int)Math.Round(57 * Math.Cos(rad));
            int y = cy + (int)Math.Round(57 * Math.Sin(rad));
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                pixels[(y + dy) * Width + (x + dx)] = ringColor;
        }
        // Draw four cardinal sight bars at offset +/- 52
        for (int t = -12; t <= 12; t++)
        for (int w = -2; w <= 2; w++)
        {
            pixels[(cy - 52 + w) * Width + (cx + t)] = barColor;
            pixels[(cy + 52 + w) * Width + (cx + t)] = barColor;
            pixels[(cy + t) * Width + (cx - 52 + w)] = barColor;
            pixels[(cy + t) * Width + (cx + 52 + w)] = barColor;
        }

        // Optional simple red chevrons matching FindBrackets (left, right, bottom)
        if (redShipAt is { } ship)
        {
            int red = unchecked((int)0xFF_E0_28_20);
            DrawChevron(pixels, ship.X - 24, ship.Y, 1, 0, red);
            DrawChevron(pixels, ship.X + 24, ship.Y, -1, 0, red);
            DrawChevron(pixels, ship.X, ship.Y + 24, 0, -1, red);
        }
        return pixels;
    }

    private static void DrawChevron(int[] pixels, int x, int y, int inX, int inY, int color)
    {
        // Tangent vector perpendicular to inward normal (arm length >= 6 to match IsChevron)
        int tx = -inY, ty = inX;
        for (int step = 0; step <= 7; step++)
        {
            pixels[(y + step * inY + step * ty) * Width + (x + step * inX + step * tx)] = color;
            pixels[(y + step * inY - step * ty) * Width + (x + step * inX - step * tx)] = color;
        }
    }

    private sealed class ThrowingNeuralDetector : INeuralHudDetector
    {
        public string ProviderName => "Throwing";
        public int Calls { get; private set; }

        public IReadOnlyList<NeuralHudDetection> DetectCrop(ReadOnlySpan<int> frame, int width, int height, double centerX, double centerY)
        {
            Calls++;
            throw new InvalidOperationException("device removed");
        }

        public IReadOnlyList<NeuralHudDetection> DetectFullScreen(ReadOnlySpan<int> frame, int width, int height)
        {
            Calls++;
            throw new InvalidOperationException("device removed");
        }

        public void Dispose() { }
    }

    private sealed class StubNeuralDetector : INeuralHudDetector
    {
        public string ProviderName => "Stub";
        public int CropCalls { get; private set; }
        public int SweepCalls { get; private set; }
        public (double X, double Y) LastCropCenter { get; private set; }
        public IReadOnlyList<NeuralHudDetection> NextCropDetections { get; set; } = [];
        public IReadOnlyList<NeuralHudDetection> NextSweepDetections { get; set; } = [];

        public IReadOnlyList<NeuralHudDetection> DetectCrop(ReadOnlySpan<int> frame, int width, int height, double centerX, double centerY)
        {
            CropCalls++;
            LastCropCenter = (centerX, centerY);
            return NextCropDetections;
        }

        public IReadOnlyList<NeuralHudDetection> DetectFullScreen(ReadOnlySpan<int> frame, int width, int height)
        {
            SweepCalls++;
            return NextSweepDetections;
        }

        public void Dispose() { }
    }
}
