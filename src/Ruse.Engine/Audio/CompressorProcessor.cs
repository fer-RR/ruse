namespace Ruse.App.Audio;

/// <summary>
/// Stereo-linked feed-forward compressor with soft knee, peak/RMS detection,
/// a sidechain high-pass filter and look-ahead gain smoothing. It replaces the
/// simpler NAudio compressor while keeping its parameter names for presets.
/// </summary>
public sealed class CompressorProcessor : IAudioProcessor, IParameterizedProcessor
{
    public const string Id = "compressor";

    private const int SampleRate = 48000;
    private const int MaxLookahead = 480; // 10 ms

    private readonly float[] _delayLeft = new float[MaxLookahead + 1];
    private readonly float[] _delayRight = new float[MaxLookahead + 1];
    private readonly AudioParameter[] _parameters;

    private volatile float _thresholdDb = -18f;
    private volatile float _ratio = 4f;
    private volatile float _kneeDb = 6f;
    private volatile float _attackMs = 10f;
    private volatile float _releaseMs = 100f;
    private volatile float _makeupDb;
    private volatile bool _rmsDetector;
    private volatile float _lookaheadMs = 0f;
    private volatile float _sidechainHpfHz = 90f;
    private volatile float _mix = 1f;

    private int _delayPosition;
    private float _highPassInput;
    private float _highPassOutput;
    private float _rmsPower;
    private volatile float _gainReductionDb;
    private bool _initialized;

    public CompressorProcessor()
    {
        _parameters =
        [
            new AudioParameter
            {
                Name = "Threshold",
                Min = -60f,
                Max = 0f,
                Default = -18f,
                Unit = "dB",
                Get = () => _thresholdDb,
                Set = value => _thresholdDb = Math.Clamp(value, -60f, 0f),
            },
            new AudioParameter
            {
                Name = "Ratio",
                Min = 1f,
                Max = 20f,
                Default = 4f,
                Get = () => _ratio,
                Set = value => _ratio = Math.Clamp(value, 1f, 20f),
            },
            new AudioParameter
            {
                Name = "Knee",
                Min = 0f,
                Max = 24f,
                Default = 6f,
                Unit = "dB",
                Get = () => _kneeDb,
                Set = value => _kneeDb = Math.Clamp(value, 0f, 24f),
            },
            new AudioParameter
            {
                Name = "Attack",
                Min = 0.1f,
                Max = 200f,
                Default = 10f,
                Unit = "ms",
                Get = () => _attackMs,
                Set = value => _attackMs = Math.Clamp(value, 0.1f, 200f),
            },
            new AudioParameter
            {
                Name = "Release",
                Min = 5f,
                Max = 1000f,
                Default = 100f,
                Unit = "ms",
                Get = () => _releaseMs,
                Set = value => _releaseMs = Math.Clamp(value, 5f, 1000f),
            },
            new AudioParameter
            {
                Name = "Make-up",
                Min = 0f,
                Max = 24f,
                Default = 0f,
                Unit = "dB",
                Get = () => _makeupDb,
                Set = value => _makeupDb = Math.Clamp(value, 0f, 24f),
            },
            new AudioParameter
            {
                Name = "Detector",
                Min = 0f,
                Max = 1f,
                Default = 0f,
                IsChoice = true,
                IsInteger = true,
                Options = ["Peak", "RMS"],
                Get = () => _rmsDetector ? 1f : 0f,
                Set = value => _rmsDetector = value >= 0.5f,
            },
            new AudioParameter
            {
                Name = "Lookahead",
                Min = 0f,
                Max = 10f,
                Default = 0f,
                Unit = "ms",
                Get = () => _lookaheadMs,
                Set = value => _lookaheadMs = Math.Clamp(value, 0f, 10f),
            },
            new AudioParameter
            {
                Name = "Sidechain HPF",
                Min = 20f,
                Max = 500f,
                Default = 90f,
                Unit = "Hz",
                Logarithmic = true,
                Get = () => _sidechainHpfHz,
                Set = value => _sidechainHpfHz = Math.Clamp(value, 20f, 500f),
            },
            new AudioParameter
            {
                Name = "Mix",
                Min = 0f,
                Max = 1f,
                Default = 1f,
                Get = () => _mix,
                Set = value => _mix = Math.Clamp(value, 0f, 1f),
            },
        ];
    }

