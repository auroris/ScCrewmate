using System.Diagnostics;

namespace StarCitizen.Crewmate.Core;

/// <summary>
/// Closed-loop turret steering controller for Star Citizen's vJoy turret HUD physics.
///
/// In vJoy turret mode, the sight reticle tracks joystick deflection with ~85-100 ms pipeline latency
/// (SightOffset ≈ 215 * sightScale * stick) while the turret body slews smoothly. We compute the ship's
/// screen-center coordinate (shipCenter = SightOffset + TargetOffset), which cancels delayed reticle jumps
/// identically, drive vJoy feedforward with outlier-clamped velocity lead + slow outer integral trim, and
/// apply adaptive small-signal smoothing so 1-frame HUD micro-jitter is ironed flat without adding lag to slews.
/// </summary>
public sealed class TurretController
{
    public const double MaxStick = 0.80;
    private const double BaseRingRadiusPx = 57.0;
    // Empirically measured on live 1.0x turrets (215 px/stick) and 1.6x Starfarer turrets (344 px/stick = 215 * 1.6).
    private const double VjoyTravelPxPerStick = 215.0;
    private const double DeadZoneRings = 0.12;
    private const double SmoothBandRings = 0.45;
    private const double TrimBandRings = 2.2;
    private const double KiTrim = 0.35;
    private const double MaxTrim = 0.25;
    private const double ShipLeadSec = 0.045;
    private const double VelocityFilterSec = 0.055;
    private const double MaxShipVelPxPerSec = 1600.0;
    private const double OutlierStepPx = 110.0;
    private const double MaxDtSec = 0.15;
    private const double DefaultDtSec = 1.0 / 30.0;

    private double _trimX, _trimY;
    private double _lastShipX, _lastShipY;
    private double _shipVelX, _shipVelY;
    private bool _hasLastShip;
    private double _outX, _outY;
    private bool _hasOutput;
    private long? _lastTimestamp;

    public void Reset()
    {
        _trimX = _trimY = 0;
        _lastShipX = _lastShipY = 0;
        _shipVelX = _shipVelY = 0;
        _hasLastShip = false;
        _outX = _outY = 0;
        _hasOutput = false;
        _lastTimestamp = null;
    }

