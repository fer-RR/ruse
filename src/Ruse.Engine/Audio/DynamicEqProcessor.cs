namespace Ruse.App.Audio;

public sealed class DynamicEqProcessor : IAudioProcessor, IParameterizedProcessor, ISidechainProcessor
{
    public const string Id = "dynamic-eq";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private const int Bands = 3;

    private static readonly float[] DefaultFrequencies = { 120f, 1000f, 8000f };
    private static readonly float[] DefaultQ = { 1f, 1f, 1f };
    private static readonly string[] DetectorNames = { "Band", "Sidechain" };
    private static readonly string[] DirectionNames = { "Cut", "Boost" };

    private readonly AudioParameter[] _parameters;
    private readonly BiquadProcessor[] _filters = new BiquadProcessor[Bands];
    private readonly BiquadProcessor[] _detectors = new BiquadProcessor[Bands];
    private readonly AudioParameter[] _filterQ = new AudioParameter[Bands];
    private readonly AudioParameter[] _detectorQ = new AudioParameter[Bands];
    private readonly float[] _frequency = new float[Bands];
    private readonly float[] _q = new float[Bands];
    private readonly float[] _threshold = new float[Bands];
    private readonly float[] _ratio = new float[Bands];
    private readonly float[] _attackMs = new float[Bands];
    private readonly float[] _releaseMs = new float[Bands];
    private readonly float[] _range = new float[Bands];
    private readonly float[] _direction = new float[Bands];
    private readonly float[] _currentFrequency = new float[Bands];
    private readonly float[] _currentQ = new float[Bands];
    private readonly float[] _currentThreshold = new float[Bands];
    private readonly float[] _currentRatio = new float[Bands];
    private readonly float[] _currentAttackMs = new float[Bands];
    private readonly float[] _currentReleaseMs = new float[Bands];
    private readonly float[] _currentRange = new float[Bands];
    private readonly float[] _currentDirection = new float[Bands];
    private readonly float[] _reduction = new float[Bands];
    private readonly float[] _envelope = new float[Bands];
    private float[] _dry = new float[8192];
    private float[] _detectorScratch = new float[8192];
    private float[] _sidechainLevel = new float[8192];
    private volatile float _detectorMode;
    private int _sidechainFrames;
    private bool _primed;

    public DynamicEqProcessor()
    {
        var parameters = new List<AudioParameter>
        {
            Choice("Detector", DetectorNames, () => _detectorMode,
                value => _detectorMode = Math.Clamp(MathF.Round(value), 0f, DetectorNames.Length - 1)),
        };

        for (int band = 0; band < Bands; band++)
        {
            int index = band;
            string prefix = band == 0 ? "Low" : band == 1 ? "Mid" : "High";
            _frequency[index] = DefaultFrequencies[index];
            _q[index] = DefaultQ[index];
            _threshold[index] = -20f;
            _ratio[index] = 4f;
            _attackMs[index] = 10f;
            _releaseMs[index] = 100f;
            _range[index] = 12f;

            _filters[index] = new BiquadProcessor(
                BiquadKind.Peak, $"dynamic-eq-{index}", prefix, _frequency[index],
                "Frequency", hasGain: true, hasQ: true, defaultQ: _q[index]);
            _detectors[index] = new BiquadProcessor(
                BiquadKind.BandPass, $"dynamic-eq-det-{index}", prefix, _frequency[index],
                "Frequency", hasQ: true, defaultQ: _q[index]);

            _filterQ[index] = _filters[index].Parameters.First(parameter => parameter.Name == "Q");
            _detectorQ[index] = _detectors[index].Parameters.First(parameter => parameter.Name == "Q");

            parameters.Add(Parameter($"{prefix} Frequency", 20f, 20000f, _frequency[index], "Hz", true,
                () => _frequency[index], v => _frequency[index] = Math.Clamp(v, 20f, 20000f)));
            parameters.Add(Parameter($"{prefix} Q", 0.1f, 10f, _q[index], "", false,
                () => _q[index], v => _q[index] = Math.Clamp(v, 0.1f, 10f)));
            parameters.Add(Parameter($"{prefix} Threshold", -60f, 0f, _threshold[index], "dB", false,
                () => _threshold[index], v => _threshold[index] = Math.Clamp(v, -60f, 0f)));
            parameters.Add(Parameter($"{prefix} Ratio", 1f, 20f, _ratio[index], ":1", false,
                () => _ratio[index], v => _ratio[index] = Math.Clamp(v, 1f, 20f)));
            parameters.Add(Parameter($"{prefix} Attack", 0.1f, 200f, _attackMs[index], "ms", true,
                () => _attackMs[index], v => _attackMs[index] = Math.Clamp(v, 0.1f, 200f)));
            parameters.Add(Parameter($"{prefix} Release", 5f, 1000f, _releaseMs[index], "ms", true,
                () => _releaseMs[index], v => _releaseMs[index] = Math.Clamp(v, 5f, 1000f)));
            parameters.Add(Parameter($"{prefix} Range", 0f, 24f, _range[index], "dB", false,
                () => _range[index], v => _range[index] = Math.Clamp(v, 0f, 24f)));
            parameters.Add(Choice($"{prefix} Direction", DirectionNames, () => _direction[index],
                value => _direction[index] = Math.Clamp(MathF.Round(value), 0f, DirectionNames.Length - 1)));
        }

        _parameters = parameters.ToArray();
    }

