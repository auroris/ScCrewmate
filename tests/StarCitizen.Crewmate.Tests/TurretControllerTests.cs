using System.Diagnostics;
using System.Runtime.InteropServices;
using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

public class TurretControllerTests
{
    private readonly long _start = Stopwatch.GetTimestamp();

    [Fact]
    public void SlewOntoMovingTargetSettlesWithoutLargeOvershootOrWrongWayStick()
    {
        // Reproduces the live 190855 frame 3071-3100 scenario: enlarged sight (1.6x, 91 px ring),
        // target starting 490 px left while moving right at 270 px/s, 30 Hz capture, 66 ms delay + 60 ms turret inertia.
        var sim = RunClosedLoop(
            initialErrorX: -490, initialErrorY: 180,
            targetVelX: _ => 270, targetVelY: _ => -90,
            plantGainPxPerSec: 1500, sightScale: 1.6,
            dtMs: 33.333, delayFrames: 2, inertiaSec: 0.06, durationSec: 2.0);

        // Old sight-offset feedback overshot by +147 px and pushed left for 300 ms after zero-crossing.
        // At 1470 px/s closing speed over 66 ms delay (~97 px physical transit), overshoot stays tightly bounded (< 115 px) and settles cleanly.
        Assert.InRange(sim.MaxOvershootX, 0, 115);
        Assert.True(sim.SettleTimeSec < 1.25, $"Expected settle < 1.25 s, got {sim.SettleTimeSec:F3} s");
        Assert.True(sim.SteadyStateErrorPx < 12, $"Expected steady error < 12 px, got {sim.SteadyStateErrorPx:F1} px");
        Assert.InRange(sim.FinalStickX, 0.14, 0.22); // True steady-state stick = 270 / 1500 = 0.18
    }

    [Theory]
    [InlineData(900, 1.0, 33.333, 2)]   // Slow turret, standard sight, 30 Hz
    [InlineData(1500, 1.6, 33.333, 2)]  // Nominal Starfarer turret, 30 Hz
    [InlineData(1500, 1.6, 16.667, 3)]  // Nominal Starfarer turret, 60 Hz
    [InlineData(2300, 1.6, 16.667, 3)]  // Fast turret, 60 Hz
    public void RemainsStableAcrossTurretSpeedsSightScalesAndFrameRates(double gain, double scale, double dtMs, int delay)
    {
        var sim = RunClosedLoop(
            initialErrorX: 320, initialErrorY: -220,
            targetVelX: _ => -220, targetVelY: _ => 110,
            plantGainPxPerSec: gain, sightScale: scale,
            dtMs: dtMs, delayFrames: delay, inertiaSec: 0.055, durationSec: 2.2);

        Assert.True(sim.SteadyStateErrorPx < 15, $"Steady error {sim.SteadyStateErrorPx:F1} px too high for gain={gain}, dt={dtMs}");
        double maxAllowedOvershoot = 65 * scale;
        Assert.True(sim.MaxOvershootX < maxAllowedOvershoot, $"Overshoot {sim.MaxOvershootX:F1} px too high for gain={gain}, dt={dtMs}");
    }

    [Fact]
    public void AdaptsCleanlyWhenTargetReversesDirection()
    {
        var sim = RunClosedLoop(
            initialErrorX: 120, initialErrorY: 0,
            targetVelX: t => t < 1.5 ? 270 : -270,
            targetVelY: _ => 0,
            plantGainPxPerSec: 1500, sightScale: 1.6,
            dtMs: 33.333, delayFrames: 2, inertiaSec: 0.06, durationSec: 3.5);

        Assert.True(sim.SteadyStateErrorPx < 12, $"Post-reversal steady error {sim.SteadyStateErrorPx:F1} px");
        Assert.InRange(sim.FinalStickX, -0.22, -0.14); // True steady-state stick = -270 / 1500 = -0.18
    }

