namespace Ruse.App.Audio;

public sealed class SpringReverbProcessor : IAudioProcessor, IParameterizedProcessor
{
    public const string Id = "spring-reverb";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private static int MaxPredelaySamples => SampleRate / 5 + 2;

    private readonly AudioParameter[] _parameters;
    private readonly SpringLine _left = new(37, 3, 5, 7, 11, 13);
    private readonly SpringLine _right = new(43, 4, 6, 8, 12, 14);
    private readonly DelayLine _predelayLeft = new(MaxPredelaySamples);
    private readonly DelayLine _predelayRight = new(MaxPredelaySamples);

    private volatile float _predelayMs = 15f;
    private volatile float _decay = 65f;
    private volatile float _damping = 40f;
    private volatile float _width = 80f;
    private volatile float _mix = 30f;
    private volatile float _level = 100f;
    private volatile float _tank = 1f;
    private volatile float _drip = 50f;

    private float _currentPredelay = 15f * SampleRate / 1000f;
    private float _currentDecay = 65f;
    private float _currentDamping = 40f;
    private float _currentWidth = 80f;
    private float _currentMix = 30f;
    private float _currentLevel = 100f;
    private float _currentTank = 1f;
    private float _currentDrip = 50f;

    public SpringReverbProcessor()
    {
        _parameters =
        [
            Parameter("Pre-delay", 0f, 200f, 15f, "ms", () => _predelayMs, v => _predelayMs = Math.Clamp(v, 0f, 200f)),
            Parameter("Decay", 0f, 100f, 65f, "%", () => _decay, v => _decay = Math.Clamp(v, 0f, 100f)),
            Parameter("Damping", 0f, 100f, 40f, "%", () => _damping, v => _damping = Math.Clamp(v, 0f, 100f)),
            Parameter("Tank", 0.5f, 2f, 1f, "", () => _tank, v => _tank = Math.Clamp(v, 0.5f, 2f)),
            Parameter("Drip", 0f, 100f, 50f, "%", () => _drip, v => _drip = Math.Clamp(v, 0f, 100f)),
            Parameter("Width", 0f, 100f, 80f, "%", () => _width, v => _width = Math.Clamp(v, 0f, 100f)),
            Parameter("Mix", 0f, 100f, 30f, "%", () => _mix, v => _mix = Math.Clamp(v, 0f, 100f)),
            Parameter("Level", 0f, 200f, 100f, "%", () => _level, v => _level = Math.Clamp(v, 0f, 200f)),
        ];
    }

