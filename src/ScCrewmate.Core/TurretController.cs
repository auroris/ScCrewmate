using System.Diagnostics;

namespace ScCrewmate.Core;

/// <summary>
/// Closed-loop velocity-mode turret steering controller (PI + filtered D with anti-windup).
/// Operates on sight-relative pixel error in ring-radius units so gains stay consistent across
/// standard (57 px) and enlarged (91 px) sights without feeding lagged sight travel back into stick.
/// </summary>
public sealed class TurretController
{
    private const double BaseRingRadiusPx = 57.0;
    private const double MaxStick = 0.80;
    private const double DeadZoneRings = 0.08;
    private const double Kp = 0.48;
    private const double Ki = 1.15;
    private const double Kd = 0.042;
    private const double DerivativeFilterSec = 0.038;
    private const double IntegrationBandRings = 2.0;
    private const double MaxIntegral = 0.45;
    private const double MaxStepJumpRings = 1.8;
    private const double DefaultDtSec = 1.0 / 30.0;

    private double _ix, _iy;
    private double _prevEx, _prevEy;
    private double _velX, _velY;
    private long? _prevTime;
    private bool _hasSample;

    public (double X, double Y) Integral => (_ix, _iy);

    public void Reset()
    {
        _ix = _iy = 0;
        _prevEx = _prevEy = 0;
        _velX = _velY = 0;
        _prevTime = null;
        _hasSample = false;
    }

    /// <summary>
    /// Computes the next joystick deflection (screen-space sign: +X right, +Y down) from sight-relative error.
    /// </summary>
    public (double X, double Y) Update(double errorX, double errorY, double sightScale, long? capturedAt, bool allowIntegral = true)
    {
        double ringPx = BaseRingRadiusPx * Math.Max(0.5, sightScale);
        double ex = errorX / ringPx;
        double ey = errorY / ringPx;

        double dt = DefaultDtSec;
        bool contiguous = false;
        if (_hasSample)
        {
            if (capturedAt is { } now && _prevTime is { } then && now > then)
            {
                double elapsed = Stopwatch.GetElapsedTime(then, now).TotalSeconds;
                if (elapsed is > 0.002 and <= 0.16)
                {
                    dt = elapsed;
                    contiguous = true;
                }
            }
            else if (!capturedAt.HasValue && !_prevTime.HasValue)
            {
                contiguous = true;
            }
        }

        // Filtered derivative on error (brakes fast approaches before zero-crossing without amplifying pixel jitter).
        if (contiguous)
        {
            double dex = ex - _prevEx;
            double dey = ey - _prevEy;
            if (dex * dex + dey * dey <= MaxStepJumpRings * MaxStepJumpRings)
            {
                double alpha = dt / (DerivativeFilterSec + dt);
                _velX += alpha * (dex / dt - _velX);
                _velY += alpha * (dey / dt - _velY);
            }
            else
            {
                _velX = _velY = 0;
            }
        }
        else
        {
            _velX = _velY = 0;
        }

        _prevEx = ex;
        _prevEy = ey;
        _prevTime = capturedAt;
        _hasSample = true;

        // Soft radial deadzone: continuous at the boundary so tracking never chatters near center.
        double radius = Math.Sqrt(ex * ex + ey * ey);
        double exEff = 0, eyEff = 0;
        if (radius > DeadZoneRings)
        {
            double scale = (radius - DeadZoneRings) / radius;
            exEff = ex * scale;
            eyEff = ey * scale;
        }

        double px = Kp * exEff;
        double py = Kp * eyEff;
        double dx = Kd * _velX;
        double dy = Kd * _velY;

        double rawX = px + _ix + dx;
        double rawY = py + _iy + dy;
        double rawMag = Math.Sqrt(rawX * rawX + rawY * rawY);
        bool saturated = rawMag >= MaxStick;

        // Conditional integration: learn steady-state target turn rate only while within tracking range.
        if (radius > IntegrationBandRings)
        {
            double decay = Math.Exp(-dt / 0.15);
            _ix *= decay;
            _iy *= decay;
        }
        else if (allowIntegral)
        {
            if (!saturated || exEff * _ix < 0)
            {
                double gainX = exEff * _ix < 0 && Math.Abs(exEff) > 0.25 ? Ki * 2.0 : Ki;
                _ix += gainX * exEff * dt;
            }
            if (!saturated || eyEff * _iy < 0)
            {
                double gainY = eyEff * _iy < 0 && Math.Abs(eyEff) > 0.25 ? Ki * 2.0 : Ki;
                _iy += gainY * eyEff * dt;
            }
            double iMag = Math.Sqrt(_ix * _ix + _iy * _iy);
            if (iMag > MaxIntegral)
            {
                double clamp = MaxIntegral / iMag;
                _ix *= clamp;
                _iy *= clamp;
            }
        }

        double ux = px + _ix + dx;
        double uy = py + _iy + dy;
        double mag = Math.Sqrt(ux * ux + uy * uy);
        if (mag > MaxStick)
        {
            double clamp = MaxStick / mag;
            ux *= clamp;
            uy *= clamp;
        }

        return (ux, uy);
    }
}
