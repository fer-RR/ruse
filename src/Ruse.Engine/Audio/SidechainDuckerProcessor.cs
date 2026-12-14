namespace Ruse.App.Audio;

/// <summary>
/// Ducks this route while a separate key signal is above the threshold. The key
/// is supplied through <see cref="ISidechainProcessor"/> and never reaches the
/// audible output.
/// </summary>
public sealed class SidechainDuckerProcessor : IAudioProcessor, IParameterizedProcessor, ISidechainProcessor
{
    public const string Id = "sidechain-ducker";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private const double KeyAttackSeconds = 0.005;
    private const double KeyReleaseSeconds = 0.020;

    private volatile float _thresholdDb = -30f;
    private volatile float _duckDb = -12f;
    private volatile float _attackMs = 5f;
    private volatile float _releaseMs = 200f;
    private volatile float _mix = 1f;

    private float _keyLevel;
    private float _gain = 1f;
    private bool _keyUpdated;

    public string TypeId => Id;
    public string DisplayName => "Sidechain ducker";

    public IReadOnlyList<AudioParameter> Parameters { get; }

    public SidechainDuckerProcessor()
    {
        Parameters = new[]
        {
            new AudioParameter
            {
                Name = "Threshold",
                Min = -60f,
                Max = 0f,
                Default = -30f,
                Unit = "dB",
                Get = () => _thresholdDb,
                Set = v => _thresholdDb = Math.Clamp(v, -60f, 0f),
            },
            new AudioParameter
            {
                Name = "Duck",
                Min = -40f,
                Max = 0f,
                Default = -12f,
                Unit = "dB",
                Get = () => _duckDb,
                Set = v => _duckDb = Math.Clamp(v, -40f, 0f),
            },
            new AudioParameter
            {
                Name = "Attack",
                Min = 0.5f,
                Max = 200f,
                Default = 5f,
                Unit = "ms",
                Logarithmic = true,
                Get = () => _attackMs,
                Set = v => _attackMs = Math.Clamp(v, 0.5f, 200f),
            },
            new AudioParameter
            {
                Name = "Release",
                Min = 10f,
                Max = 2000f,
                Default = 200f,
                Unit = "ms",
                Logarithmic = true,
                Get = () => _releaseMs,
                Set = v => _releaseMs = Math.Clamp(v, 10f, 2000f),
            },
            new AudioParameter
            {
                Name = "Mix",
                Min = 0f,
                Max = 100f,
                Default = 100f,
                Unit = "%",
                Get = () => _mix * 100f,
                Set = v => _mix = Math.Clamp(v / 100f, 0f, 1f),
            },
        };
    }

    public void SetSidechain(ReadOnlySpan<float> samples, int frames)
    {
        if (frames <= 0)
        {
            return;
        }

        int count = Math.Min(samples.Length, frames * 2);
        double sum = 0.0;
        for (int i = 0; i < count; i++)
        {
            sum += (double)samples[i] * samples[i];
        }

        float rms = count > 0 && float.IsFinite((float)sum)
            ? MathF.Min(1f, MathF.Sqrt((float)(sum / count)))
            : 0f;
        double seconds = frames / (double)SampleRate;
        double time = rms > _keyLevel ? KeyAttackSeconds : KeyReleaseSeconds;
        double coefficient = 1.0 - Math.Exp(-seconds / time);
        _keyLevel = (float)(_keyLevel + ((rms - _keyLevel) * coefficient));
        _keyUpdated = true;
    }

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0 || samples.Length == 0)
        {
            return;
        }

        float attack = Coefficient(_attackMs);
        float release = Coefficient(_releaseMs);

        // If the key link disappears, release its remembered level so the
        // processor cannot stay ducked forever. Apply the coefficient at block
        // rate: multiplying once per block with a per-sample value made this
        // take tens of seconds.
        if (!_keyUpdated)
        {
            double blockSeconds = frames / (double)SampleRate;
            _keyLevel *= (float)Math.Exp(-blockSeconds / KeyReleaseSeconds);
        }

        _keyUpdated = false;

        float threshold = MathF.Pow(10f, _thresholdDb / 20f);
        float target = _keyLevel >= threshold
            ? MathF.Pow(10f, _duckDb / 20f)
            : 1f;

        float coefficient = target < _gain ? attack : release;
        float mix = _mix;

        int channels = Math.Max(1, samples.Length / frames);
        for (int frame = 0; frame < frames; frame++)
        {
            _gain = target + (_gain - target) * coefficient;
            float applied = 1f + (_gain - 1f) * mix;
            int index = frame * channels;
            samples[index] *= applied;
            if (channels > 1)
            {
                samples[index + 1] *= applied;
            }
        }

        _keyLevel = DenormalMath.Flush(_keyLevel);
        _gain = DenormalMath.Flush(_gain);
    }

    public void Reset()
    {
        _keyLevel = 0f;
        _gain = 1f;
        _keyUpdated = false;
    }

    private static float Coefficient(float milliseconds)
    {
        double seconds = Math.Max(0.0001, milliseconds / 1000.0);
        return MathF.Exp(-1f / (float)(seconds * SampleRate));
    }
}