    [Theory]
    [InlineData(215, 900, 1.0, 0, 90)]    // Exact measured 1.0x turret vJoy travel, stationary ship, 90 ms delay
    [InlineData(180, 900, 1.0, 220, 90)]  // Smaller vJoy travel mismatch + moving ship
    [InlineData(255, 900, 1.0, 220, 100)] // Larger vJoy travel mismatch + moving ship + 100 ms delay
    [InlineData(344, 1500, 1.6, 260, 90)] // Enlarged 1.6x Starfarer turret + moving ship
    public void VjoyReticleDelayPlantLocksIntoRingWithoutOscillation(double actualVjoyPx, double slewPxPerSec,
        double sightScale, double shipVelX, double delayMs)
    {
        // Reproduces live run 001557 physics: SightOffset = actualVjoyPx * u(t - delayMs) while turret body slews smoothly.
        var joystick = new FakeJoystick();
        TurretSight currentSight = default;
        var gunner = new TurretGunner(joystick, () => currentSight, () => true, TrackingMode.Production);
        gunner.SetModes(track: true, autoFire: true);

        const double dtSec = 1.0 / 30.0;
        int delaySteps = Math.Max(1, (int)Math.Round(delayMs / 1000.0 / dtSec));
        var pipe = new Queue<(double X, double Y)>();
        for (int i = 0; i < delaySteps; i++) pipe.Enqueue((0, 0));

        double shipX = 160 * sightScale, shipY = -90 * sightScale;
        double ringPx = 57.0 * sightScale;
        int totalFrames = 90;
        int inRingFrames = 0;
        int signFlips = 0;
        int prevSignX = 0;

        for (int step = 0; step < totalFrames; step++)
        {
            var (uX, uY) = pipe.Dequeue();
            double sightX = actualVjoyPx * uX;
            double sightY = actualVjoyPx * uY;
            shipX += (shipVelX - slewPxPerSec * uX) * dtSec;
            shipY += (-slewPxPerSec * uY) * dtSec;

            double errX = shipX - sightX;
            double errY = shipY - sightY;
            bool green = errX * errX + errY * errY <= ringPx * ringPx;
            if (green) inRingFrames++;
            int sx = Math.Abs(errX) > 25 ? Math.Sign(errX) : 0;
            if (sx != 0 && prevSignX != 0 && sx != prevSignX) signFlips++;
            if (sx != 0) prevSignX = sx;

            currentSight = new TurretSight(TargetCue.Brackets, 0, 0, green ? AimRing.Green : AimRing.Idle)
            {
                SightOffset = ((int)Math.Round(sightX), (int)Math.Round(sightY)),
                TargetOffset = ((int)Math.Round(errX), (int)Math.Round(errY)),
                SightScale = sightScale,
                CapturedAt = _start + (long)Math.Round(step * dtSec * Stopwatch.Frequency),
            };
            var sample = gunner.Update();
            pipe.Enqueue((sample.StickX, -sample.StickY));
        }

        Assert.True(inRingFrames >= 72, $"Expected >= 80% frames in green firing ring, got {inRingFrames}/{totalFrames}");
        Assert.True(signFlips <= 3, $"Expected non-oscillating response (<= 3 sign flips), got {signFlips}");
    }

    [Fact]
    public void ProductionHoldsSteeringThroughOneMissedCaptureAndReleasesOnSecondMiss()
    {
        var joystick = new FakeJoystick();
        TurretSight frame = default;
        bool focused = true;
        var gunner = new TurretGunner(joystick, () => frame, () => focused, TrackingMode.Production);
        gunner.SetModes(track: true, autoFire: true);

        long t0 = _start;
        long step = Stopwatch.Frequency / 30;
        frame = new TurretSight(TargetCue.Brackets, 0, 0, AimRing.Green)
        {
            TargetOffset = (90, -45),
            SightScale = 1.6,
            CapturedAt = t0,
        };
        var tracked = gunner.Update();
        Assert.Equal(SteeringState.Tracking, tracked.Steering);
        Assert.True(tracked.StickX > 0.25);
        Assert.True(tracked.Firing);

        // Single missed capture (e.g. brief frame hitch) keeps steering and firing steady.
        frame = default;
        var missedOnce = gunner.Update();
        Assert.Equal(SteeringState.HoldingTurn, missedOnce.Steering);
        Assert.Equal(tracked.StickX, missedOnce.StickX);
        Assert.Equal(tracked.StickY, missedOnce.StickY);
        Assert.True(missedOnce.Firing);

        // Resuming on the next frame continues tracking smoothly.
        frame = new TurretSight(TargetCue.Brackets, 0, 0, AimRing.Green)
        {
            TargetOffset = (60, -30),
            SightScale = 1.6,
            CapturedAt = t0 + 2 * step,
        };
        var resumed = gunner.Update();
        Assert.Equal(SteeringState.Tracking, resumed.Steering);
        Assert.True(resumed.Firing);

        // Two consecutive missed captures release both fire and stick immediately.
        frame = default;
        Assert.Equal(SteeringState.HoldingTurn, gunner.Update().Steering);
        var missedTwice = gunner.Update();
        Assert.Equal(SteeringState.Neutral, missedTwice.Steering);
        Assert.Equal((0d, 0d, false), (missedTwice.StickX, missedTwice.StickY, missedTwice.Firing));
    }