    public string TypeId => Id;
    public string DisplayName => "Dynamic EQ";
    public IReadOnlyList<AudioParameter> Parameters => _parameters;
    public int LatencySamples => 0;

    public void SetSidechain(ReadOnlySpan<float> samples, int frames)
    {
        if (frames <= 0 || samples.Length == 0)
        {
            _sidechainFrames = 0;
            return;
        }

        if (_sidechainLevel.Length < frames)
        {
            _sidechainLevel = new float[frames];
        }

        int channels = Math.Max(1, samples.Length / frames);
        for (int frame = 0; frame < frames; frame++)
        {
            int index = frame * channels;
            float level = MathF.Abs(samples[index]);
            if (channels > 1)
            {
                level = MathF.Max(level, MathF.Abs(samples[index + 1]));
            }

            _sidechainLevel[frame] = level;
        }

        _sidechainFrames = frames;
    }

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0 || samples.Length == 0)
        {
            return;
        }

        if (_dry.Length < samples.Length)
        {
            _dry = new float[samples.Length];
        }

        if (_detectorScratch.Length < samples.Length)
        {
            _detectorScratch = new float[samples.Length];
        }

        if (!_primed)
        {
            for (int band = 0; band < Bands; band++)
            {
                _currentFrequency[band] = _frequency[band];
                _currentQ[band] = _q[band];
                _currentThreshold[band] = _threshold[band];
                _currentRatio[band] = _ratio[band];
                _currentAttackMs[band] = _attackMs[band];
                _currentReleaseMs[band] = _releaseMs[band];
                _currentRange[band] = _range[band];
                _currentDirection[band] = _direction[band];
            }

            _primed = true;
        }

        // Smooth edits over roughly 20 ms so moving a frequency, threshold or
        // range control cannot step the band gain between blocks.
        float smoothing = 1f - MathF.Exp(-frames / (0.02f * SampleRate));
        bool useSidechain = _detectorMode >= 0.5f && _sidechainFrames >= frames;
        int channels = Math.Max(1, samples.Length / frames);
        float envelopeAttack = 1f - MathF.Exp(-1f / (0.002f * SampleRate));
        float envelopeRelease = 1f - MathF.Exp(-1f / (0.04f * SampleRate));

        for (int band = 0; band < Bands; band++)
        {
            _currentFrequency[band] = ParameterSmoothing.Approach(
                _currentFrequency[band], _frequency[band], smoothing);
            _currentQ[band] = ParameterSmoothing.Approach(
                _currentQ[band], _q[band], smoothing);
            _currentThreshold[band] = ParameterSmoothing.Approach(
                _currentThreshold[band], _threshold[band], smoothing);
            _currentRatio[band] = ParameterSmoothing.Approach(
                _currentRatio[band], _ratio[band], smoothing);
            _currentAttackMs[band] = ParameterSmoothing.Approach(
                _currentAttackMs[band], _attackMs[band], smoothing);
            _currentReleaseMs[band] = ParameterSmoothing.Approach(
                _currentReleaseMs[band], _releaseMs[band], smoothing);
            _currentRange[band] = ParameterSmoothing.Approach(
                _currentRange[band], _range[band], smoothing);
            _currentDirection[band] = ParameterSmoothing.Approach(
                _currentDirection[band], _direction[band], smoothing);

            samples.CopyTo(_dry);

            if (!useSidechain)
            {
                samples.CopyTo(_detectorScratch);
                _detectors[band].Frequency = _currentFrequency[band];
                _detectorQ[band].Set(_currentQ[band]);
                _detectors[band].Process(_detectorScratch.AsSpan(0, samples.Length), frames);
            }

            float signedRange = ((_currentDirection[band] * 2f) - 1f) * _currentRange[band];
            _filters[band].Frequency = _currentFrequency[band];
            _filterQ[band].Set(_currentQ[band]);
            _filters[band].GainDb = signedRange;
            _filters[band].Process(samples, frames);

            float attackCoefficient = 1f - MathF.Exp(
                -1f / MathF.Max(1f, _currentAttackMs[band] * SampleRate / 1000f));
            float releaseCoefficient = 1f - MathF.Exp(
                -1f / MathF.Max(1f, _currentReleaseMs[band] * SampleRate / 1000f));
            float inverseRange = _currentRange[band] > 0.001f
                ? 1f / _currentRange[band]
                : 0f;

            for (int frame = 0; frame < frames; frame++)
            {
                int index = frame * channels;
                float detectorValue = useSidechain
                    ? _sidechainLevel[frame]
                    : MathF.Abs(_detectorScratch[index]);
                if (!useSidechain && channels > 1)
                {
                    detectorValue = MathF.Max(
                        detectorValue, MathF.Abs(_detectorScratch[index + 1]));
                }

                float detectorPower = detectorValue * detectorValue;
                float envelope = _envelope[band];
                float envelopeCoefficient = detectorPower > envelope
                    ? envelopeAttack
                    : envelopeRelease;
                envelope += (detectorPower - envelope) * envelopeCoefficient;
                _envelope[band] = envelope;

                float level = MathF.Sqrt(envelope);
                float levelDb = level > 1e-7f
                    ? 20f * MathF.Log10(level)
                    : -140f;
                float over = levelDb - _currentThreshold[band];
                float target = over > 0f
                    ? MathF.Min(_currentRange[band], over * (1f - (1f / _currentRatio[band])))
                    : 0f;
                float coefficient = target > _reduction[band]
                    ? attackCoefficient
                    : releaseCoefficient;
                _reduction[band] += (target - _reduction[band]) * coefficient;

                float amount = Math.Clamp(_reduction[band] * inverseRange, 0f, 1f);
                float dry = _dry[index];
                samples[index] = dry + ((samples[index] - dry) * amount);
                if (channels > 1)
                {
                    float dryRight = _dry[index + 1];
                    samples[index + 1] = dryRight + ((samples[index + 1] - dryRight) * amount);
                }
            }
        }
    }

    public void Reset()
    {
        _primed = false;
        _sidechainFrames = 0;
        Array.Clear(_reduction);
        Array.Clear(_envelope);
        for (int band = 0; band < Bands; band++)
        {
            _filters[band].Reset();
            _detectors[band].Reset();
        }
    }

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
