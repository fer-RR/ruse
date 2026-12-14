namespace Ruse.App.Audio;

public sealed class LeslieRotaryProcessor : IAudioProcessor, IParameterizedProcessor
{
    public const string Id = "leslie-rotary";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private const int MaxDelayMs = 40;
    private static int MaxFrames => SampleRate * MaxDelayMs / 1000;
    private const float BaseDelayMs = 6f;

    private readonly AudioParameter[] _parameters;
    private readonly float[] _hornBuffer = new float[MaxFrames];
    private readonly float[] _drumBuffer = new float[MaxFrames];

    private volatile float _rate = 1.2f;
    private volatile float _drumRate = 0.8f;
    private volatile float _depth = 55f;
    private volatile float _crossover = 800f;
    private volatile float _acceleration = 50f;
    private volatile float _mix = 75f;
    private volatile float _level = 100f;

    private float _currentHornRate = 1.2f;
    private float _currentDrumRate = 0.8f;
    private float _currentDepth = 55f;
    private float _currentCrossover = 800f;
    private float _currentAcceleration = 50f;
    private float _currentMix = 75f;
    private float _currentLevel = 100f;
    private float _lowPass;
    private double _hornPhase;
    private double _drumPhase;
    private int _write;

    public LeslieRotaryProcessor()
    {
        _parameters =
        [
            Parameter("Rate", 0.1f, 10f, 1.2f, "Hz", true, () => _rate, v => _rate = Math.Clamp(v, 0.1f, 10f)),
            Parameter("Drum rate", 0.1f, 10f, 0.8f, "Hz", true, () => _drumRate, v => _drumRate = Math.Clamp(v, 0.1f, 10f)),
            Parameter("Depth", 0f, 100f, 55f, "%", false, () => _depth, v => _depth = Math.Clamp(v, 0f, 100f)),
            Parameter("Crossover", 200f, 4000f, 800f, "Hz", true, () => _crossover, v => _crossover = Math.Clamp(v, 200f, 4000f)),
            Parameter("Acceleration", 0f, 100f, 50f, "%", false, () => _acceleration, v => _acceleration = Math.Clamp(v, 0f, 100f)),
            Parameter("Mix", 0f, 100f, 75f, "%", false, () => _mix, v => _mix = Math.Clamp(v, 0f, 100f)),
            Parameter("Level", 0f, 200f, 100f, "%", false, () => _level, v => _level = Math.Clamp(v, 0f, 200f)),
        ];
    }

    public string TypeId => Id;
    public string DisplayName => "Leslie / rotary";
    public IReadOnlyList<AudioParameter> Parameters => _parameters;
    public int LatencySamples => 0;

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0 || samples.Length == 0)
        {
            return;
        }

        int channels = Math.Clamp(samples.Length / frames, 1, 2);
        float step = (float)(2.0 * Math.PI / SampleRate);
        float crossoverCoefficient = 1f - MathF.Exp(-2f * MathF.PI * _currentCrossover / SampleRate);
        float accelerationSeconds = 1f - (_currentAcceleration / 100f * 0.98f);
        float acceleration = 1f - MathF.Exp(-1f / MathF.Max(1f, accelerationSeconds * SampleRate));
        float baseDelay = BaseDelayMs * SampleRate / 1000f;

        for (int frame = 0; frame < frames; frame++)
        {
            _currentHornRate += (_rate - _currentHornRate) * acceleration;
            _currentDrumRate += (_drumRate - _currentDrumRate) * acceleration;
            _currentDepth = ParameterSmoothing.Approach(_currentDepth, _depth, ParameterSmoothing.FastAlpha);
            _currentCrossover = ParameterSmoothing.Approach(_currentCrossover, _crossover, ParameterSmoothing.SlowAlpha);
            _currentAcceleration = ParameterSmoothing.Approach(_currentAcceleration, _acceleration, ParameterSmoothing.SlowAlpha);
            _currentMix = ParameterSmoothing.Approach(_currentMix, _mix, ParameterSmoothing.FastAlpha);
            _currentLevel = ParameterSmoothing.Approach(_currentLevel, _level, ParameterSmoothing.FastAlpha);

            int index = frame * channels;
            float left = samples[index];
            float right = channels > 1 ? samples[index + 1] : left;
            float mono = (left + right) * 0.5f;
            float depthFrames = _currentDepth / 100f * 9f * SampleRate / 1000f;

            _lowPass += (mono - _lowPass) * crossoverCoefficient;
            float drum = _lowPass;
            float horn = mono - drum;
            _hornBuffer[_write] = horn;
            _drumBuffer[_write] = drum;

            float hornDelay = baseDelay + (depthFrames * MathF.Sin((float)_hornPhase));
            float drumDelay = (baseDelay * 1.5f) + (depthFrames * 0.35f * MathF.Sin((float)_drumPhase));
            float hornSample = Read(_hornBuffer, hornDelay);
            float drumSample = Read(_drumBuffer, drumDelay);

            float hornPan = MathF.Sin((float)_hornPhase);
            float drumPan = MathF.Sin((float)_drumPhase);
            float hornLeft = MathF.Sqrt((1f + hornPan) * 0.5f);
            float hornRight = MathF.Sqrt((1f - hornPan) * 0.5f);
            float drumLeft = MathF.Sqrt((1f + drumPan) * 0.5f);
            float drumRight = MathF.Sqrt((1f - drumPan) * 0.5f);

            float wetLeft = (hornSample * hornLeft) + (drumSample * drumLeft);
            float wetRight = (hornSample * hornRight) + (drumSample * drumRight);
            float gain = _currentLevel / 100f;
            float mix = _currentMix / 100f;
            samples[index] = left + (((wetLeft * gain) - left) * mix);
            if (channels > 1)
            {
                samples[index + 1] = right + (((wetRight * gain) - right) * mix);
            }

            _write++;
            if (_write >= MaxFrames) _write = 0;
            _hornPhase += step * _currentHornRate;
            _drumPhase += step * _currentDrumRate;
            if (_hornPhase >= 2.0 * Math.PI) _hornPhase -= 2.0 * Math.PI;
            if (_drumPhase >= 2.0 * Math.PI) _drumPhase -= 2.0 * Math.PI;
        }

        _lowPass = DenormalMath.Flush(_lowPass);
    }

    public void Reset()
    {
        Array.Clear(_hornBuffer);
        Array.Clear(_drumBuffer);
        _write = 0;
        _hornPhase = 0;
        _drumPhase = 0;
        _lowPass = 0f;
        _currentHornRate = _rate;
        _currentDrumRate = _drumRate;
        _currentDepth = _depth;
        _currentCrossover = _crossover;
        _currentAcceleration = _acceleration;
        _currentMix = _mix;
        _currentLevel = _level;
    }

    private float Read(float[] buffer, float delayFrames)
    {
        float read = _write - Math.Clamp(delayFrames, 1f, MaxFrames - 2f);
        while (read < 0f) read += MaxFrames;
        int first = (int)read;
        int second = first + 1;
        if (second >= MaxFrames) second = 0;
        float fraction = read - first;
        return buffer[first] + ((buffer[second] - buffer[first]) * fraction);
    }

    private static AudioParameter Parameter(
        string name, float min, float max, float value, string unit, bool logarithmic,
        Func<float> get, Action<float> set) => new()
    {
        Name = name,
        Min = min,
        Max = max,
        Default = value,
        Unit = unit,
        Logarithmic = logarithmic,
        Get = get,
        Set = set,
    };
}
