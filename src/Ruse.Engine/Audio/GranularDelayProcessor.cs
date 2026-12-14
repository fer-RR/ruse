namespace Ruse.App.Audio;

public sealed class GranularDelayProcessor : IAudioProcessor, IParameterizedProcessor, ITempoAwareProcessor
{
    public const string Id = "granular-delay";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private const int MaxChannels = 2;
    private const int MaxSeconds = 2;
    private static int MaxFrames => SampleRate * MaxSeconds;
    private const int MaxGrains = 12;
    private const int WindowSize = 2048;

    private static readonly float[] Window = BuildWindow();
    private static readonly string[] DivisionNames = ["1/4", "1/8", "1/16", "1/8D", "1/8T"];
    private static readonly double[] DivisionBeats = [1.0, 0.5, 0.25, 0.75, 1.0 / 3.0];

    private readonly AudioParameter[] _parameters;
    private readonly float[] _buffer = new float[MaxFrames * MaxChannels];
    private readonly Grain[] _grains = new Grain[MaxGrains];

    private volatile float _grainMs = 80f;
    private volatile float _density = 8f;
    private volatile float _delayMs = 500f;
    private volatile float _pitch = 0f;
    private volatile float _spread = 30f;
    private volatile float _mix = 50f;
    private volatile float _level = 100f;
    private volatile float _feedback;
    private volatile float _reverse;
    private volatile float _sync;
    private volatile float _division;
    private volatile float _tempo = 120f;

    private int _write;
    private float _spawnAccumulator;
    private uint _rng = 0x9E3779B9u;
    private float _currentMix = 50f;
    private float _currentLevel = 100f;
    private float _currentFeedback;
    private float _feedbackLeft;
    private float _feedbackRight;

    public GranularDelayProcessor()
    {
        for (int i = 0; i < MaxGrains; i++)
        {
            _grains[i] = new Grain();
        }

        _parameters =
        [
            Parameter("Grain size", 10f, 200f, 80f, "ms", () => _grainMs, v => _grainMs = Math.Clamp(v, 10f, 200f)),
            Parameter("Density", 1f, 30f, 8f, "/s", () => _density, v => _density = Math.Clamp(v, 1f, 30f)),
            Parameter("Delay", 50f, 2000f, 500f, "ms", () => _delayMs, v => _delayMs = Math.Clamp(v, 50f, 2000f)),
            Toggle("Sync", () => _sync, v => _sync = v >= 0.5f ? 1f : 0f),
            Choice("Division", DivisionNames, () => _division, v => _division = Math.Clamp(MathF.Round(v), 0f, DivisionNames.Length - 1)),
            Parameter("Pitch", -12f, 12f, 0f, "st", () => _pitch, v => _pitch = Math.Clamp(v, -12f, 12f)),
            Parameter("Spread", 0f, 100f, 30f, "%", () => _spread, v => _spread = Math.Clamp(v, 0f, 100f)),
            Parameter("Mix", 0f, 100f, 50f, "%", () => _mix, v => _mix = Math.Clamp(v, 0f, 100f)),
            Parameter("Level", 0f, 200f, 100f, "%", () => _level, v => _level = Math.Clamp(v, 0f, 200f)),
            Parameter("Feedback", 0f, 90f, 0f, "%", () => _feedback, v => _feedback = Math.Clamp(v, 0f, 90f)),
            Toggle("Reverse", () => _reverse, v => _reverse = v >= 0.5f ? 1f : 0f),
        ];
    }

    public string TypeId => Id;
    public string DisplayName => "Granular delay";
    public IReadOnlyList<AudioParameter> Parameters => _parameters;
    public int LatencySamples => 0;