    public string TypeId => Id;
    public string DisplayName => "Compressor";

    public IReadOnlyList<AudioParameter> Parameters => _parameters;

    public float GainReductionDb => _gainReductionDb;

    public int LatencySamples => LookaheadSamples;

    private int LookaheadSamples =>
        Math.Clamp((int)MathF.Round(_lookaheadMs * SampleRate / 1000f), 0, MaxLookahead);

    public void Process(Span<float> samples, int frames)
    {
        int lookahead = LookaheadSamples;
        float threshold = _thresholdDb;
        float ratio = Math.Max(1f, _ratio);
        float knee = _kneeDb;
        float makeup = _makeupDb;
        float mix = _mix;
        bool rms = _rmsDetector;

        double attack = TimeCoefficient(_attackMs);
        double release = TimeCoefficient(_releaseMs);
        float rmsCoefficient = (float)(1.0 - Math.Exp(-1.0 / (0.010 * SampleRate)));
        float highPassCoefficient = MathF.Exp(-2f * MathF.PI * _sidechainHpfHz / SampleRate);

        if (!_initialized)
        {
            _gainReductionDb = 0f;
            _initialized = true;
        }

        for (int frame = 0; frame < frames; frame++)
        {
            int index = frame * 2;
            float left = samples[index];
            float right = samples[index + 1];

            _delayLeft[_delayPosition] = left;
            _delayRight[_delayPosition] = right;
            int readPosition = _delayPosition - lookahead;
            if (readPosition < 0)
            {
                readPosition += _delayLeft.Length;
            }

            float delayedLeft = _delayLeft[readPosition];
            float delayedRight = _delayRight[readPosition];

            float detector = (left + right) * 0.5f;
            float highPassed = detector - _highPassInput + highPassCoefficient * _highPassOutput;
            _highPassInput = detector;
            _highPassOutput = highPassed;
            float level = MathF.Abs(highPassed);
            if (rms)
            {
                _rmsPower += (level * level - _rmsPower) * rmsCoefficient;
                level = MathF.Sqrt(MathF.Max(0f, _rmsPower));
            }

            float levelDb = level > 1e-7f ? 20f * MathF.Log10(level) : -140f;
            float over = levelDb - threshold;
            float targetReduction;
            if (over <= -knee * 0.5f)
            {
                targetReduction = 0f;
            }
            else if (over >= knee * 0.5f || knee <= 0.0001f)
            {
                targetReduction = over * (1f - 1f / ratio);
            }
            else
            {
                float kneePosition = over + knee * 0.5f;
                targetReduction = (1f - 1f / ratio) * (kneePosition * kneePosition) / (2f * knee);
            }

            targetReduction = MathF.Max(0f, targetReduction);
            double coefficient = targetReduction > _gainReductionDb ? attack : release;
            _gainReductionDb = (float)(_gainReductionDb +
                (targetReduction - _gainReductionDb) * coefficient);

            float gain = MathF.Pow(10f, (_gainReductionDb + makeup) / -20f);
            float wetLeft = delayedLeft * gain;
            float wetRight = delayedRight * gain;
            float dry = 1f - mix;
            samples[index] = delayedLeft * dry + wetLeft * mix;
            samples[index + 1] = delayedRight * dry + wetRight * mix;

            _delayPosition++;
            if (_delayPosition >= _delayLeft.Length)
            {
                _delayPosition = 0;
            }
        }
    }

    public void Reset()
    {
        Array.Clear(_delayLeft);
        Array.Clear(_delayRight);
        _delayPosition = 0;
        _highPassInput = 0f;
        _highPassOutput = 0f;
        _rmsPower = 0f;
        _gainReductionDb = 0f;
        _initialized = true;
    }

    private static double TimeCoefficient(float milliseconds)
    {
        double samples = Math.Max(1.0, milliseconds * SampleRate / 1000.0);
        return 1.0 - Math.Exp(-1.0 / samples);
    }
}
