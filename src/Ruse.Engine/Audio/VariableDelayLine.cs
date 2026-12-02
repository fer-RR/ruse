namespace Ruse.App.Audio;

/// <summary>
/// A circular delay whose length can change without reallocating. Delay changes
/// crossfade over a few milliseconds so moving a mixer or lip-sync delay does
/// not click.
/// </summary>
public sealed class VariableDelayLine
{
    // Independent of the dropout crossfade: a delay edit should settle quickly.
    private const int FadeFrames = 64;

    private readonly float[] _buffer;
    private readonly int _maxFrames;
    private readonly int _channels;
    private int _write;
    private int _delayFrames;
    private int _activeDelay;
    private int _previousDelay;
    private int _fadeRemaining;
    private bool _initialized;

    public VariableDelayLine(int maxFrames, int channels)
    {
        _maxFrames = Math.Max(0, maxFrames);
        _channels = Math.Max(1, channels);
        _buffer = new float[Math.Max(1, _maxFrames * _channels)];
    }

    public int DelayFrames => Volatile.Read(ref _delayFrames);

    public void SetDelayFrames(int frames) =>
        Volatile.Write(ref _delayFrames, Math.Clamp(frames, 0, _maxFrames));

    public void Reset()
    {
        Array.Clear(_buffer);
        _write = 0;
        _activeDelay = 0;
        _previousDelay = 0;
        _fadeRemaining = 0;
        _initialized = false;
    }

    public void Process(Span<float> data, int channels)
    {
        int frameChannels = channels > 0 ? channels : _channels;
        int frames = data.Length / frameChannels;
        if (frames <= 0)
        {
            return;
        }

        int target = Volatile.Read(ref _delayFrames);
        if (!_initialized)
        {
            _activeDelay = target;
            _previousDelay = target;
            _initialized = true;
        }
        else if (target != _activeDelay)
        {
            _previousDelay = _activeDelay;
            _activeDelay = target;
            _fadeRemaining = FadeFrames;
        }

        int length = _buffer.Length;
        for (int frame = 0; frame < frames; frame++)
        {
            float blend = _fadeRemaining > 0
                ? 1f - (_fadeRemaining / (float)FadeFrames)
                : 1f;
            int index = frame * frameChannels;
            for (int channel = 0; channel < frameChannels; channel++)
            {
                float input = data[index + channel];
                float current = Read(_activeDelay, input);
                float sample = current;
                if (_fadeRemaining > 0)
                {
                    float previous = Read(_previousDelay, input);
                    sample = previous + ((current - previous) * blend);
                }

                data[index + channel] = sample;
                _buffer[_write] = input;
                _write++;
                if (_write >= length)
                {
                    _write = 0;
                }
            }

            if (_fadeRemaining > 0)
            {
                _fadeRemaining--;
                if (_fadeRemaining == 0)
                {
                    _previousDelay = _activeDelay;
                }
            }
        }
    }

    private float Read(int delayFrames, float input)
    {
        if (delayFrames <= 0)
        {
            return input;
        }

        int read = _write - (delayFrames * _channels);
        while (read < 0)
        {
            read += _buffer.Length;
        }

        while (read >= _buffer.Length)
        {
            read -= _buffer.Length;
        }

        return _buffer[read];
    }
}