    [Fact]
    public void DebugCentersImmediatelyOnASingleMissedCapture()
    {
        TurretSight frame = default;
        var gunner = new TurretGunner(new FakeJoystick(), () => frame, () => true, TrackingMode.Debug);
        gunner.SetModes(track: true, autoFire: false);

        frame = new TurretSight(TargetCue.Brackets, 0, 0, AimRing.Green)
        {
            TargetOffset = (90, 0),
            SightScale = 1.6,
            CapturedAt = _start,
        };
        Assert.True(gunner.Update().StickX > 0.25);
        frame = default;
        var missed = gunner.Update();
        Assert.Equal((SteeringState.Neutral, 0d, 0d), (missed.Steering, missed.StickX, missed.StickY));
    }

    [Theory]
    [Trait("Category", "Fixtures")]
    [InlineData("starfarer-green-planet", 5, -8, 36, -54)]
    [InlineData("starfarer-green-asteroids", 259, -91, 13, 18)]
    [InlineData("starfarer-green-expanded", 192, -11, -36, -24)]
    public void TracksGreenAutoGimbalLockReticleWhenRedBracketsAreObscured(string fixture, int sightDx, int sightDy,
        int expectedTargetDx, int expectedTargetDy)
    {
        const int width = 1920, height = 1080;
        var frame = LoadCrop(fixture, width, height, sightDx, sightDy);
        // Strip all red pixels (simulating red brackets and nameplate obscured by bars, tracers, or muzzle flash).
        for (int i = 0; i < frame.Length; i++)
        {
            int r = frame[i] >> 16 & 255, g = frame[i] >> 8 & 255, b = frame[i] & 255;
            if (r > 58 && r > g + 25 && r > b + 20) frame[i] = 0;
        }

        var hud = new TurretHud(TargetMarkerColor.Red);
        long t0 = _start, step = Stopwatch.Frequency / 30;
        // Cold start requires two agreeing frames before emitting LockReticle.
        Assert.Equal(TargetCue.None, hud.Read(frame, width, height, t0).Cue);
        var locked = hud.Read(frame, width, height, t0 + step);
        Assert.Equal(TargetCue.LockReticle, locked.Cue);
        Assert.True(locked.GreenRing);
        Assert.True(locked.HasTarget);
        var offset = Assert.IsType<(int X, int Y)>(locked.TargetOffset);
        Assert.InRange(offset.X, expectedTargetDx - 12, expectedTargetDx + 12);
        Assert.InRange(offset.Y, expectedTargetDy - 12, expectedTargetDy + 12);
    }

    [Fact]
    [Trait("Category", "Fixtures")]
    public void GreenRingWithoutLockChevronsDoesNotProduceFalseLockReticle()
    {
        const int width = 1920, height = 1080;
        var frame = LoadCrop("starfarer-green-space", width, height, -21, -150);
        for (int i = 0; i < frame.Length; i++)
        {
            int r = frame[i] >> 16 & 255, g = frame[i] >> 8 & 255, b = frame[i] & 255;
            if (r > 58 && r > g + 25 && r > b + 20) frame[i] = 0;
        }
        var hud = new TurretHud(TargetMarkerColor.Red);
        long t0 = _start, step = Stopwatch.Frequency / 30;
        Assert.Equal(TargetCue.None, hud.Read(frame, width, height, t0).Cue);
        var second = hud.Read(frame, width, height, t0 + step);
        Assert.True(second.GreenRing);
        Assert.Equal(TargetCue.None, second.Cue);
    }

    [Fact]
    [Trait("Category", "Fixtures")]
    public void TrackedSightSurvivesOneOccludedCrosshairBarAndDropsWhenRingLeaves()
    {
        const int width = 1920, height = 1080, dx = 259, dy = -91;
        var full = LoadCrop("starfarer-green-asteroids", width, height, dx, dy);
        var oneBarCovered = (int[])full.Clone();
        // Cover the entire right crosshair bar (simulating a canopy strut or bright cockpit LED).
        for (int y = -16; y <= 16; y++)
        for (int x = 58; x <= 118; x++)
            oneBarCovered[(height / 2 + dy + y) * width + width / 2 + dx + x] = 0x202020;

        var hud = new TurretHud(TargetMarkerColor.Red);
        long t0 = _start, step = Stopwatch.Frequency / 30;

        // Cold start does not use the 3-bar continuity path.
        Assert.Equal(AimRing.Unseen, hud.Read(oneBarCovered, width, height, t0).Ring);

        // Once the sight is tracked, covering one bar preserves the green ring and sight center.
        var initial = hud.Read(full, width, height, t0 + step);
        Assert.Equal(AimRing.Green, initial.Ring);
        var occluded = hud.Read(oneBarCovered, width, height, t0 + 2 * step);
        Assert.Equal(AimRing.Green, occluded.Ring);
        Assert.InRange(occluded.SightOffset!.Value.X, dx - 3, dx + 3);
        Assert.InRange(occluded.SightOffset.Value.Y, dy - 3, dy + 3);

        // Removing the ring still drops immediately to Unseen.
        var blank = new int[width * height];
        Assert.Equal(AimRing.Unseen, hud.Read(blank, width, height, t0 + 3 * step).Ring);
    }