    public void SetTempo(double bpm) => _tempo = (float)Math.Clamp(bpm, 20.0, 300.0);

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0 || samples.Length == 0)
        {
            return;
        }

        int channels = Math.Clamp(samples.Length / frames, 1, MaxChannels);
        _currentMix = ParameterSmoothing.Approach(_currentMix, _mix, ParameterSmoothing.FastAlpha);
        _currentLevel = ParameterSmoothing.Approach(_currentLevel, _level, ParameterSmoothing.FastAlpha);
        float mix = _currentMix / 100f;
        float level = _currentLevel / 100f;

        for (int frame = 0; frame < frames; frame++)
        {
            _spawnAccumulator += _density / SampleRate;
            while (_spawnAccumulator >= 1f)
            {
                SpawnGrain();
                _spawnAccumulator -= 1f;
            }

            _currentFeedback = ParameterSmoothing.Approach(
                _currentFeedback, _feedback, ParameterSmoothing.FastAlpha);
            float feedback = Math.Clamp(_currentFeedback / 100f, 0f, 0.9f);
            int index = frame * channels;
            float left = samples[index];
            float right = channels > 1 ? samples[index + 1] : left;
            _buffer[(_write * MaxChannels)] = Math.Clamp(left + _feedbackLeft, -4f, 4f);
            _buffer[(_write * MaxChannels) + 1] = Math.Clamp(right + _feedbackRight, -4f, 4f);

            float wetLeft = 0f;
            float wetRight = 0f;
            for (int i = 0; i < MaxGrains; i++)
            {
                var grain = _grains[i];
                if (!grain.Active)
                {
                    continue;
                }

                double read = grain.Start + (grain.Age * grain.Rate);
                int windowIndex = (int)((long)grain.Age * (WindowSize - 1) / grain.Length);
                float window = Window[Math.Clamp(windowIndex, 0, WindowSize - 1)];
                wetLeft += Read(read, 0) * window * grain.LeftGain;
                wetRight += Read(read, 1) * window * grain.RightGain;

                grain.Age++;
                if (grain.Age >= grain.Length)
                {
                    grain.Active = false;
                }
            }

            _feedbackLeft = Math.Clamp(wetLeft * level * feedback, -1f, 1f);
            _feedbackRight = Math.Clamp(wetRight * level * feedback, -1f, 1f);
            float dryGain = 1f - mix;
            samples[index] = Math.Clamp(
                (left * dryGain) + (wetLeft * level * mix), -4f, 4f);
            if (channels > 1)
            {
                samples[index + 1] = Math.Clamp(
                    (right * dryGain) + (wetRight * level * mix), -4f, 4f);
            }

            _write++;
            if (_write >= MaxFrames) _write = 0;
        }
    }

    public void Reset()
    {
        Array.Clear(_buffer);
        foreach (var grain in _grains)
        {
            grain.Active = false;
            grain.Age = 0;
        }

        _write = 0;
        _spawnAccumulator = 0f;
        _rng = 0x9E3779B9u;
        _currentMix = _mix;
        _currentLevel = _level;
        _currentFeedback = _feedback;
        _feedbackLeft = 0f;
        _feedbackRight = 0f;
    }

    private void SpawnGrain()
    {
        Grain? grain = null;
        for (int i = 0; i < MaxGrains; i++)
        {
            if (!_grains[i].Active)
            {
                grain = _grains[i];
                break;
            }
        }

        if (grain == null)
        {
            return;
        }

        bool reverse = _reverse >= 0.5f;
        float spread = _spread / 100f;
        double maxDelay = reverse ? MaxFrames - 2 - 256 : MaxFrames - 2;
        double delayMs = _delayMs;
        if (_sync >= 0.5f)
        {
            int division = Math.Clamp(
                (int)MathF.Round(_division), 0, DivisionBeats.Length - 1);
            delayMs = 60000.0 / Math.Max(20.0, _tempo) * DivisionBeats[division];
        }

        double delayFrames = Math.Clamp(delayMs * SampleRate / 1000.0, 64.0, maxDelay);
        double rate = Math.Pow(2.0, (_pitch + ((NextFloat() * 2f - 1f) * spread * 2f)) / 12.0);
        int maxLength = reverse
            ? (int)((MaxFrames - 2 - delayFrames) / rate)
            : (int)(delayFrames / rate);
        maxLength = Math.Max(64, maxLength);
        int length = Math.Clamp((int)(_grainMs * SampleRate / 1000f), 64, maxLength);
        double jitter = NextFloat() * spread * delayFrames * 0.25;
        double start = _write - delayFrames - jitter;
        while (start < 0.0) start += MaxFrames;
        while (start >= MaxFrames) start -= MaxFrames;

        float pan = (NextFloat() * 2f - 1f) * spread;
        grain.Active = true;
        grain.Start = start;
        grain.Length = length;
        grain.Age = 0;
        grain.Rate = reverse ? -rate : rate;
        grain.LeftGain = MathF.Sqrt((1f - pan) * 0.5f);
        grain.RightGain = MathF.Sqrt((1f + pan) * 0.5f);
    }

    private float Read(double framePosition, int channel)
    {
        while (framePosition < 0.0) framePosition += MaxFrames;
        while (framePosition >= MaxFrames) framePosition -= MaxFrames;
        int first = (int)framePosition;
        int second = first + 1;
        if (second >= MaxFrames) second = 0;
        float fraction = (float)(framePosition - first);
        float a = _buffer[(first * MaxChannels) + channel];
        float b = _buffer[(second * MaxChannels) + channel];
        return a + ((b - a) * fraction);
    }

    private float NextFloat()
    {
        _rng ^= _rng << 13;
        _rng ^= _rng >> 17;
        _rng ^= _rng << 5;
        return (_rng & 0xFFFFFFu) / 16777216f;
    }

    private static float[] BuildWindow()
    {
        var window = new float[WindowSize];
        for (int i = 0; i < window.Length; i++)
        {
            window[i] = 0.5f - (0.5f * MathF.Cos(2f * MathF.PI * i / (window.Length - 1)));
        }

        return window;
    }

    private static AudioParameter Toggle(
        string name, Func<float> get, Action<float> set) => new()
    {
        Name = name,
        Min = 0f,
        Max = 1f,
        Default = get(),
        IsToggle = true,
        IsInteger = true,
        Get = get,
        Set = set,
    };

    private static AudioParameter Choice(
        string name, string[] options, Func<float> get, Action<float> set) => new()
    {
        Name = name,
        Min = 0f,
        Max = Math.Max(0, options.Length - 1),
        Default = get(),
        IsChoice = true,
        IsInteger = true,
        Options = options,
        Get = get,
        Set = set,
    };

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

    private sealed class Grain
    {
        public bool Active;
        public double Start;
        public int Length;
        public int Age;
        public double Rate;
        public float LeftGain;
        public float RightGain;
    }
}
