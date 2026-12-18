namespace Ruse.App.Audio;

/// <summary>
/// Pure capture-ring servo controller: turns smoothed fill error into a
/// resampler ppm offset. Extracted from <see cref="SourceNode"/> so convergence
/// and overshoot can be tested deterministically without audio hardware.
/// </summary>
internal sealed class CaptureServoController
{
    public const double Kp = 60.0;
    public const double Ki = 0.25;
    public const double LimitPpm = 250.0;
    public const double IntegralLimitPpm = 100.0;
    public const double EmaSeconds = 2.0;
    public const double IntervalSeconds = 0.1;
    public const double ChangeThresholdPpm = 0.5;

    public double TargetMs { get; set; } = 20.0;
    public double Ppm { get; private set; }
    public double FillMs { get; private set; }
    public double Integral { get; private set; }

    public void Prime(double fillMs)
    {
        if (double.IsFinite(fillMs))
        {
            FillMs = fillMs;
        }
    }

    /// <summary>
    /// Updates the EMA and controller by <paramref name="dtSeconds"/>.
    /// Returns true when the ppm output changed by at least 0.5 ppm.
    /// </summary>
    public bool Update(double fillMs, double dtSeconds)
    {
        if (!double.IsFinite(fillMs) || !double.IsFinite(dtSeconds) || dtSeconds <= 0)
        {
            return false;
        }

        if (FillMs == 0 && Ppm == 0 && Integral == 0)
        {
            FillMs = fillMs;
        }
        else
        {
            double alpha = 1.0 - Math.Exp(-dtSeconds / EmaSeconds);
            FillMs += (fillMs - FillMs) * alpha;
        }

        double error = FillMs - TargetMs;
        if (Math.Abs(error) < 5.0)
        {
            Integral = Math.Clamp(
                Integral + (error * Ki * dtSeconds),
                -IntegralLimitPpm,
                IntegralLimitPpm);
        }

        double next = Math.Clamp((error * Kp) + Integral, -LimitPpm, LimitPpm);
        if (Math.Abs(next - Ppm) < ChangeThresholdPpm)
        {
            return false;
        }

        Ppm = next;
        return true;
    }

    public void Reset()
    {
        Ppm = 0;
        FillMs = 0;
        Integral = 0;
    }
}
