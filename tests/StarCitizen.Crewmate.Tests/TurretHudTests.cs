using System.Diagnostics;
using System.Runtime.InteropServices;
using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

[Trait("Category", "Fixtures")]
public class TurretHudTests
{
    [Theory]
    [InlineData("idle", TargetCue.None, 0, 0, false)]
    [InlineData("arrow-down-left", TargetCue.DirectionArrow, -0.66, 0.45, false)]
    [InlineData("arrow-right", TargetCue.DirectionArrow, 0.79, -0.15, false)]
    [InlineData("arrow-up-right", TargetCue.DirectionArrow, 0.72, -0.35, false)]
    [InlineData("white-arrow-down-right", TargetCue.DirectionArrow, 0.41, 0.68, false)]
    [InlineData("white-dim-arrow-swing", TargetCue.DirectionArrow, -0.67, 0.44, false)]
    [InlineData("arrow-swinging-sight", TargetCue.DirectionArrow, 0.24, 0.76, false)]
    [InlineData("arrow-crossed-by-sight", TargetCue.DirectionArrow, 0.79, -0.12, false)]
    [InlineData("green-distant", TargetCue.Brackets, 0, 0, true)]
    [InlineData("brackets-up-left", TargetCue.Brackets, -0.35, -0.19, false)]
    [InlineData("green-close", TargetCue.Brackets, 0, 0, true)]
    [InlineData("ship-split-name-green", TargetCue.Brackets, 0.07, -0.08, true)]
    [InlineData("ship-split-name-idle", TargetCue.Brackets, 0.04, 0.01, false)]
    [InlineData("ship-broadside", TargetCue.Brackets, 0.51, -0.34, false)]
    [InlineData("ship-covered-corner", TargetCue.Brackets, 0.61, 0.34, false)]
    [InlineData("ship-broken-range", TargetCue.Brackets, 0.20, 0.20, true)]
    [InlineData("ship-range-under-guns", TargetCue.Brackets, -0.29, 0.40, false)]
    [InlineData("cleared", TargetCue.None, 0, 0, false)]
    [InlineData("keybinding-menu", TargetCue.None, 0, 0, false)]
    public void ReadsCapturedHud(string name, TargetCue cue, double x, double y, bool green)
    {
        var sight = new TurretHud().Read(LoadCrop(name));
        Assert.Equal(cue, sight.Cue);
        Assert.InRange(sight.X, x - 0.07, x + 0.07);
        Assert.InRange(sight.Y, y - 0.07, y + 0.07);
        Assert.Equal(green, sight.GreenRing);
    }

    [Fact]
    public void CenteredTargetKeepsTheCurrentTurnAsTheSightMoves()
    {
        const int size = TurretHud.Size, right = 42, up = 28;
        var resting = LoadCrop("green-close");
        var moving = new int[resting.Length];
        for (int y = up; y < size; y++)
            Array.Copy(resting, y * size, moving, (y - up) * size + right, size - right);

        var hud = new TurretHud();
        var idle = hud.Read(resting);
        var turning = hud.Read(moving);
        Assert.True(idle.GreenRing && turning.GreenRing);
        Assert.Equal(0, idle.X);
        Assert.Equal(0, idle.Y);
        Assert.InRange(turning.X, 0.17, 0.26);
        Assert.InRange(turning.Y, -0.17, -0.08);
    }

    [Fact]
    public void FollowsTheSquareShipBoxWithEitherSight()
    {
        const int width = 512, height = 576;
        var hud = new TurretHud();
        var distant = hud.Read(LoadCrop("ship-box-arcs", width, height), width, height);
        Assert.Equal(TargetCue.Brackets, distant.Cue);
        Assert.InRange(distant.X, -0.04, 0.02);
        Assert.InRange(distant.Y, -0.60, -0.50);
        Assert.False(distant.GreenRing);

        var rolled = hud.Read(LoadCrop("ship-box-rolled", width, height), width, height);
        Assert.Equal(TargetCue.Brackets, rolled.Cue);
        Assert.InRange(rolled.X, -0.33, -0.24);
        Assert.InRange(rolled.Y, -0.73, -0.63);
        Assert.False(rolled.GreenRing);
    }

    [Fact]
    public void AnUnlabelledBoxDoesNotSelectAShip()
    {
        const int width = 512, height = 576;
        var pixels = LoadCrop("ship-box-arcs", width, height);
        Array.Clear(pixels, 130 * width, 52 * width);
        Assert.False(new TurretHud().Read(pixels, width, height).HasTarget);
    }

    [Fact]
    public void GreenRingAndNameplateAloneDoNotIdentifyATarget()
    {
        var pixels = LoadCrop("green-close");
        for (int i = (TurretHud.Size / 2 - 60) * TurretHud.Size; i < pixels.Length; i++)
        {
            int r = (pixels[i] >> 16) & 255, g = (pixels[i] >> 8) & 255, b = pixels[i] & 255;
            if (r > g && r > b) pixels[i] = 0;
        }
        var sight = new TurretHud().Read(pixels);
        Assert.True(sight.GreenRing);
        Assert.False(sight.HasTarget);

        var arrow = LoadCrop("arrow-right");
        for (int y = 190; y < 266; y++)
            Array.Copy(arrow, y * TurretHud.Size + 342, pixels, y * TurretHud.Size + 342, 80);
        sight = new TurretHud().Read(pixels);
        Assert.True(sight.GreenRing);
        Assert.Equal(TargetCue.None, sight.Cue);
    }