    public string TypeId => Id;
    public string DisplayName => "Spring reverb";
    public IReadOnlyList<AudioParameter> Parameters => _parameters;
    public int LatencySamples => 0;

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0 || samples.Length == 0)
        {
            return;
        }

        int channels = Math.Clamp(samples.Length / frames, 1, 2);
        for (int frame = 0; frame < frames; frame++)
        {
            _currentPredelay += ((_predelayMs * SampleRate / 1000f) - _currentPredelay) * 0.002f;
            _currentDecay += (_decay - _currentDecay) * 0.002f;
            _currentDamping += (_damping - _currentDamping) * 0.002f;
            _currentWidth += (_width - _currentWidth) * 0.002f;
            _currentMix += (_mix - _currentMix) * 0.002f;
            _currentLevel += (_level - _currentLevel) * 0.002f;
            _currentTank += (_tank - _currentTank) * 0.002f;
            _currentDrip += (_drip - _currentDrip) * 0.002f;

            int index = frame * channels;
            float left = samples[index];
            float right = channels > 1 ? samples[index + 1] : left;

            _predelayLeft.Write(left);
            _predelayRight.Write(right);
            float preLeft = _predelayLeft.Read(_currentPredelay);
            float preRight = _predelayRight.Read(_currentPredelay);

            float feedback = 0.55f + (_currentDecay / 100f * 0.44f);
            float damping = 0.08f + (_currentDamping / 100f * 0.82f);
            float allpass = 0.55f + (_currentDrip / 100f * 0.2f);
            float wetLeft = _left.Process(preLeft, feedback, damping, _currentTank, allpass);
            float wetRight = _right.Process(preRight, feedback, damping, _currentTank, allpass);

            float middle = (wetLeft + wetRight) * 0.5f;
            float side = (wetLeft - wetRight) * 0.5f * (_currentWidth / 100f);
            wetLeft = middle + side;
            wetRight = middle - side;

            float gain = _currentLevel / 100f;
            float mix = _currentMix / 100f;
            samples[index] = left + ((wetLeft * gain) - left) * mix;
            if (channels > 1)
            {
                samples[index + 1] = right + ((wetRight * gain) - right) * mix;
            }
        }

        _left.Flush();
        _right.Flush();
        _predelayLeft.Flush();
        _predelayRight.Flush();
    }

    public void Reset()
    {
        _left.Reset();
        _right.Reset();
        _predelayLeft.Clear();
        _predelayRight.Clear();
        _currentPredelay = _predelayMs * SampleRate / 1000f;
        _currentDecay = _decay;
        _currentDamping = _damping;
        _currentWidth = _width;
        _currentMix = _mix;
        _currentLevel = _level;
        _currentTank = _tank;
        _currentDrip = _drip;
    }

    private static AudioParameter Parameter(
        string name, float min, float max, float value, string unit,
        Func<float> get, Action<float> set) => new()
    {
        Name = name,
        Min = min,
        Max = max,
        Default = value,
        Unit = unit,
        Get = get,
        Set = set,
    };

    private sealed class SpringLine
    {
        private readonly DelayLine _delay;
        private readonly DelayLine[] _allpasses;
        private readonly int[] _allpassDelays;
        private readonly int _delaySamples;
        private float _damp;

        public SpringLine(int delayMs, params int[] allpassDelaysMs)
        {
            _delaySamples = delayMs * SampleRate / 1000;
            _allpassDelays = new int[allpassDelaysMs.Length];
            _allpasses = new DelayLine[allpassDelaysMs.Length];
            for (int i = 0; i < allpassDelaysMs.Length; i++)
            {
                _allpassDelays[i] = allpassDelaysMs[i] * SampleRate / 1000;
                _allpasses[i] = new DelayLine(_allpassDelays[i] + 2);
            }

            _delay = new DelayLine(SampleRate / 10);
        }

        public float Process(float input, float feedback, float damping, float tankSize, float allpass)
        {
            float value = input;
            for (int i = 0; i < _allpasses.Length; i++)
            {
                value = ProcessAllpass(_allpasses[i], _allpassDelays[i], value, allpass);
            }

            float delayed = _delay.Read(Math.Clamp(_delaySamples * tankSize, 1f, _delay.Length - 2f));
            _damp += (delayed - _damp) * damping;
            _delay.Write(value + _damp * feedback);
            return _damp;
        }

        public void Reset()
        {
            _delay.Clear();
            foreach (var allpass in _allpasses)
            {
                allpass.Clear();
            }

            _damp = 0f;
        }

        public void Flush()
        {
            _delay.Flush();
            foreach (var allpass in _allpasses)
            {
                allpass.Flush();
            }

            _damp = DenormalMath.Flush(_damp);
        }

        private static float ProcessAllpass(DelayLine line, int delay, float input, float coefficient)
        {
            float delayed = line.Read(delay);
            float output = delayed - (coefficient * input);
            line.Write(input + (coefficient * output));
            return output;
        }
    }

    private sealed class DelayLine
    {
        private readonly float[] _buffer;
        private int _position;

        public DelayLine(int length)
        {
            _buffer = new float[Math.Max(4, length)];
        }

        public int Length => _buffer.Length;

        public void Write(float value)
        {
            _buffer[_position] = value;
            _position++;
            if (_position >= _buffer.Length) _position = 0;
        }

        public float Read(float delaySamples)
        {
            if (delaySamples <= 0f)
            {
                return _buffer[(_position - 1 + _buffer.Length) % _buffer.Length];
            }

            float read = _position - 1 - delaySamples;
            while (read < 0f) read += _buffer.Length;
            while (read >= _buffer.Length) read -= _buffer.Length;
            int first = (int)read;
            int second = first + 1;
            if (second >= _buffer.Length) second = 0;
            float fraction = read - first;
            return _buffer[first] + ((_buffer[second] - _buffer[first]) * fraction);
        }

        public void Clear() => Array.Clear(_buffer);

        public void Flush() => DenormalMath.Flush(_buffer);
    }
}
