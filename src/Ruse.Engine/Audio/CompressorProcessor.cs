namespace Ruse.App.Audio;

/// <summary>
/// Stereo-linked feed-forward compressor with soft knee, peak/RMS detection,
/// a sidechain high-pass filter and look-ahead gain smoothing. It replaces the
/// simpler NAudio compressor while keeping its parameter names for presets.
/// </summary>
public sealed class CompressorProcessor : IAudioProcessor, IParameterizedProcessor
{
    public const string Id = "compressor";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private readonly int _maxLookaheadFrames;
    private readonly int _delayLength;
    private readonly float[] _delayLeft;
    private readonly float[] _delayRight;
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
    private float _highPassInputLeft;
    private float _highPassOutputLeft;
    private float _highPassInputRight;
    private float _highPassOutputRight;
    private float _rmsPower;
    private volatile float _gainReductionDb;
    private float _currentThresholdDb = -18f;
    private float _currentRatio = 4f;
    private float _currentKneeDb = 6f;
    private float _currentMakeupDb;
    private float _currentMix = 1f;
    private int _activeLookaheadFrames;
    private int _previousLookaheadFrames;
    private int _lookaheadFadeRemaining;
    private float _currentHighPassCoefficient;
    private float _currentRmsBlend;
    private bool _initialized;