    [Fact]
    public void PredictsOneFrameAheadAndNeedsAFreshMatchingNameplateDuringAnOcclusion()
    {
        const int size = TurretHud.Size;
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        var original = LoadCrop("ship-broken-range");
        var shifted = new int[original.Length];
        for (int y = 0; y < size - 4; y++)
            Array.Copy(original, y * size, shifted, (y + 4) * size + 8, size - 8);
        var hud = new TurretHud();
        Assert.Equal(TargetCue.Brackets, hud.Read(original, size, size, start).Cue);
        var moving = hud.Read(shifted, size, size, start + step);
        Assert.Equal(TargetCue.Brackets, moving.Cue);
        var offset = moving.TargetOffset!.Value;
        Assert.Equal((offset.X + 8, offset.Y + 4), moving.AimOffset);
        var sightCenter = moving.SightOffset!.Value;
        int shipX = size / 2 + sightCenter.X + offset.X, shipY = size / 2 + sightCenter.Y + offset.Y;
        var covered = (int[])shifted.Clone();
        for (int i = 0; i < 380 * size; i++)
        {
            int r = (covered[i] >> 16) & 255, g = (covered[i] >> 8) & 255, b = covered[i] & 255;
            if (r > g + 30 && r > b + 25) covered[i] = 0;
            // Also occlude the inner green lock chevrons on the ship while leaving the outer green ring intact.
            int dx = i % size - shipX, dy = i / size - shipY;
            if (dx * dx + dy * dy <= 34 * 34 && g >= 140 && g - r >= 50 && g - Math.Max(r, b) >= 35) covered[i] = 0;
        }
        var inferred = hud.Read(covered, size, size, start + 2 * step);
        Assert.Equal(TargetCue.Predicted, inferred.Cue);
        Assert.True(inferred.GreenRing);
        Assert.Null(inferred.TargetOffset);
        Assert.Equal(moving.AimOffset, inferred.AimOffset);
        Assert.Equal(TargetCue.Predicted, hud.Read(covered, size, size, start + 4 * step).Cue);
        Assert.Equal(TargetCue.None, hud.Read(covered, size, size, start + 5 * step).Cue);

        hud.Read(original, size, size, start + 6 * step);
        hud.Read(shifted, size, size, start + 7 * step);
        Array.Clear(covered, 380 * size, covered.Length - 380 * size);
        var cleared = hud.Read(covered, size, size, start + 8 * step);
        Assert.Equal(TargetCue.None, cleared.Cue);
        Assert.Null(cleared.AimOffset);
    }

    [Fact]
    public void FollowsFourFreshCornersWhileTheNameIsHiddenAndResumesUsingTheNameWhenItReturns()
    {
        const int size = TurretHud.Size;
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        var labelled = LoadCrop("ship-broken-range");
        var boxOnly = (int[])labelled.Clone();
        Array.Clear(boxOnly, 380 * size, boxOnly.Length - 380 * size);
        var hud = new TurretHud();
        Assert.Equal(TargetCue.None, hud.Read(boxOnly, size, size, start).Cue);
        var acquired = hud.Read(labelled, size, size, start + step);
        Assert.Equal(TargetCue.Brackets, acquired.Cue);
        for (int frame = 2; frame <= 8; frame++)
        {
            var observed = hud.Read(boxOnly, size, size, start + frame * step);
            Assert.Equal(TargetCue.Brackets, observed.Cue);
            Assert.True(observed.MatchedPreviousBox);
            Assert.Equal(acquired.TargetOffset, observed.TargetOffset);
        }
        var nameOnly = (int[])labelled.Clone();
        for (int i = 0; i < 380 * size; i++)
        {
            int r = (nameOnly[i] >> 16) & 255, g = (nameOnly[i] >> 8) & 255, b = nameOnly[i] & 255;
            if (r > g + 30 && r > b + 25) nameOnly[i] = 0;
        }
        Assert.Equal(TargetCue.Predicted, hud.Read(nameOnly, size, size, start + 9 * step).Cue);
        Assert.Equal(TargetCue.None, hud.Read(LoadCrop("cleared"), size, size, start + 10 * step).Cue);
        Assert.Equal(TargetCue.None, hud.Read(boxOnly, size, size, start + 11 * step).Cue);
    }

    [Fact]
    public void ABoxInADifferentPositionCannotContinueAnUnlabelledTrack()
    {
        const int size = TurretHud.Size;
        var labelled = LoadCrop("ship-broken-range");
        var shifted = new int[labelled.Length];
        for (int y = 0; y < 380; y++)
            Array.Copy(labelled, y * size, shifted, y * size + 96, size - 96);
        var hud = new TurretHud();
        long start = Stopwatch.GetTimestamp();
        Assert.Equal(TargetCue.Brackets, hud.Read(labelled, size, size, start).Cue);
        Assert.Equal(TargetCue.None, hud.Read(shifted, size, size, start + Stopwatch.Frequency / 20).Cue);
    }

