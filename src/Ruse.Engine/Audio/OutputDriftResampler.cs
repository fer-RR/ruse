using System;
using System.Threading;

namespace Ruse.App.Audio;

internal sealed class OutputDriftResampler
{
    private const int CapacityFrames = 8192;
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
        int needed = (int)Math.Ceiling(outFrames * ratio) + 3;
        int room = CapacityFrames - _count;
        if (room > 0)
        {
            int want = Math.Min(needed - _count, room);
            if (want > 0)
            {
                int read = input.Read(_buffer.AsSpan(_count * channels, want * channels));
                _count += read / channels;
            }
        }

        int produced = 0;
        double position = _position;
        for (; produced < outFrames; produced++)
        {
            int index = (int)position;
            if (index + 2 >= _count)
            {
                break;
            }

            float fraction = (float)(position - index);
            int previous = Math.Max(0, index - 1) * channels;
            int first = index * channels;
            int second = first + channels;
            int third = second + channels;
            int target = produced * channels;
            for (int channel = 0; channel < channels; channel++)
            {
                float y0 = _buffer[previous + channel];
                float y1 = _buffer[first + channel];
                float y2 = _buffer[second + channel];
                float y3 = _buffer[third + channel];
                float a = (-0.5f * y0) + (1.5f * y1) - (1.5f * y2) + (0.5f * y3);
                float b = y0 - (2.5f * y1) + (2f * y2) - (0.5f * y3);
                float c = (-0.5f * y0) + (0.5f * y2);
                output[target + channel] = (((a * fraction) + b) * fraction + c) * fraction + y1;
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

        int consumed = Math.Min(Math.Max(0, (int)position - 1), _count - 1);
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
}

