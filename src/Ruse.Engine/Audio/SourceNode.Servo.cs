using System.Diagnostics;

namespace Ruse.App.Audio;

public sealed partial class SourceNode
{
    // The servo steers the capture ring with the same resampler the clock
    // correction uses. 60 ppm per ms of error closes a 10 ms offset in roughly
    // half a minute; 250 ppm is 0.025 % (0.43 cent) of pitch, far below the
    // audible bend threshold. The integral is only there to trim a small
    // residual the clock estimate leaves behind.
    private const double ServoKp = 60.0;
    private const double ServoKi = 0.25;
    private const double ServoLimitPpm = 250.0;
    private const double ServoIntegralLimitPpm = 100.0;
    private const double ServoEmaSeconds = 2.0;
    private const double ServoIntervalSeconds = 0.1;

    private double _servoPpm;
    private double _servoFillMs;
    private double _servoIntegral;
    private long _servoLastTicks;
    private long _servoLastLogTicks;

    /// <summary>
    /// The capture-ring level this source holds, in ms. Process loopback
    /// packets arrive every 10 ms, so two packets is the smallest cushion that
    /// still has a full packet of scheduling margin.
    /// </summary>
    internal double ServoTargetMs => Kind switch
    {
        SourceKind.Application or SourceKind.SystemLoopback => 20.0,
        SourceKind.Device => Math.Clamp(CaptureBufferMs, 5.0, 30.0),
        _ => 0.0,
    };

    /// <summary>Servo offset currently applied on top of the clock correction.</summary>
    internal double ServoPpm => _servoPpm;

    /// <summary>Smoothed capture-ring level the servo is acting on, in ms.</summary>
    internal double ServoFillMs => _servoFillMs;

    /// <summary>
    /// Nudges the source resampler so the capture ring stays at its target.
    /// Runs on the capture thread after each decoded packet and is throttled
    /// to 10 Hz. A positive error (too much buffered) speeds the converter up
    /// and drains the ring; a negative one slows it down and fills the ring.
    /// It never skips or inserts audio, so there is nothing to click.
    /// </summary>
    private void UpdateCaptureServo()
    {
        if (ServoTargetMs <= 0 || !_driftReady || !HasConsumers)
        {
            ResetCaptureServo();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_servoLastTicks == 0)
        {
            _servoLastTicks = now;
            _servoFillMs = BufferedMs;
            return;
        }

        double dt = (now - _servoLastTicks) / (double)Stopwatch.Frequency;
        if (dt < ServoIntervalSeconds)
        {
            return;
        }

        _servoLastTicks = now;
        double fill = BufferedMs;

        // The ring sawtooths by one packet as each capture burst is consumed;
        // the EMA is what the servo is allowed to see.
        double alpha = 1.0 - Math.Exp(-dt / ServoEmaSeconds);
        _servoFillMs += (fill - _servoFillMs) * alpha;

        double error = _servoFillMs - ServoTargetMs;

        // Integrate only near the setpoint: the proportional term does the
        // draining, and integrating a 30 ms startup offset would wind up and
        // overshoot.
        if (Math.Abs(error) < 5.0)
        {
            _servoIntegral = Math.Clamp(
                _servoIntegral + (error * ServoKi * dt),
                -ServoIntegralLimitPpm,
                ServoIntegralLimitPpm);
        }

        double servo = Math.Clamp(
            (error * ServoKp) + _servoIntegral,
            -ServoLimitPpm,
            ServoLimitPpm);
        if (Math.Abs(servo - _servoPpm) < 0.5)
        {
            return;
        }

        _servoPpm = servo;
        ApplyConverterDrift();

        // Quiet in steady state; only surface a servo that is far from its
        // target or pinned at the limit (the cases worth debugging).
        long stamp = Environment.TickCount64;
        if ((Math.Abs(error) > 6.0 || Math.Abs(servo) >= ServoLimitPpm - 0.5) &&
            stamp - Interlocked.Read(ref _servoLastLogTicks) >= 20_000)
        {
            Interlocked.Exchange(ref _servoLastLogTicks, stamp);
            double outPpm = double.IsNaN(_outputClockPpm) ? 0.0 : _outputClockPpm;
            AudioFaultLog.ReportWarning(
                $"Capture servo '{Title}': fill {_servoFillMs:0.0} ms of " +
                $"{ServoTargetMs:0.0} ms, servo {_servoPpm:0.0} ppm " +
                $"(drift {_driftPpm:0.0}, output {outPpm:0.0}, " +
                $"backlog {fill:0.0}, integral {_servoIntegral:0.0}).");
        }
    }

    private void ResetCaptureServo()
    {
        if (_servoPpm == 0 &&
            _servoFillMs == 0 &&
            _servoIntegral == 0 &&
            _servoLastTicks == 0)
        {
            return;
        }

        bool applied = _servoPpm != 0;
        _servoPpm = 0;
        _servoFillMs = 0;
        _servoIntegral = 0;
        _servoLastTicks = 0;
        if (applied)
        {
            ApplyConverterDrift();
        }
    }
}