    /// <summary>
    /// Computes smoothed turret stick deflection (positive X right, positive Y down in screen coordinates).
    /// </summary>
    public (double X, double Y) Update(
        double errorX,
        double errorY,
        double sightScale,
        long? capturedAt,
        bool allowIntegral = true,
        double sightOffsetX = 0,
        double sightOffsetY = 0)
    {
        double scale = Math.Max(0.5, sightScale);
        double ringPx = BaseRingRadiusPx * scale;
        double vjoyTravelPx = VjoyTravelPxPerStick * scale;

        double dt = DefaultDtSec;
        if (capturedAt is { } now)
        {
            if (_lastTimestamp is { } prev && now > prev)
            {
                double elapsed = Stopwatch.GetElapsedTime(prev, now).TotalSeconds;
                if (elapsed > MaxDtSec)
                {
                    Reset();
                    dt = DefaultDtSec;
                }
                else
                {
                    dt = Math.Clamp(elapsed, 0.004, MaxDtSec);
                }
            }
            _lastTimestamp = now;
        }

        // Screen-center ship offset cancels out delayed vJoy sight jumps identically.
        double shipCenterX = sightOffsetX + errorX;
        double shipCenterY = sightOffsetY + errorY;

        if (_hasLastShip)
        {
            double dShipX = shipCenterX - _lastShipX;
            double dShipY = shipCenterY - _lastShipY;
            double maxOutlier = OutlierStepPx * scale;
            // Ignore single-frame outlier jumps (e.g., temporary distractor or bracket jitter) so velocity never spikes.
            if (dShipX * dShipX + dShipY * dShipY <= maxOutlier * maxOutlier)
            {
                double maxVel = MaxShipVelPxPerSec * scale;
                double rawVx = Math.Clamp(dShipX / dt, -maxVel, maxVel);
                double rawVy = Math.Clamp(dShipY / dt, -maxVel, maxVel);
                double vAlpha = dt / (VelocityFilterSec + dt);
                _shipVelX += vAlpha * (rawVx - _shipVelX);
                _shipVelY += vAlpha * (rawVy - _shipVelY);
            }
            else
            {
                _shipVelX *= 0.5;
                _shipVelY *= 0.5;
            }
        }
        _lastShipX = shipCenterX;
        _lastShipY = shipCenterY;
        _hasLastShip = true;

        double errNormX = errorX / ringPx;
        double errNormY = errorY / ringPx;
        double errDist = Math.Sqrt(errNormX * errNormX + errNormY * errNormY);

        // Inside the dead zone AND settled (not mid-slew flying through zero), hold the steady stick smoothly.
        double shipSpeed = Math.Sqrt(_shipVelX * _shipVelX + _shipVelY * _shipVelY);
        if (_hasOutput && errDist <= DeadZoneRings && shipSpeed <= 180.0 * scale)
        {
            if (Math.Abs(shipCenterX) <= DeadZoneRings * ringPx && Math.Abs(shipCenterY) <= DeadZoneRings * ringPx)
            {
                double settle = Math.Exp(-8.0 * dt);
                _outX *= settle;
                _outY *= settle;
                if (Math.Abs(_outX) < 0.004) _outX = 0;
                if (Math.Abs(_outY) < 0.004) _outY = 0;
            }
            return (_outX, _outY);
        }

        // Feedforward puts the vJoy sight ring on the ship's 45 ms lead-predicted screen-center coordinate.
        double ffX = (shipCenterX + ShipLeadSec * _shipVelX) / vjoyTravelPx;
        double ffY = (shipCenterY + ShipLeadSec * _shipVelY) / vjoyTravelPx;

        // Slow outer integral trim closes any residual offset if a turret's vJoy travel differs from 215*scale.
        if (allowIntegral && errDist > DeadZoneRings && errDist <= TrimBandRings)
        {
            double activeScale = (errDist - DeadZoneRings) / errDist;
            double ax = errNormX * activeScale;
            double ay = errNormY * activeScale;
            _trimX = Math.Clamp(_trimX + KiTrim * ax * dt, -MaxTrim, MaxTrim);
            _trimY = Math.Clamp(_trimY + KiTrim * ay * dt, -MaxTrim, MaxTrim);
        }
        else if (!allowIntegral || errDist > TrimBandRings)
        {
            double bleed = Math.Exp(-4.0 * dt);
            _trimX *= bleed;
            _trimY *= bleed;
        }

        double targetX = ffX + _trimX;
        double targetY = ffY + _trimY;
        double targetMag = Math.Sqrt(targetX * targetX + targetY * targetY);
        if (targetMag > MaxStick)
        {
            double clamp = MaxStick / targetMag;
            targetX *= clamp;
            targetY *= clamp;
        }

        if (!_hasOutput)
        {
            _outX = targetX;
            _outY = targetY;
            _hasOutput = true;
            return (_outX, _outY);
        }

        // On-target small-signal smoother:
        // - Predicted coasting frames: always gently damped (alpha = 0.25) so nameplate projections never jerk aim.
        // - Inside 0.45 rings (on target / firing): damp 1-frame HUD micro-jitter (alpha = 0.32..0.70) to eliminate vibration.
        // - Outside 0.45 rings (slewing onto target): direct response (alpha = 1.0) so zero extra phase lag is added.
        double deltaX = targetX - _outX;
        double deltaY = targetY - _outY;
        double deltaMag = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);
        double alpha;
        if (!allowIntegral)
        {
            alpha = 0.25;
        }
        else if (errDist <= SmoothBandRings && shipSpeed <= 300.0 * scale)
        {
            double t = Math.Clamp((deltaMag - 0.03) / 0.15, 0.0, 1.0);
            alpha = 0.32 + 0.38 * t;
        }
        else
        {
            alpha = 1.0;
        }

        _outX += alpha * deltaX;
        _outY += alpha * deltaY;

        double outMag = Math.Sqrt(_outX * _outX + _outY * _outY);
        if (outMag > MaxStick)
        {
            double clamp = MaxStick / outMag;
            _outX *= clamp;
            _outY *= clamp;
        }
        return (_outX, _outY);
    }
}
