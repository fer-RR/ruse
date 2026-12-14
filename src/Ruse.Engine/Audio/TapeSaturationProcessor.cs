using NAudio.Dsp;

namespace Ruse.App.Audio;

public sealed class TapeSaturationProcessor : IAudioProcessor, IParameterizedProcessor
{
    public const string Id = "tape-saturation";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private const int OversampleFactor = 2;
    private const int MaxChannels = 2;

    // Dry and wet run through matching oversamplers so a partial Mix keeps
    // their group delay and phase aligned.
    private const int OversamplerLatencySamples = 2;
    private const int WowBaseDelay = 48;
    private const int WowModDepth = 48;
    private const int WowBufferLength = WowBaseDelay + WowModDepth + 4;

    private readonly AudioParameter[] _parameters;
    private readonly Oversampler[] _oversamplers = new Oversampler[MaxChannels];
    private readonly Oversampler[] _dryOversamplers = new Oversampler[MaxChannels];
    private readonly float[] _lowPass = new float[MaxChannels];
    private readonly float[] _headBump = new float[MaxChannels];
    private readonly float[] _dcInput = new float[MaxChannels];
    private readonly float[] _dcOutput = new float[MaxChannels];
    private readonly float[] _compressorEnvelope = new float[MaxChannels];
    private readonly float[] _compressorGain = { 1f, 1f };
    private readonly float[,] _wowBuffer = new float[MaxChannels, WowBufferLength];
    private int _wowWrite;
    private double _wowPhaseSlow;
    private double _wowPhaseFast;

    private volatile float _driveDb = 6f;
    private volatile float _bias = 0.2f;
    private volatile float _tone = 70f;
    private volatile float _outputDb;
    private volatile float _mix = 1f;
    private volatile float _wowFlutter;
    private volatile float _headBumpAmount;
    private volatile float _compression;

    private float _currentDrive = 1.9952624f;
    private float _currentBias = 0.2f;
    private float _currentOutput = 1f;
    private float _currentMix = 1f;
    private float _currentTone = 70f;
    private float _currentWowFlutter;
    private float _currentHeadBump;
    private float _currentCompression;
    private bool _primed;

    public TapeSaturationProcessor()
    {
        for (int channel = 0; channel < MaxChannels; channel++)
        {
            _oversamplers[channel] = new Oversampler(OversampleFactor, SampleRate);
            _dryOversamplers[channel] = new Oversampler(OversampleFactor, SampleRate);
        }

        _parameters =
        [
            Parameter("Drive", 0f, 36f, 6f, "dB", () => _driveDb, v => _driveDb = Math.Clamp(v, 0f, 36f)),
            Parameter("Bias", 0f, 1f, 0.2f, "", () => _bias, v => _bias = Math.Clamp(v, 0f, 1f)),
            Parameter("Tone", 0f, 100f, 70f, "%", () => _tone, v => _tone = Math.Clamp(v, 0f, 100f)),
            Parameter("Wow/flutter", 0f, 100f, 0f, "%", () => _wowFlutter, v =>
                _wowFlutter = float.IsFinite(v) ? Math.Clamp(v, 0f, 100f) : 0f),
            Parameter("Head bump", 0f, 100f, 0f, "%", () => _headBumpAmount, v => _headBumpAmount = Math.Clamp(v, 0f, 100f)),
            Parameter("Compression", 0f, 100f, 0f, "%", () => _compression, v => _compression = Math.Clamp(v, 0f, 100f)),
            Parameter("Output", -24f, 12f, 0f, "dB", () => _outputDb, v => _outputDb = Math.Clamp(v, -24f, 12f)),
            Parameter("Mix", 0f, 1f, 1f, "", () => _mix, v => _mix = Math.Clamp(v, 0f, 1f)),
        ];
    }