    public CompressorProcessor()
    {
        _maxLookaheadFrames = Math.Max(1, (int)MathF.Round(SampleRate * 0.010f));
        _delayLength = _maxLookaheadFrames + 4;
        _delayLeft = new float[_delayLength];
        _delayRight = new float[_delayLength];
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
        Math.Clamp((int)MathF.Round(_lookaheadMs * SampleRate / 1000f), 0, _maxLookaheadFrames);

    public void Process(Span<float> samples, int frames)
    {
        float targetThreshold = _thresholdDb;
        float targetRatio = Math.Max(1f, _ratio);
        float targetKnee = _kneeDb;
        float targetMakeup = _makeupDb;
        float targetMix = _mix;
        float targetHighPassHz = _sidechainHpfHz;
        float targetRms = _rmsDetector ? 1f : 0f;
        int targetLookaheadFrames = LookaheadSamples;
        float targetHighPassCoefficient =
            MathF.Exp(-2f * MathF.PI * targetHighPassHz / SampleRate);

        double attack = TimeCoefficient(_attackMs);
        double release = TimeCoefficient(_releaseMs);
        float rmsCoefficient = (float)(1.0 - Math.Exp(-1.0 / (0.010 * SampleRate)));

        if (!_initialized)
        {
            _currentThresholdDb = targetThreshold;
            _currentRatio = targetRatio;
            _currentKneeDb = targetKnee;
            _currentMakeupDb = targetMakeup;
            _currentMix = targetMix;
            _activeLookaheadFrames = targetLookaheadFrames;
            _previousLookaheadFrames = targetLookaheadFrames;
            _lookaheadFadeRemaining = 0;
            _currentHighPassCoefficient = targetHighPassCoefficient;
            _currentRmsBlend = targetRms;
            _gainReductionDb = 0f;
            _initialized = true;
        }
        else if (targetLookaheadFrames != _activeLookaheadFrames)
        {
            // Crossfade between delay taps so the reported latency changes
            // without a read-position click.
            _previousLookaheadFrames = _activeLookaheadFrames;
            _activeLookaheadFrames = targetLookaheadFrames;
            _lookaheadFadeRemaining = 64;
        }

        for (int frame = 0; frame < frames; frame++)
        {
            _currentThresholdDb = ParameterSmoothing.Approach(
                _currentThresholdDb, targetThreshold, ParameterSmoothing.FastAlpha);
            _currentRatio = ParameterSmoothing.Approach(
                _currentRatio, targetRatio, ParameterSmoothing.FastAlpha);
            _currentKneeDb = ParameterSmoothing.Approach(
                _currentKneeDb, targetKnee, ParameterSmoothing.FastAlpha);
            _currentMakeupDb = ParameterSmoothing.Approach(
                _currentMakeupDb, targetMakeup, ParameterSmoothing.FastAlpha);
            _currentMix = ParameterSmoothing.Approach(
                _currentMix, targetMix, ParameterSmoothing.FastAlpha);
            _currentHighPassCoefficient = ParameterSmoothing.Approach(
                _currentHighPassCoefficient, targetHighPassCoefficient, ParameterSmoothing.FastAlpha);
            _currentRmsBlend = ParameterSmoothing.Approach(
                _currentRmsBlend, targetRms, ParameterSmoothing.FastAlpha);

            int index = frame * 2;
            float left = samples[index];
            float right = samples[index + 1];

            _delayLeft[_delayPosition] = left;
            _delayRight[_delayPosition] = right;

            double read = _delayPosition - _activeLookaheadFrames;
            while (read < 0.0)
            {
                read += _delayLength;
            }

            int first = (int)read;
            float fraction = (float)(read - first);
            int second = first + 1;
            if (second >= _delayLength) second -= _delayLength;
            float delayedLeft = _delayLeft[first] +
                ((_delayLeft[second] - _delayLeft[first]) * fraction);
            float delayedRight = _delayRight[first] +
                ((_delayRight[second] - _delayRight[first]) * fraction);

            if (_lookaheadFadeRemaining > 0)
            {
                double previousRead = _delayPosition - _previousLookaheadFrames;
                while (previousRead < 0.0)
                {
                    previousRead += _delayLength;
                }

                int previousFirst = (int)previousRead;
                float previousFraction = (float)(previousRead - previousFirst);
                int previousSecond = previousFirst + 1;
                if (previousSecond >= _delayLength) previousSecond -= _delayLength;
                float previousLeft = _delayLeft[previousFirst] +
                    ((_delayLeft[previousSecond] - _delayLeft[previousFirst]) * previousFraction);
                float previousRight = _delayRight[previousFirst] +
                    ((_delayRight[previousSecond] - _delayRight[previousFirst]) * previousFraction);
                float fade = 1f - (_lookaheadFadeRemaining / 64f);
                delayedLeft = previousLeft + ((delayedLeft - previousLeft) * fade);
                delayedRight = previousRight + ((delayedRight - previousRight) * fade);
                _lookaheadFadeRemaining--;
                if (_lookaheadFadeRemaining == 0)
                {
                    _previousLookaheadFrames = _activeLookaheadFrames;
                }
            }

            // Detect each channel separately after the sidechain high-pass.
            // Summing to mono first would cancel out-of-phase stereo and let
            // loud material through uncompressed.
            float highPassLeft = left - _highPassInputLeft +
                (_currentHighPassCoefficient * _highPassOutputLeft);
            _highPassInputLeft = left;
            _highPassOutputLeft = highPassLeft;
            float highPassRight = right - _highPassInputRight +
                (_currentHighPassCoefficient * _highPassOutputRight);
            _highPassInputRight = right;
            _highPassOutputRight = highPassRight;

            float peakLevel = MathF.Max(MathF.Abs(highPassLeft), MathF.Abs(highPassRight));
            _rmsPower += ((peakLevel * peakLevel) - _rmsPower) * rmsCoefficient;
            float rmsLevel = MathF.Sqrt(MathF.Max(0f, _rmsPower));
            float level = peakLevel + ((rmsLevel - peakLevel) * _currentRmsBlend);

            float levelDb = level > 1e-7f ? 20f * MathF.Log10(level) : -140f;
            float over = levelDb - _currentThresholdDb;
            float knee = _currentKneeDb;
            float targetReduction;
            if (over <= -knee * 0.5f)
            {
                targetReduction = 0f;
            }
            else if (over >= knee * 0.5f || knee <= 0.0001f)
            {
                targetReduction = over * (1f - (1f / _currentRatio));
            }
            else
            {
                float kneePosition = over + (knee * 0.5f);
                targetReduction = (1f - (1f / _currentRatio)) *
                    (kneePosition * kneePosition) / (2f * knee);
            }

            targetReduction = MathF.Max(0f, targetReduction);
            double coefficient = targetReduction > _gainReductionDb ? attack : release;
            _gainReductionDb = (float)(_gainReductionDb +
                ((targetReduction - _gainReductionDb) * coefficient));

            float gain = MathF.Pow(10f,
                (_currentMakeupDb - _gainReductionDb) / 20f);
            float wetLeft = delayedLeft * gain;
            float wetRight = delayedRight * gain;
            float dry = 1f - _currentMix;
            samples[index] = (delayedLeft * dry) + (wetLeft * _currentMix);
            samples[index + 1] = (delayedRight * dry) + (wetRight * _currentMix);

            _delayPosition++;
            if (_delayPosition >= _delayLength)
            {
                _delayPosition = 0;
            }
        }

        _rmsPower = DenormalMath.Flush(_rmsPower);
        _highPassOutputLeft = DenormalMath.Flush(_highPassOutputLeft);
        _highPassOutputRight = DenormalMath.Flush(_highPassOutputRight);
    }

    public void Reset()
    {
        Array.Clear(_delayLeft);
        Array.Clear(_delayRight);
        _delayPosition = 0;
        _highPassInputLeft = 0f;
        _highPassOutputLeft = 0f;
        _highPassInputRight = 0f;
        _highPassOutputRight = 0f;
        _rmsPower = 0f;
        _gainReductionDb = 0f;
        _initialized = false;
        _currentThresholdDb = _thresholdDb;
        _currentRatio = Math.Max(1f, _ratio);
        _currentKneeDb = _kneeDb;
        _currentMakeupDb = _makeupDb;
        _currentMix = _mix;
        _activeLookaheadFrames = LookaheadSamples;
        _previousLookaheadFrames = _activeLookaheadFrames;
        _lookaheadFadeRemaining = 0;
        _currentHighPassCoefficient =
            MathF.Exp(-2f * MathF.PI * _sidechainHpfHz / SampleRate);
        _currentRmsBlend = _rmsDetector ? 1f : 0f;
    }

    private static double TimeCoefficient(float milliseconds)
    {
        double samples = Math.Max(1.0, milliseconds * SampleRate / 1000.0);
        return 1.0 - Math.Exp(-1.0 / samples);
    }
}
