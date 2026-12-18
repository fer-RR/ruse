using System.Diagnostics;

namespace Ruse.App.Audio;

public sealed partial class SourceNode
{
    // The servo steers the capture ring with the same resampler the clock
    // correction uses. 60 ppm per ms of error closes a 10 ms offset in roughly
    // half a minute; 250 ppm is 0.025 % (0.43 cent) of pitch, far below the
    // audible bend threshold. The integral trims a small residual the clock
    // estimate leaves behind.
    private readonly CaptureServoController _servo = new();
    private long _servoLastTicks;
    private long _servoLastLogTicks;

    /// <summary>
    /// The capture-ring level this source holds, in ms. Process loopback
    /// packets arrive every 10 ms, so two packets is the smallest cushion that
    /// still has a full packet of scheduling margin. The prefill policy and the
    /// servo target use the same value so startup does not spend a minute
    /// draining or filling the ring.
    /// </summary>
    internal double ServoTargetMs => Kind switch
    {
        SourceKind.Application or SourceKind.SystemLoopback =>
            Math.Clamp(CaptureBufferMs > 0 ? CaptureBufferMs : 20.0, 20.0, 30.0),
        SourceKind.Device => Math.Clamp(CaptureBufferMs, 5.0, 30.0),
        _ => 0.0,
    };

    /// <summary>Servo offset currently applied on top of the clock correction.</summary>
    internal double ServoPpm => _servo.Ppm;

    /// <summary>Smoothed capture-ring level the servo is acting on, in ms.</summary>
    internal double ServoFillMs => _servo.FillMs;

    /// <summary>Controller state for deterministic tests.</summary>
    internal CaptureServoController ServoController => _servo;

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
            _servo.TargetMs = ServoTargetMs;
            _servo.Prime(BufferedMs);
            return;
        }

        double dt = (now - _servoLastTicks) / (double)Stopwatch.Frequency;
        if (dt < CaptureServoController.IntervalSeconds)
        {
            return;
        }

        _servoLastTicks = now;
        double fill = BufferedMs;
        _servo.TargetMs = ServoTargetMs;
        if (!_servo.Update(fill, dt))
        {
            return;
        }

        ApplyConverterDrift();

        // Quiet in steady state; only surface a servo that is far from its
        // target or pinned at the limit (the cases worth debugging).
        double error = _servo.FillMs - _servo.TargetMs;
        long stamp = Environment.TickCount64;
        if ((Math.Abs(error) > 6.0 || Math.Abs(_servo.Ppm) >= CaptureServoController.LimitPpm - 0.5) &&
            stamp - Interlocked.Read(ref _servoLastLogTicks) >= 20_000)
        {
            Interlocked.Exchange(ref _servoLastLogTicks, stamp);
            double outPpm = double.IsNaN(_outputClockPpm) ? 0.0 : _outputClockPpm;
            AudioFaultLog.ReportWarning(
                $"Capture servo '{Title}': fill {_servo.FillMs:0.0} ms of " +
                $"{ServoTargetMs:0.0} ms, servo {_servo.Ppm:0.0} ppm " +
                $"(drift {_driftPpm:0.0}, output {outPpm:0.0}, " +
                $"backlog {fill:0.0}, integral {_servo.Integral:0.0}).");
        }
    }

    private void ResetCaptureServo()
    {
        if (_servo.Ppm == 0 && _servo.FillMs == 0 && _servo.Integral == 0 &&
            _servoLastTicks == 0)
        {
            return;
        }

        bool applied = _servo.Ppm != 0;
        _servo.Reset();
        _servoLastTicks = 0;
        if (applied)
        {
            ApplyConverterDrift();
        }
    }
}
