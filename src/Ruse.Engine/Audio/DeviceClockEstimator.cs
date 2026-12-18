using System.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>
/// Estimates the output device clock relative to the graph rate from
/// timestamped hardware positions (WasapiPlayer.GetPosition / IAudioClock).
/// A long least-squares window keeps callback quantisation out of the estimate.
/// </summary>
internal sealed class DeviceClockEstimator
{
    private const int SampleCapacity = 96; // ~24 s at 4 Hz
    private const double WarmupSeconds = 1.5;
    private const double MinWindowSeconds = 8.0;
    private const double Smoothing = 0.2;

    private readonly long[] _sampleTicks = new long[SampleCapacity];
    private readonly double[] _sampleFrames = new double[SampleCapacity];
    private int _write;
    private int _count;
    private long _warmupStartTicks;
    private long _lastSampleTicks;

    public double Ppm { get; private set; }
    public bool Ready { get; private set; }
    public int StreamRate { get; set; } = 48000;

    public void Reset()
    {
        _write = 0;
        _count = 0;
        _warmupStartTicks = 0;
        _lastSampleTicks = 0;
        Ppm = 0;
        Ready = false;
    }

    /// <summary>
    /// Adds a device position sample and returns true when the published
    /// estimate changed. Duplicate or out-of-order samples are ignored.
    /// </summary>
    public bool AddSample(long sampleTicks, double frames)
    {
        if (!double.IsFinite(frames) || frames <= 0 || sampleTicks <= 0)
        {
            return false;
        }

        if (_lastSampleTicks != 0 && sampleTicks <= _lastSampleTicks)
        {
            return false;
        }

        if (_warmupStartTicks == 0)
        {
            _warmupStartTicks = sampleTicks;
            _lastSampleTicks = sampleTicks;
            return false;
        }

        _lastSampleTicks = sampleTicks;
        double elapsed = (sampleTicks - _warmupStartTicks) / (double)Stopwatch.Frequency;
        if (elapsed < WarmupSeconds)
        {
            return false;
        }

        _sampleTicks[_write] = sampleTicks;
        _sampleFrames[_write] = frames;
        _write = (_write + 1) % SampleCapacity;
        if (_count < SampleCapacity)
        {
            _count++;
        }

        if (_count < 8)
        {
            return false;
        }

        int oldestIndex = (_write - _count + SampleCapacity) % SampleCapacity;
        long oldestTicks = _sampleTicks[oldestIndex];
        long newestTicks = _sampleTicks[(_write - 1 + SampleCapacity) % SampleCapacity];
        double span = (newestTicks - oldestTicks) / (double)Stopwatch.Frequency;
        if (span < MinWindowSeconds)
        {
            return false;
        }

        double sumT = 0, sumY = 0, sumTT = 0, sumTY = 0;
        int count = _count;
        for (int i = 0; i < count; i++)
        {
            int index = (oldestIndex + i) % SampleCapacity;
            double t = (_sampleTicks[index] - newestTicks) / (double)Stopwatch.Frequency;
            double y = _sampleFrames[index];
            sumT += t;
            sumY += y;
            sumTT += t * t;
            sumTY += t * y;
        }

        double denominator = (count * sumTT) - (sumT * sumT);
        if (Math.Abs(denominator) < 1e-12)
        {
            return false;
        }

        double slope = ((count * sumTY) - (sumT * sumY)) / denominator;
        if (!double.IsFinite(slope) || slope <= 0)
        {
            return false;
        }

        double ppm = Math.Clamp(
            ((slope / Math.Max(1, StreamRate)) - 1.0) * 1_000_000.0, -200.0, 200.0);
        double previous = Ppm;
        Ppm = Ready ? (Ppm * (1.0 - Smoothing)) + (ppm * Smoothing) : ppm;
        Ready = true;
        return Math.Abs(Ppm - previous) >= 0.05;
    }
}