    [Fact]
    public void AWhiteBoxAndNameplateCanSelectAShipButMixedColorsCannot()
    {
        const int size = TurretHud.Size;
        var original = LoadCrop("ship-broken-range");
        var white = (int[])original.Clone();
        var mixed = (int[])original.Clone();
        for (int i = 0; i < white.Length; i++)
        {
            int r = (white[i] >> 16) & 255, g = (white[i] >> 8) & 255, b = white[i] & 255;
            if (r <= 58 || r <= g + 30 || r <= b + 25) continue;
            white[i] = 0xeeeeee;
            if (i >= 380 * size) mixed[i] = white[i];
        }
        var hud = new TurretHud();
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        Assert.Equal(TargetMarkerColor.Red, hud.Read(original, size, size, start).MarkerColor);
        var ship = hud.Read(white, size, size, start + step);
        Assert.Equal(TargetMarkerColor.White, ship.MarkerColor);
        Assert.Equal(TargetCue.Brackets, ship.Cue);
        Assert.True(ship.GreenRing);
        Assert.Equal(TargetCue.None, new TurretHud().Read(mixed).Cue);
        Assert.Equal(TargetCue.None, hud.Read(LoadCrop("cleared"), size, size, start + 2 * step).Cue);
    }

    [Theory]
    [InlineData("white-ship-green-tracer", -9, -17, true)]
    [InlineData("white-ship-idle-tracer", -3, -92, false)]
    public void TracksTheSelectedWhiteShipUnderIncomingFire(string frame, int dx, int dy, bool green)
    {
        var pixels = LoadCrop(frame);
        var sight = new TurretHud().Read(pixels);
        Assert.Equal(TargetMarkerColor.White, sight.MarkerColor);
        Assert.Equal(TargetCue.Brackets, sight.Cue);
        Assert.Equal(green, sight.GreenRing);
        var position = Assert.IsType<(int X, int Y)>(sight.TargetOffset);
        Assert.InRange(position.X, dx - 3, dx + 3);
        Assert.InRange(position.Y, dy - 3, dy + 3);

        // The same captured tracers also have to be rejected when the selected
        // ship uses red markers, and when its marker disappears altogether.
        var redShip = (int[])pixels.Clone();
        var sightCenter = sight.SightOffset!.Value;
        int shipX = TurretHud.Size / 2 + sightCenter.X + position.X;
        int shipY = TurretHud.Size / 2 + sightCenter.Y + position.Y;
        for (int i = 0; i < pixels.Length; i++)
        {
            int r = pixels[i] >> 16 & 255, g = pixels[i] >> 8 & 255, b = pixels[i] & 255;
            int min = Math.Min(r, Math.Min(g, b));
            if (Math.Max(r, Math.Max(g, b)) - min > 40) continue;
            int y = i / TurretHud.Size - shipY;
            if (min >= 110 && Math.Abs(i % TurretHud.Size - shipX) <= 62 && y is >= -22 and <= 100)
                redShip[i] = r << 16;
            pixels[i] = 0;
        }
        var hostile = new TurretHud().Read(redShip);
        Assert.Equal(TargetCue.Brackets, hostile.Cue);
        Assert.Equal(green, hostile.GreenRing);
        Assert.Equal(TargetMarkerColor.Red, hostile.MarkerColor);
        var hostilePosition = Assert.IsType<(int X, int Y)>(hostile.TargetOffset);
        Assert.InRange(hostilePosition.X, dx - 3, dx + 3);
        Assert.InRange(hostilePosition.Y, dy - 3, dy + 3);
        var tracers = new TurretHud().Read(pixels);
        Assert.Equal(TargetCue.None, tracers.Cue);
        Assert.Equal(green, tracers.GreenRing);
    }

    [Fact]
    public void MeasuresThePartlyCoveredRedBoxAndDropsTheTracersThatReplaceIt()
    {
        const int width = 1920, height = 1080, side = 192, left = 540, top = 420;
        var frame = LoadCrop("cleared", width, height);
        var hud = new TurretHud(TargetMarkerColor.Red);
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 30;
        TurretSight Read(string fixture, int index)
        {
            var patch = LoadCrop(fixture, side, side);
            for (int y = 0; y < side; y++)
                Array.Copy(patch, y * side, frame, (top + y) * width + left, side);
            return hud.Read(frame, width, height, start + index * step);
        }

        Assert.Equal(TargetCue.None, Read("tracers-over-chat", 0).Cue);
        var ship = Read("vanduul-overlapping-corners", 1);
        Assert.Equal(TargetCue.Brackets, ship.Cue);
        var offset = ship.TargetOffset!.Value;
        var sight = ship.SightOffset!.Value;
        Assert.InRange(width / 2 + sight.X + offset.X, left + 96 - 5, left + 96 + 5);
        Assert.InRange(height / 2 + sight.Y + offset.Y, top + 86 - 5, top + 86 + 5);
        Assert.Equal(TargetCue.None, Read("tracers-over-chat", 2).Cue);
    }

