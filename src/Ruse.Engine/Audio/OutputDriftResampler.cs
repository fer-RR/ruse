using System;
using System.Threading;

namespace Ruse.App.Audio;

internal sealed class OutputDriftResampler
{
    private const int CapacityFrames = 8192;
    private const int Taps = 24;
    private const int Phases = 1024;
    private const int Center = Taps / 2;
    private static readonly float[] Coefficients = BuildCoefficients();

    private readonly float[] _buffer = new float[CapacityFrames * 2];
    private int _count;
    private double _position;
    private int _resetRequested;
    private float _lastLeft;
    private float _lastRight;
    private bool _starved;
    private int _fadeInRemaining;

    public void Reset()
    {
        _count = 0;
        _position = 0;
        _starved = false;
        _fadeInRemaining = 0;
        _lastLeft = 0f;
        _lastRight = 0f;
        Interlocked.Exchange(ref _resetRequested, 0);
    }

    public void RequestReset() => Interlocked.Exchange(ref _resetRequested, 1);

    /// <summary>
    /// Resamples from <paramref name="input"/> into <paramref name="output"/>.
    /// Uses a 24-tap windowed-sinc interpolator at the fractional position so
    /// fan-out and clock-drift correction keep source-converter-class quality.
    /// Returns the number of frames actually produced; a short result is faded
    /// out instead of ending in a hard zero step, and the next call fades back
    /// in.
    /// </summary>
    public int Process(ISampleSource input, Span<float> output, int channels, double ratio)
    {
        if (Interlocked.Exchange(ref _resetRequested, 0) != 0)
        {
            Reset();
        }

        channels = Math.Max(1, channels);
        int outFrames = output.Length / channels;
        if (outFrames <= 0)
        {
            return 0;
        }

        if (_starved)
        {
            _fadeInRemaining = AudioEngineConfig.CrossfadeFrames;
            _starved = false;
        }

        int crossfadeFrames = AudioEngineConfig.CrossfadeFrames;
        if (_fadeInRemaining > crossfadeFrames)
        {
            _fadeInRemaining = crossfadeFrames;
        }

        ratio = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.99, 1.01) : 1.0;
        int needed = (int)Math.Ceiling(_position + outFrames * ratio) + Center + 4;
        if (needed > CapacityFrames)
        {
            needed = CapacityFrames;
        }

        int want = Math.Min(needed - _count, CapacityFrames - _count);
        if (want > 0)
        {
            int read = input.Read(_buffer.AsSpan(_count * channels, want * channels));
            _count += read / channels;
        }

        int produced = 0;
        double position = _position;
        for (; produced < outFrames; produced++)
        {
            int whole = (int)Math.Floor(position);
            int baseFrame = whole - Center;
            if (baseFrame + Taps > _count)
            {
                break;
            }

            double fraction = position - whole;
            double phasePosition = fraction * Phases;
            int phase0 = (int)phasePosition;
            if (phase0 >= Phases)
            {
                phase0 = Phases - 1;
            }

            float blend = (float)(phasePosition - phase0);
            int coeff0 = phase0 * Taps;
            int coeff1 = coeff0 + Taps;
            int target = produced * channels;
            for (int channel = 0; channel < channels; channel++)
            {
                float sum = 0f;
                for (int tap = 0; tap < Taps; tap++)
                {
                    int sourceFrame = baseFrame + tap;
                    if (sourceFrame < 0)
                    {
                        sourceFrame = 0;
                    }

                    float coefficient = Coefficients[coeff0 + tap] +
                        ((Coefficients[coeff1 + tap] - Coefficients[coeff0 + tap]) * blend);
                    sum += _buffer[(sourceFrame * channels) + channel] * coefficient;
                }

                output[target + channel] = sum;
            }

            position += ratio;
        }

        if (_fadeInRemaining > 0 && produced > 0)
        {
            int fade = Math.Min(produced, _fadeInRemaining);
            for (int frame = 0; frame < fade; frame++)
            {
                float t = 1f - ((_fadeInRemaining - frame) / (float)crossfadeFrames);
                int index = frame * channels;
                output[index] = _lastLeft + ((output[index] - _lastLeft) * t);
                if (channels > 1)
                {
                    output[index + 1] = _lastRight + ((output[index + 1] - _lastRight) * t);
                }
            }

            _fadeInRemaining -= fade;
        }

        if (produced < outFrames)
        {
            int missing = outFrames - produced;
            int fade = Math.Min(missing, crossfadeFrames);
            float lastLeft = produced > 0 ? output[(produced - 1) * channels] : _lastLeft;
            float lastRight = channels > 1
                ? (produced > 0 ? output[((produced - 1) * channels) + 1] : _lastRight)
                : lastLeft;
            for (int frame = 0; frame < fade; frame++)
            {
                float t = 1f - ((frame + 1) / (float)Math.Max(1, fade));
                int index = (produced + frame) * channels;
                output[index] = lastLeft * t;
                if (channels > 1)
                {
                    output[index + 1] = lastRight * t;
                }
            }

            int clearStart = (produced + fade) * channels;
            output[clearStart..].Clear();
            _starved = true;
            _fadeInRemaining = 0;
            _lastLeft = 0f;
            _lastRight = 0f;
        }
        else if (produced > 0)
        {
            _lastLeft = output[(produced - 1) * channels];
            _lastRight = channels > 1 ? output[((produced - 1) * channels) + 1] : _lastLeft;
        }

        int consumed = Math.Min(
            Math.Max(0, (int)Math.Floor(position) - Center),
            Math.Max(0, _count - 1));
        if (consumed > 0)
        {
            int retain = (_count - consumed) * channels;
            Buffer.BlockCopy(
                _buffer,
                consumed * channels * sizeof(float),
                _buffer,
                0,
                retain * sizeof(float));
            _count -= consumed;
            position -= consumed;
        }

        _position = position;
        return produced;
    }

    private static float[] BuildCoefficients()
    {
        var table = new float[(Phases + 1) * Taps];
        var window = new double[Taps];
        for (int k = 0; k < Taps; k++)
        {
            double x = 2.0 * Math.PI * k / (Taps - 1);
            window[k] = 0.35875 - (0.48829 * Math.Cos(x)) +
                        (0.14128 * Math.Cos(2.0 * x)) - (0.01168 * Math.Cos(3.0 * x));
        }

        for (int phase = 0; phase <= Phases; phase++)
        {
            double fraction = (double)phase / Phases;
            double sum = 0.0;
            int offset = phase * Taps;
            for (int k = 0; k < Taps; k++)
            {
                double m = (k - Center) - fraction;
                double sinc = Math.Abs(m) < 1e-9
                    ? 1.0
                    : Math.Sin(Math.PI * m) / (Math.PI * m);
                double value = sinc * window[k];
                table[offset + k] = (float)value;
                sum += value;
            }

            if (Math.Abs(sum) < 1e-12)
            {
                continue;
            }

            float inverse = (float)(1.0 / sum);
            for (int k = 0; k < Taps; k++)
            {
                table[offset + k] *= inverse;
            }
        }

        return table;
    }
}