    private readonly record struct SimResult(double MaxOvershootX, int WrongWayFrames, double SettleTimeSec,
        double SteadyStateErrorPx, double FinalStickX);

    private SimResult RunClosedLoop(
        double initialErrorX, double initialErrorY,
        Func<double, double> targetVelX, Func<double, double> targetVelY,
        double plantGainPxPerSec, double sightScale,
        double dtMs, int delayFrames, double inertiaSec, double durationSec)
    {
        var joystick = new FakeJoystick();
        TurretSight currentSight = default;
        var gunner = new TurretGunner(joystick, () => currentSight, () => true, TrackingMode.Production);
        gunner.SetModes(track: true, autoFire: false);

        double shipX = initialErrorX, shipY = initialErrorY;
        double sightX = 0, sightY = 0;
        double rateX = 0, rateY = 0;
        var cmdQueue = new Queue<(double X, double Y)>();
        for (int i = 0; i < delayFrames; i++) cmdQueue.Enqueue((0, 0));

        double dtSec = dtMs / 1000.0;
        int steps = (int)Math.Ceiling(durationSec / dtSec);
        int initialSignX = Math.Sign(initialErrorX);
        double maxOvershootX = 0;
        int wrongWayFrames = 0;
        double? settleTime = null;
        double steadySum = 0;
        int steadyCount = 0;
        double lastStickX = 0;
        double ringRadius = 57.0 * sightScale;
        double vjoyTravelPx = 215.0 * sightScale;

        for (int i = 0; i < steps; i++)
        {
            double t = i * dtSec;
            long stamp = _start + (long)Math.Round(t * Stopwatch.Frequency);
            double errX = shipX - sightX;
            double errY = shipY - sightY;
            bool green = errX * errX + errY * errY <= ringRadius * ringRadius;
            currentSight = new TurretSight(TargetCue.Brackets, 0, 0, green ? AimRing.Green : AimRing.Idle)
            {
                SightOffset = ((int)Math.Round(sightX), (int)Math.Round(sightY)),
                TargetOffset = ((int)Math.Round(errX), (int)Math.Round(errY)),
                SightScale = sightScale,
                CapturedAt = stamp,
            };
            var sample = gunner.Update();
            // TurretSample.StickY is inverted back to joystick-up; convert back to screen-down (+Y down) for plant.
            double cmdX = sample.StickX;
            double cmdY = -sample.StickY;
            if (initialSignX != 0 && Math.Sign(errX) == -initialSignX && Math.Abs(errX) > 20 && errX * cmdX < -0.05)
                wrongWayFrames++;
            lastStickX = cmdX;
            cmdQueue.Enqueue((cmdX, cmdY));

            var (delayedX, delayedY) = cmdQueue.Dequeue();
            sightX = vjoyTravelPx * delayedX;
            sightY = vjoyTravelPx * delayedY;
            // Simulate 4 substeps per frame for accurate continuous-time turret inertia.
            const int sub = 4;
            double h = dtSec / sub;
            for (int s = 0; s < sub; s++)
            {
                double ts = t + s * h;
                double alpha = h / (inertiaSec + h);
                rateX += alpha * (delayedX * plantGainPxPerSec - rateX);
                rateY += alpha * (delayedY * plantGainPxPerSec - rateY);
                shipX += (targetVelX(ts) - rateX) * h;
                shipY += (targetVelY(ts) - rateY) * h;
            }

            double nextErrX = shipX - sightX;
            double nextErrY = shipY - sightY;
            if (initialSignX != 0 && Math.Sign(nextErrX) == -initialSignX)
                maxOvershootX = Math.Max(maxOvershootX, Math.Abs(nextErrX));
            double radial = Math.Sqrt(nextErrX * nextErrX + nextErrY * nextErrY);
            if (radial < 20) settleTime ??= t;
            else if (t < 1.2) settleTime = null;
            if (t >= durationSec - 0.4)
            {
                steadySum += radial;
                steadyCount++;
            }
        }

        return new(maxOvershootX, wrongWayFrames, settleTime ?? durationSec, steadySum / Math.Max(1, steadyCount), lastStickX);
    }

    private static string FixtureDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "StarCitizen.Crewmate.slnx")))
                return Path.Combine(dir.FullName, "captures", "fixtures");
        throw new DirectoryNotFoundException("Run tests in a StarCitizen.Crewmate checkout with captures/fixtures.");
    }

    private static int[] LoadCrop(string name, int width, int height, int offsetX, int offsetY)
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