    [Fact]
    public void SwitchesSightSizeAndDistinguishesTheStarfarerPointerFromItsWhiteAmmoReadouts()
    {
        const int width = 1920, height = 1080;
        var large = LoadCrop("starfarer-large-arrow", width, height);
        var standard = LoadCrop("green-close", width, height);
        var hud = new TurretHud();
        Assert.True(hud.Read(standard, width, height).GreenRing);
        var pointer = hud.Read(large, width, height);
        Assert.Equal(TargetMarkerColor.Red, pointer.MarkerColor);
        Assert.Equal(TargetCue.DirectionArrow, pointer.Cue);
        Assert.Equal(AimRing.Idle, pointer.Ring);
        Assert.InRange(pointer.X, 0.57, 0.68);
        Assert.InRange(pointer.Y, -0.55, -0.44);
        for (int dy = -150; dy <= -98; dy++)
            Array.Clear(large, (height / 2 + dy) * width + width / 2 + 125, 64);
        var numbersOnly = hud.Read(large, width, height);
        Assert.Equal(TargetCue.None, numbersOnly.Cue);
        Assert.Equal(AimRing.Idle, numbersOnly.Ring);
        var planet = hud.Read(LoadCrop("starfarer-red-on-planet", width, height), width, height);
        Assert.Equal(TargetMarkerColor.Red, planet.MarkerColor);
        Assert.Equal(TargetCue.DirectionArrow, planet.Cue);
        Assert.InRange(planet.X, 0.08, 0.23);
        Assert.InRange(planet.Y, -0.80, -0.75);
        var overAmmo = LoadCrop("starfarer-red-over-ammo", width, height);
        var overlap = hud.Read(overAmmo, width, height);
        Assert.Equal(AimRing.Idle, overlap.Ring);
        Assert.Equal(TargetMarkerColor.Red, overlap.MarkerColor);
        Assert.Equal(TargetCue.DirectionArrow, overlap.Cue);
        Assert.InRange(overlap.X, 0.76, 0.80);
        Assert.InRange(overlap.Y, -0.10, 0.05);
        for (int y = height / 2 - 26; y <= height / 2 + 15; y++)
        for (int x = width / 2 + 150; x <= width / 2 + 235; x++)
        {
            int i = y * width + x, pixel = overAmmo[i];
            if ((pixel >> 16 & 255) > (pixel >> 8 & 255) + 30) overAmmo[i] = 0;
        }
        Assert.Equal(TargetCue.None, hud.Read(overAmmo, width, height).Cue);
        var swung = new TurretHud().Read(LoadCrop("starfarer-deflected-white-sight", width, height), width, height);
        Assert.Equal(AimRing.Idle, swung.Ring);
        Assert.NotEqual(TargetMarkerColor.White, swung.MarkerColor);
        Assert.True(hud.Read(standard, width, height).GreenRing);
    }

    [Fact]
    public void MeasuresTheShipFromTheRolledRedStarfarerSight()
    {
        const int width = 1920, height = 1080;
        var sight = new TurretHud().Read(LoadCrop("starfarer-rolled-red-sight", width, height), width, height);
        Assert.Equal(AimRing.Idle, sight.Ring);
        Assert.Equal(TargetMarkerColor.Red, sight.MarkerColor);
        Assert.Equal(TargetCue.Brackets, sight.Cue);
        var position = Assert.IsType<(int X, int Y)>(sight.TargetOffset);
        Assert.InRange(position.X, -201, -185);
        Assert.InRange(position.Y, -85, -68);
    }

    [Theory]
    [InlineData("starfarer-green-planet", 5, -8)]
    [InlineData("starfarer-green-asteroids", 259, -91)]
    [InlineData("starfarer-green-space", -21, -150)]
    [InlineData("starfarer-green-expanded", 192, -11)]
    public void ReadsTheThinStarfarerRingAtItsNativePosition(string name, int dx, int dy)
    {
        const int width = 1920, height = 1080;
        var frame = LoadCrop(name, width, height, dx, dy);
        var hud = new TurretHud(TargetMarkerColor.Red);
        var sight = hud.Read(frame, width, height, Stopwatch.GetTimestamp());
        Assert.Equal(AimRing.Green, sight.Ring);
        Assert.Equal((dx, dy), sight.SightOffset);

        // Turn just the circumference cyan, leaving the green target pips in place.
        for (int y = -108; y <= 108; y++)
        for (int x = -108; x <= 108; x++)
        {
            int distanceSquared = x * x + y * y;
            if (distanceSquared < 82 * 82 || distanceSquared > 108 * 108) continue;
            int i = (height / 2 + dy + y) * width + width / 2 + dx + x, pixel = frame[i];
            int green = pixel >> 8 & 255;
            if (green > (pixel & 255)) frame[i] = (pixel & ~255) | green;
        }
        Assert.Equal(AimRing.Idle, hud.Read(frame, width, height, Stopwatch.GetTimestamp()).Ring);
    }

    [Theory]
    [InlineData("starfarer-expanded-sight-green", -80, -31, AimRing.Green)]
    [InlineData("starfarer-expanded-sight-idle", -235, -10, AimRing.Idle)]
    public void FindsTheFourWhiteBarsWhenTheirRingExpands(string name, int dx, int dy, AimRing ring)
    {
        const int width = 1920, height = 1080;
        var frame = LoadCrop(name, width, height, dx, dy);
        var hud = new TurretHud(TargetMarkerColor.Red);
        var sight = hud.Read(frame, width, height);
        Assert.Equal(ring, sight.Ring);
        var (x, y) = Assert.IsType<(int X, int Y)>(sight.SightOffset);
        Assert.InRange(x, dx - 5, dx + 5);
        Assert.InRange(y, dy - 5, dy + 5);

        // Four bright bars alone cannot confirm the sight. Remove the ring
        // between them while leaving each complete horizontal and vertical bar.
        for (int row = -119; row <= 119; row++)
        for (int col = -119; col <= 119; col++)
            if (Math.Abs(row) > 8 && Math.Abs(col) > 8)
                frame[(height / 2 + dy + row) * width + width / 2 + dx + col] = 0;
        Assert.Equal(AimRing.Unseen, hud.Read(frame, width, height).Ring);
    }

