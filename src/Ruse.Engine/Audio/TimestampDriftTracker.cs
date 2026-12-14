namespace Ruse.App.Audio;

internal enum CapturePacketTiming
{
    Normal,
    Gap,
    Duplicate,
    Reset,
}

/// <summary>
/// Estimates a capture clock from the device frame position and QPC timestamp
/// that WASAPI attaches to each packet. Two 4-second windows are enough to
/// confirm a stable source clock without feeding gaps or duplicates into the
/// resampler, and the longer window averages the per-packet timestamp jitter.
/// </summary>
internal sealed class TimestampDriftTracker
{
    private const long WindowTicks = 40_000_000; // 4 seconds in 100-ns QPC units
    private const int MaxGapStreak = 8;

    private bool _active;
    private bool _baseValid;
    private bool _disabled;
    private bool _devicePositionUsable = true;
    private int _gapStreak;
    private long _lastDevice;
    private long _lastQpc;
    private long _windowDevice;
    private long _windowQpc;
    private long _windowFrames;

    public bool Disabled => _disabled;
    public long LastDeviceDelta { get; private set; }
    public long LastQpcDelta { get; private set; }
    public int LastFrames { get; private set; }

    public void Reset()
    {
        _active = false;
        _baseValid = false;
        _disabled = false;
        _devicePositionUsable = true;
        _gapStreak = 0;
        _lastDevice = 0;
        _lastQpc = 0;
        _windowDevice = 0;
        _windowQpc = 0;
        _windowFrames = 0;
        LastDeviceDelta = 0;
        LastQpcDelta = 0;
        LastFrames = 0;
    }

    /// <summary>
    /// Returns the packet classification and, once a full window has elapsed,
    /// a measured source ppm value.
    /// </summary>
    public CapturePacketTiming Update(
        int frames,
        long devicePosition,
        long qpcPosition,
        int sourceSampleRate,
        out double? measuredPpm)
    {
        measuredPpm = null;
        if (_disabled || frames <= 0 || sourceSampleRate <= 0)
        {
            return CapturePacketTiming.Normal;
        }

        if (!_active)
        {
            _active = true;
            _baseValid = false;
            _windowQpc = 0;
            _windowDevice = 0;
        }

        CapturePacketTiming timing = CapturePacketTiming.Normal;
        if (_baseValid)
        {
            long deviceDelta = devicePosition - _lastDevice;
            long qpcDelta = qpcPosition - _lastQpc;
            LastDeviceDelta = deviceDelta;
            LastQpcDelta = qpcDelta;
            LastFrames = frames;
            if (deviceDelta < 0 || qpcDelta < 0)
            {
                // The endpoint restarted its position counter.
                timing = CapturePacketTiming.Reset;
                _baseValid = false;
                _windowQpc = 0;
            }
            else if (qpcDelta == 0)
            {
                if (deviceDelta == 0)
                {
                    return CapturePacketTiming.Duplicate;
                }

                timing = CapturePacketTiming.Gap;
                _baseValid = false;
                _windowQpc = 0;
            }
            else if (_devicePositionUsable)
            {
                if (deviceDelta == 0)
                {
                    // Process loopback often leaves the device position static.
                    // Fall back to QPC + packet length for this stream instead
                    // of rejecting every packet as a discontinuity.
                    _devicePositionUsable = false;
                    _windowDevice = devicePosition;
                    _windowQpc = qpcPosition;
                    _windowFrames = frames;
                    _lastDevice = devicePosition;
                    _lastQpc = qpcPosition;
                    _baseValid = true;
                    return CapturePacketTiming.Normal;
                }

                if (deviceDelta > frames + 1 || deviceDelta < frames - 1)
                {
                    // A real gap/overlap on an endpoint with usable positions.
                    timing = CapturePacketTiming.Gap;
                    _baseValid = false;
                    _windowQpc = 0;
                }
            }
            else
            {
                long expectedTicks = frames * 10_000_000L / sourceSampleRate;
                long slack = Math.Max(20_000, expectedTicks / 4);
                if (qpcDelta > expectedTicks + slack || qpcDelta < expectedTicks - slack)
                {
                    timing = CapturePacketTiming.Gap;
                    _baseValid = false;
                    _windowQpc = 0;
                }
            }
        }

        _lastDevice = devicePosition;
        _lastQpc = qpcPosition;
        _baseValid = true;

        if (timing != CapturePacketTiming.Normal)
        {
            _gapStreak++;
            if (_gapStreak >= MaxGapStreak)
            {
                // Some endpoints report QPC but leave the device position
                // static or inconsistent. Fall back to the stopwatch estimator
                // instead of rejecting every packet as a gap.
                _disabled = true;
                _active = false;
                _baseValid = false;
                _windowQpc = 0;
            }

            _windowDevice = devicePosition;
            _windowQpc = qpcPosition;
            _windowFrames = frames;
            return timing;
        }

        _gapStreak = 0;
        if (_windowQpc == 0)
        {
            _windowDevice = devicePosition;
            _windowQpc = qpcPosition;
            _windowFrames = frames;
            return timing;
        }

        long elapsed = qpcPosition - _windowQpc;
        long advance = _devicePositionUsable
            ? devicePosition - _windowDevice
            : _windowFrames;
        if (elapsed <= 0 || advance <= 0)
        {
            _windowDevice = devicePosition;
            _windowQpc = qpcPosition;
            _windowFrames = frames;
            return timing;
        }

        if (elapsed < WindowTicks)
        {
            _windowFrames += frames;
            return timing;
        }

        if (elapsed > WindowTicks * 5)
        {
            // A pause or stall: do not feed a stale window into the estimate.
            _windowDevice = devicePosition;
            _windowQpc = qpcPosition;
            _windowFrames = frames;
            return timing;
        }

        double measuredRate = advance * 10_000_000.0 / elapsed;
        measuredPpm = ((measuredRate / sourceSampleRate) - 1.0) * 1_000_000.0;
        _windowDevice = devicePosition;
        _windowQpc = qpcPosition;
        _windowFrames = frames;
        return timing;
    }
}