    public string TypeId => Id;
    public string DisplayName => "Tape saturation";
    public IReadOnlyList<AudioParameter> Parameters => _parameters;
    public int LatencySamples => WowBaseDelay + OversamplerLatencySamples;

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0 || samples.Length == 0)
        {
            return;
        }

        int channels = Math.Clamp(samples.Length / frames, 1, MaxChannels);
        float targetDrive = MathF.Pow(10f, _driveDb / 20f);
        float targetOutput = MathF.Pow(10f, _outputDb / 20f);
        float targetWowFlutter = float.IsFinite(_wowFlutter)
            ? Math.Clamp(_wowFlutter, 0f, 100f)
            : 0f;
        if (!_primed)
        {
            _currentDrive = targetDrive;
            _currentOutput = targetOutput;
            _currentBias = _bias;
            _currentMix = _mix;
            _currentTone = _tone;
            _currentWowFlutter = targetWowFlutter;
            _currentHeadBump = _headBumpAmount;
            _currentCompression = _compression;
            _primed = true;
        }

        float toneSmoothing = 1f - MathF.Exp(-frames / (0.02f * SampleRate));
        _currentTone = ParameterSmoothing.Approach(_currentTone, _tone, toneSmoothing);
        float cutoff = 4000f * MathF.Pow(5f, _currentTone / 100f);
        float lowPassCoefficient = 1f - MathF.Exp(-2f * MathF.PI * cutoff / SampleRate);
        float headBumpCoefficient = 1f - MathF.Exp(-2f * MathF.PI * 80f / SampleRate);
        float dcCoefficient = MathF.Exp(-2f * MathF.PI * 5f / SampleRate);
        float compressorAttack = 1f - MathF.Exp(-1f / (0.002f * SampleRate));
        float compressorRelease = 1f - MathF.Exp(-1f / (0.08f * SampleRate));
        Span<float> oversampled = stackalloc float[OversampleFactor];
        for (int frame = 0; frame < frames; frame++)
        {
            _currentDrive = ParameterSmoothing.Approach(_currentDrive, targetDrive, ParameterSmoothing.FastAlpha);
            _currentBias = ParameterSmoothing.Approach(_currentBias, _bias, ParameterSmoothing.SlowAlpha);
            _currentOutput = ParameterSmoothing.Approach(_currentOutput, targetOutput, ParameterSmoothing.FastAlpha);
            _currentMix = ParameterSmoothing.Approach(_currentMix, _mix, ParameterSmoothing.FastAlpha);
            _currentWowFlutter = ParameterSmoothing.Approach(
                _currentWowFlutter, targetWowFlutter, ParameterSmoothing.FastAlpha);
            _currentHeadBump = ParameterSmoothing.Approach(
                _currentHeadBump, _headBumpAmount, ParameterSmoothing.FastAlpha);
            _currentCompression = ParameterSmoothing.Approach(
                _currentCompression, _compression, ParameterSmoothing.FastAlpha);
            float biasOffset = MathF.Tanh(_currentBias);
            int index = frame * channels;

            float wowDepth = _currentWowFlutter / 100f * WowModDepth;
            float wowModulation = (0.5f + (0.5f * MathF.Sin((float)(_wowPhaseSlow + _wowPhaseFast)))) * wowDepth;
            float wowDelay = WowBaseDelay + wowModulation;

            for (int channel = 0; channel < channels; channel++)
            {
                int i = index + channel;
                _wowBuffer[channel, _wowWrite] = samples[i];
                float wow = ReadWow(channel, wowDelay);
                var dryOversampler = _dryOversamplers[channel];
                dryOversampler.Upsample(wow, oversampled);
                float alignedDry = dryOversampler.Downsample(oversampled);
                var oversampler = _oversamplers[channel];
                oversampler.Upsample((wow * _currentDrive) + _currentBias, oversampled);
                for (int s = 0; s < OversampleFactor; s++)
                {
                    oversampled[s] = MathF.Tanh(oversampled[s]);
                }

                float wet = oversampler.Downsample(oversampled) - biasOffset;
                _lowPass[channel] += (wet - _lowPass[channel]) * lowPassCoefficient;
                wet = _lowPass[channel];

                float level = MathF.Abs(wet);
                float envelope = _compressorEnvelope[channel];
                _compressorEnvelope[channel] = envelope +
                    ((level - envelope) * (level > envelope ? compressorAttack : compressorRelease));
                float over = _compressorEnvelope[channel] / 0.25f;
                float targetGain = over > 1f
                    ? 1f / MathF.Sqrt(over)
                    : 1f;
                float compressionAmount = _currentCompression / 100f;
                float compressed = 1f + ((targetGain - 1f) * compressionAmount);
                _compressorGain[channel] += (compressed - _compressorGain[channel]) * ParameterSmoothing.FastAlpha;
                wet *= _compressorGain[channel];

                _headBump[channel] += (wet - _headBump[channel]) * headBumpCoefficient;
                wet += _headBump[channel] * (_currentHeadBump / 100f * 1.2f);

                // Bias and the asymmetric tanh leave a small signal-dependent DC
                // offset; block it before the wet/dry mix so it cannot sum.
                float dc = wet - _dcInput[channel] + (dcCoefficient * _dcOutput[channel]);
                _dcInput[channel] = wet;
                _dcOutput[channel] = dc;
                wet = dc * _currentOutput;
                samples[i] = alignedDry + ((wet - alignedDry) * _currentMix);
            }

            _wowWrite++;
            if (_wowWrite >= WowBufferLength)
            {
                _wowWrite = 0;
            }

            _wowPhaseSlow += 2.0 * Math.PI * 0.6 / SampleRate;
            _wowPhaseFast += 2.0 * Math.PI * 6.0 / SampleRate;
            if (_wowPhaseSlow >= 2.0 * Math.PI) _wowPhaseSlow -= 2.0 * Math.PI;
            if (_wowPhaseFast >= 2.0 * Math.PI) _wowPhaseFast -= 2.0 * Math.PI;
        }

        DenormalMath.Flush(_lowPass);
        DenormalMath.Flush(_headBump);
        DenormalMath.Flush(_dcOutput);
        DenormalMath.Flush(_compressorEnvelope);
    }

    public void Reset()
    {
        _primed = false;
        Array.Clear(_lowPass);
        Array.Clear(_headBump);
        Array.Clear(_dcInput);
        Array.Clear(_dcOutput);
        Array.Clear(_compressorEnvelope);
        Array.Clear(_wowBuffer);
        _compressorGain[0] = 1f;
        _compressorGain[1] = 1f;
        _wowWrite = 0;
        _wowPhaseSlow = 0.0;
        _wowPhaseFast = 0.0;
        for (int channel = 0; channel < MaxChannels; channel++)
        {
            _oversamplers[channel].Reset();
            _dryOversamplers[channel].Reset();
        }
    }

    private float ReadWow(int channel, float delayFrames)
    {
        // Defensive: a non-finite or out-of-range modulation value must never
        // turn into an out-of-bounds read. Normalize the index instead of
        // trusting the caller's delay.
        if (!float.IsFinite(delayFrames))
        {
            delayFrames = 0f;
        }

        delayFrames = Math.Clamp(delayFrames, 0f, WowBufferLength - 2);
        float read = _wowWrite - delayFrames;
        read %= WowBufferLength;
        if (read < 0f)
        {
            read += WowBufferLength;
        }

        int first = (int)read;
        if (first < 0)
        {
            first = 0;
        }
        else if (first >= WowBufferLength)
        {
            first = WowBufferLength - 1;
        }

        int second = first + 1;
        if (second >= WowBufferLength) second = 0;
        float fraction = read - first;
        return _wowBuffer[channel, first] +
            ((_wowBuffer[channel, second] - _wowBuffer[channel, first]) * fraction);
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
}