    [Fact]
    public void ASubthresholdStarfarerRingNeedsStrongContrastWithItsBackground()
    {
        const int width = 1920, height = 1080, dx = -21, dy = -150;
        var frame = LoadCrop("starfarer-green-space", width, height, dx, dy);
        // Keep the photographed ring and bars but brighten the space behind them.
        for (int y = -111; y <= 111; y++)
        for (int x = -111; x <= 111; x++)
        {
            int i = (height / 2 + dy + y) * width + width / 2 + dx + x, pixel = frame[i];
            if ((pixel >> 16 & 255) < 110 && (pixel >> 8 & 255) < 110 && (pixel & 255) < 110)
                frame[i] = 0x728672;
        }
        Assert.Equal(AimRing.Idle, new TurretHud().Read(frame, width, height).Ring);
    }

    [Fact]
    public void AnEnlargedGreenRingStillReportsASolutionOnAWhiteShip()
    {
        const int width = 1920, height = 1080, size = TurretHud.Size;
        var original = LoadCrop("white-ship-green-tracer");
        var frame = new int[width * height];
        static bool WhiteInk(int pixel)
        {
            int r = pixel >> 16 & 255, g = pixel >> 8 & 255, b = pixel & 255;
            int min = Math.Min(r, Math.Min(g, b));
            return min >= 100 && Math.Max(r, Math.Max(g, b)) - min <= 40;
        }
        // Turret graphics enlarge while the in-world ship brackets and text keep
        // their native pixel size, as seen on the Starfarer.
        for (int dy = -400; dy < 400; dy++)
        for (int dx = -400; dx < 400; dx++)
        {
            int x = size / 2 + (int)Math.Floor(dx * 5.0 / 8);
            int y = size / 2 + (int)Math.Floor(dy * 5.0 / 8);
            int pixel = original[y * size + x];
            if (!WhiteInk(pixel)) frame[(height / 2 + dy) * width + width / 2 + dx] = pixel;
        }
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            int world = original[y * size + x];
            if (WhiteInk(world)) frame[((height - size) / 2 + y) * width + (width - size) / 2 + x] = world;
        }
        var sight = new TurretHud().Read(frame, width, height);
        Assert.Equal(TargetMarkerColor.White, sight.MarkerColor);
        Assert.Equal(TargetCue.Brackets, sight.Cue);
        Assert.True(sight.GreenRing);
    }

    [Fact]
    public void TwoIncomingTracersCannotSupplyThePointerAndItsBackingBox()
    {
        var sight = new TurretHud().Read(LoadCrop("parallel-tracers"));
        Assert.NotEqual(TargetCue.DirectionArrow, sight.Cue);
        Assert.NotEqual(TargetMarkerColor.Red, sight.MarkerColor);
        Assert.Equal(AimRing.Idle, sight.Ring);
    }

    [Theory]
    [InlineData(TargetMarkerColor.Red)]
    [InlineData(TargetMarkerColor.White)]
    public void AnUnnamedSelectedShipNeedsTheContactPanelAndFourRepeatableCornerGlyphs(TargetMarkerColor color)
    {
        const int width = 1920, height = 1080;
        var world = LoadCrop("starfarer-unnamed-contact", width, height);
        if (color == TargetMarkerColor.White)
        {
            foreach (var (cx, cy) in new[] { (575, 760), (632, 774), (559, 788), (622, 806) })
            for (int y = cy - 9; y <= cy + 9; y++)
            for (int x = cx - 9; x <= cx + 9; x++)
            {
                int i = y * width + x, pixel = world[i];
                int r = pixel >> 16 & 255, g = pixel >> 8 & 255, b = pixel & 255;
                if (r > 58 && r > g + 30 && r > b + 25) world[i] = 0xeeeeee;
            }
        }
        var selected = (int[])world.Clone();
        AddSelectedContactPanel(selected, width);
        var hud = new TurretHud(color);
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        TurretSight Read(int[] frame, int n) => hud.Read(frame, width, height, start + n * step);
        Assert.False(Read(world, 0).PanelConfirmedBox);
        Assert.NotEqual(TargetCue.Brackets, Read(world, 1).Cue);
        Assert.NotEqual(TargetCue.Brackets, Read(selected, 2).Cue);
        var acquired = Read(selected, 3);
        Assert.True(acquired.PanelConfirmedBox);
        Assert.Equal(TargetCue.Brackets, acquired.Cue);
        Assert.Equal(color, acquired.MarkerColor);
        var position = Assert.IsType<(int X, int Y)>(acquired.TargetOffset);
        Assert.InRange(position.X, -212, -185);
        Assert.InRange(position.Y, 303, 330);
        Assert.True(Read(selected, 4).MatchedPreviousBox);
        var missingCorner = (int[])selected.Clone();
        for (int y = 795; y <= 820; y++) Array.Clear(missingCorner, y * width + 608, 34);
        var recovered = Read(missingCorner, 5);
        Assert.True(recovered.TemporalBox);
        Assert.Equal(TargetCue.Brackets, recovered.Cue);
        Assert.InRange(Math.Abs(recovered.TargetOffset!.Value.X - position.X), 0, 5);
        Assert.InRange(Math.Abs(recovered.TargetOffset.Value.Y - position.Y), 0, 5);
        Assert.NotEqual(TargetCue.Brackets, Read(missingCorner, 6).Cue);
        Assert.NotEqual(TargetCue.Brackets, Read(selected, 7).Cue);
        Assert.True(Read(selected, 8).PanelConfirmedBox);
        Assert.NotEqual(TargetCue.Brackets, Read(world, 9).Cue);
        var cleared = LoadCrop("cleared", width, height);
        AddSelectedContactPanel(cleared, width);
        var panelOnly = Read(cleared, 10);
        Assert.Equal(TargetCue.None, panelOnly.Cue);
        Assert.True(panelOnly.SelectedContactVisible);
        Assert.Equal(TargetCue.None, Read(cleared, 11).Cue);
    }

    [Fact]
    public void TwoRemainingCornersCanContinueOnlyAFreshlyEstablishedBox()
    {
        const int width = 1920, height = 1080;
        var full = LoadCrop("starfarer-unnamed-contact", width, height);
        AddSelectedContactPanel(full, width);
        var edge = (int[])full.Clone();
        for (int y = 781; y <= 820; y++) Array.Clear(edge, y * width + 535, 115);
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        var hud = new TurretHud(TargetMarkerColor.Red);
        TurretSight Read(int[] frame, int n) => hud.Read(frame, width, height, start + n * step);

        Assert.False(Read(edge, 0).HasTarget);
        Assert.False(Read(edge, 1).HasTarget);
        Read(full, 2);
        Assert.Equal(TargetCue.Brackets, Read(full, 3).Cue);
        Assert.True(Read(edge, 4).TemporalBox);
        Assert.False(Read(edge, 5).HasTarget);
        Read(full, 6);
        Assert.Equal(TargetCue.Brackets, Read(full, 7).Cue);
        Assert.False(Read(edge, 11).HasTarget);
    }

    [Theory]
    [InlineData("starfarer-corner-overlap")]
    [InlineData("starfarer-corner-rolled")]
    public void ContinuesAllFourCornersWhenOneCrossesTextOrRolls(string capturePair)
    {
        const int width = 1920, height = 1080, cropWidth = 152, cropHeight = 112;
        var frame = LoadCrop("cleared", width, height);
        AddSelectedContactPanel(frame, width);
        var pair = LoadCrop(capturePair, 2 * cropWidth, cropHeight);
        var hud = new TurretHud(TargetMarkerColor.Red);
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        TurretSight Read(int half, int n)
        {
            for (int y = 0; y < cropHeight; y++)
                Array.Copy(pair, (2 * y + half) * cropWidth, frame, (400 + y) * width + 480, cropWidth);
            return hud.Read(frame, width, height, start + n * step);
        }
        Assert.NotEqual(TargetCue.Brackets, Read(0, 0).Cue);
        var first = Read(0, 1);
        Assert.True(first.PanelConfirmedBox);
        var next = Read(1, 2);
        Assert.True(next.PanelConfirmedBox && next.MatchedPreviousBox);
        var (x, y) = next.TargetOffset!.Value;
        Assert.InRange(x - first.TargetOffset!.Value.X, -16, 16);
        Assert.InRange(y - first.TargetOffset.Value.Y, -16, 16);
    }

    private static void AddSelectedContactPanel(int[] frame, int width)
    {
        var panel = LoadCrop("starfarer-selected-panel", 128, 68);
        for (int y = 0; y < 68; y++)
            Array.Copy(panel, y * 128, frame, (252 + y) * width + 1576, 128);
    }

    [Theory]
    [InlineData("red-pyramid-continuity", 0, 0, 512, 512, 0.63, -0.49)]
    [InlineData("red-pyramid-touching-box", 100, 175, 80, 72, -0.74, -0.30)]
    public void ConfirmsTheRenderedPyramidAndBoxAcrossCaptures(string fixture, int left, int top, int tileWidth, int tileHeight, double x, double y)
    {
        const int width = 1920, height = 1080;
        var frame = LoadCrop("cleared", width, height);
        AddSelectedContactPanel(frame, width);
        var pair = LoadCrop(fixture, 2 * tileWidth, tileHeight);
        var hud = new TurretHud(TargetMarkerColor.Red);
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        TurretSight Read(int n) => hud.Read(frame, width, height, start + n * step);
        void Draw(int index)
        {
            for (int row = 0; row < tileHeight; row++)
                Array.Copy(pair, (2 * row + index) * tileWidth, frame,
                    ((height - TurretHud.Size) / 2 + top + row) * width + (width - TurretHud.Size) / 2 + left, tileWidth);
        }
        Draw(0);
        Assert.Equal(TargetCue.None, Read(0).Cue);
        Assert.Equal(TargetCue.DirectionArrow, Read(1).Cue);
        Draw(1);
        var followed = Read(2);
        Assert.Equal(TargetCue.DirectionArrow, followed.Cue);
        Assert.InRange(followed.X, x - 0.08, x + 0.08);
        Assert.InRange(followed.Y, y - 0.08, y + 0.08);
        frame = LoadCrop("cleared", width, height);
        AddSelectedContactPanel(frame, width);
        Assert.Equal(TargetCue.None, Read(3).Cue);
        Assert.Equal(TargetCue.None, Read(4).Cue);
        Draw(0);
        Assert.Equal(TargetCue.None, Read(8).Cue);
    }

    [Fact]
    public void ARepeatedOrangeRockAtTheArrowRadiusDoesNotAcquireTheRedContact()
    {
        const int width = 1920, height = 1080;
        var frame = LoadCrop("cleared", width, height);
        AddSelectedContactPanel(frame, width);
        var rock = LoadCrop("orange-rock-at-arrow-radius", 80, 72);
        for (int row = 0; row < 72; row++)
            Array.Copy(rock, row * 80, frame, ((height - TurretHud.Size) / 2 + 182 + row) * width + (width - TurretHud.Size) / 2 + 97, 80);
        var hud = new TurretHud(TargetMarkerColor.Red);
        long t = Stopwatch.GetTimestamp();
        Assert.Equal(TargetCue.None, hud.Read(frame, width, height, t).Cue);
        Assert.Equal(TargetCue.None, hud.Read(frame, width, height, t + Stopwatch.Frequency / 20).Cue);
    }

    [Fact]
    public void CompetingRedPointersNeedAnEstablishedBearingAndCannotOverrideTheNamedShip()
    {
        const int size = TurretHud.Size, mid = size / 2;
        var left = LoadCrop("arrow-down-left");
        var right = LoadCrop("arrow-right");
        var mixed = (int[])left.Clone();
        var named = LoadCrop("ship-split-name-idle");
        var expected = new TurretHud().Read(named).TargetOffset;
        Assert.NotNull(expected);
        for (int y = mid - 55; y < mid + 8; y++)
        for (int x = mid + 85; x < mid + 150; x++)
        {
            int i = y * size + x, p = right[i];
            int r = p >> 16 & 255, g = p >> 8 & 255, b = p & 255;
            if (r <= 58 || r <= g + 30 || r <= b + 25) continue;
            mixed[i] = p;
            named[i] = p;
        }
        var hud = new TurretHud(TargetMarkerColor.Red);
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        TurretSight Read(int[] pixels, int n) => hud.Read(pixels, size, size, start + n * step);
        Assert.Equal(TargetCue.None, Read(mixed, 0).Cue);
        Assert.Equal(TargetCue.None, Read(mixed, 1).Cue);
        Assert.Equal(TargetCue.None, Read(left, 2).Cue);
        Assert.True(Read(left, 3).X < 0);
        Assert.True(Read(mixed, 4).X < 0);
        var visibleShip = Read(named, 5);
        Assert.Equal(TargetCue.Brackets, visibleShip.Cue);
        Assert.Equal(expected, visibleShip.TargetOffset);
    }

    [Fact]
    public void PinnedRedTrackingConfirmsNewBearingsAndIgnoresWhiteMarkers()
    {
        const int size = TurretHud.Size;
        var hud = new TurretHud(TargetMarkerColor.Red);
        var right = LoadCrop("arrow-right");
        var left = LoadCrop("arrow-down-left");
        var white = LoadCrop("white-arrow-down-right");
        var whiteOnGreen = LoadCrop("white-ship-green-tracer");
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        TurretSight Read(int[] pixels, int n) => hud.Read(pixels, size, size, start + step * n);
        Assert.Equal(TargetCue.None, Read(right, 0).Cue);
        Assert.Equal(TargetCue.DirectionArrow, Read(right, 1).Cue);
        Assert.Equal(TargetCue.None, Read(left, 2).Cue);
        Assert.True(Read(right, 3).X > 0);
        Assert.Equal(TargetCue.None, Read(left, 4).Cue);
        Assert.True(Read(left, 5).X < 0);
        Assert.Equal(TargetCue.None, Read(white, 6).Cue);
        Assert.Equal(TargetCue.None, Read(white, 7).Cue);
        var solution = Read(whiteOnGreen, 8);
        Assert.Equal(TargetCue.None, solution.Cue);
        Assert.True(solution.GreenRing);
        Assert.Equal(TargetCue.None, Read(right, 9).Cue);
        Assert.Equal(TargetCue.DirectionArrow, Read(right, 10).Cue);
    }

    [Fact]
    public void ChangingToAnArrowOfAnotherColorRequiresConsecutiveMatchingBearings()
    {
        var hud = new TurretHud();
        var white = LoadCrop("white-ship-idle-tracer");
        var red = LoadCrop("arrow-right");
        var otherBearing = LoadCrop("arrow-down-left");
        var cleared = LoadCrop("cleared");
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 20;
        Assert.Equal(TargetMarkerColor.White, hud.Read(white, TurretHud.Size, TurretHud.Size, start).MarkerColor);
        TurretSight Read(int[] pixels, int frame) => hud.Read(pixels, TurretHud.Size, TurretHud.Size, start + frame * step);
        Assert.Equal(TargetCue.None, Read(red, 1).Cue);
        Assert.Equal(TargetCue.None, Read(cleared, 2).Cue);
        Assert.Equal(TargetCue.None, Read(red, 3).Cue);
        Assert.Equal(TargetCue.None, Read(otherBearing, 4).Cue);
        Assert.Equal(TargetCue.None, Read(red, 5).Cue);
        Assert.Equal(TargetCue.None, Read(red, 12).Cue);
        var confirmed = Read(red, 13);
        Assert.Equal(TargetMarkerColor.Red, confirmed.MarkerColor);
        Assert.Equal(TargetCue.DirectionArrow, confirmed.Cue);
        Assert.Equal(TargetMarkerColor.White, Read(white, 14).MarkerColor);
    }

    [Fact]
    public void BrightGreenSceneryAndCrosshairBarsDoNotMakeAFiringSolution()
    {
        var pixels = LoadCrop("brackets-up-left");
        // Tint the sight and the scene green while preserving the four contrast bars.
        for (int y = 180; y <= 332; y++)
        for (int x = 195; x <= 330; x++)
        {
            int i = y * TurretHud.Size + x;
            var intensity = (pixels[i] >> 8) & 255;
            pixels[i] = (120 + intensity / 2) << 8;
        }
        var sight = new TurretHud().Read(pixels);
        Assert.Equal(TargetCue.Brackets, sight.Cue);
        Assert.False(sight.GreenRing);
    }

    [Fact]
    public void RecognizesCrosshairBarsInAnotherIdleHudColor()
    {
        var pixels = LoadCrop("brackets-up-left");
        for (int i = 0; i < pixels.Length; i++)
        {
            var g = (pixels[i] >> 8) & 255;
            var b = pixels[i] & 255;
            if (g > 140 && b > 140) pixels[i] = (g << 16) | (g << 8) | 40;
        }
        var sight = new TurretHud().Read(pixels);
        Assert.Equal(TargetCue.Brackets, sight.Cue);
        Assert.False(sight.GreenRing);
    }

    [Fact]
    public void RecognizesCenterAlignedCyanSelectedContactPanelAtLowerY()
    {
        const int width = 1920, height = 1080;
        var frame = LoadCrop("cleared", width, height);
        long now = Stopwatch.GetTimestamp();
        Assert.False(new TurretHud().Read(frame, width, height, now).SelectedContactVisible);

        // Paint cyan FACTION > at (1675, 394) and center-shifted VELOCITY > at (1657, 416), matching turret HUD layout.
        int cyan = unchecked((int)0xFF_58_D8_F0);
        (int X, int Y)[] fac = [(1, 5), (6, 7), (10, 4), (14, 9), (17, 8), (21, 2), (25, 8), (30, 0), (33, 2), (36, 7), (39, 5), (49, 5)];
        (int X, int Y)[] vel = [(1, 5), (5, 3), (8, 3), (14, 2), (19, 2), (24, 2), (27, 5), (33, 2), (38, 7), (43, 2), (46, 0), (51, 7)];
        foreach (var (dx, dy) in fac) frame[(394 + dy) * width + 1675 + dx] = cyan;
        foreach (var (dx, dy) in vel) frame[(416 + dy) * width + 1657 + dx] = cyan;

        Assert.True(new TurretHud().Read(frame, width, height, now).SelectedContactVisible);
    }

    [Fact]
    public void TracksLargeCapitalShipBoxWithPerspectiveOffsetAndSunlitOrangeClutter()
    {
        const int width = 1920, height = 1080;
        var frame = LoadCrop("cleared", width, height);
        // Flood cockpit borders with warm sunlit orange/tan (R=145, G=95, B=45) that previously overflowed corner caps.
        int warmOrange = unchecked((int)0xFF_91_5F_2D);
        for (int y = 0; y < 320; y++)
        for (int x = 0; x < 420; x++)
        {
            if (((x + y) & 7) == 0) frame[y * width + x] = warmOrange;
        }

        // Paint a large capital-ship box (~610 px diagonal) with 12 px perspective midpoint offset and a two-line red nameplate.
        int red = unchecked((int)0xFF_E0_24_20);
        void Corner(int cx, int cy)
        {
            for (int dy = -5; dy <= 5; dy++)
            for (int dx = -5; dx <= 5; dx++)
                if (Math.Abs(dx) == 5 || Math.Abs(dy) == 5) frame[(cy + dy) * width + cx + dx] = red;
        }
        // Diagonal 1 midpoint: (960, 480), Diagonal 2 midpoint: (964, 492) -> 12 px vertical offset, ~608 px diagonal.
        Corner(745, 265);
        Corner(1175, 695);
        Corner(1179, 277);
        Corner(749, 707);
        // Two-line nameplate + range with letter strokes centered under X=962 at Y=820 and Y=838.
        for (int row = 0; row < 8; row++)
        for (int stroke = 0; stroke < 20; stroke++)
        {
            int sx = 922 + stroke * 4;
            frame[(816 + row) * width + sx] = red;
            frame[(816 + row) * width + sx + 1] = red;
            frame[(834 + row) * width + sx] = red;
            frame[(834 + row) * width + sx + 1] = red;
        }

        var sight = new TurretHud(TargetMarkerColor.Red).Read(frame, width, height);
        Assert.Equal(TargetCue.Brackets, sight.Cue);
        Assert.NotNull(sight.TargetOffset);
        Assert.InRange(sight.TargetOffset.Value.X, -15, 15);
        Assert.InRange(sight.TargetOffset.Value.Y, -75, -35);
    }

    private static string FixtureDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "StarCitizen.Crewmate.slnx")))
                return Path.Combine(dir.FullName, "captures", "fixtures");
        throw new DirectoryNotFoundException("Run the HUD tests in a StarCitizen.Crewmate checkout with its captures/fixtures archive.");
    }

    // Restore the bottom-up rows of each uncompressed 32-bit BMP to their place in the capture.
    private static int[] LoadCrop(string name, int width = TurretHud.Size, int height = TurretHud.Size,
        int offsetX = 0, int offsetY = 0)
    {
        using var bmp = File.OpenRead(Path.Combine(FixtureDirectory(), name + ".bmp"));
        using var header = new BinaryReader(bmp);
        bmp.Position = 18;
        int cropWidth = header.ReadInt32(), cropHeight = header.ReadInt32();
        bmp.Position = 54;
        var pixels = new int[width * height];
        int left = (width - cropWidth) / 2 + offsetX, top = (height - cropHeight) / 2 + offsetY;
        for (int y = top + cropHeight - 1; y >= top; y--)
        {
            var row = pixels.AsSpan(y * width + left, cropWidth);
            bmp.ReadExactly(MemoryMarshal.AsBytes(row));
        }
        return pixels;
    }
}
