using NAudio.Dsp;

namespace Ruse.App.Audio;

/// <summary>
/// Adds high-frequency harmonics without simply boosting the high end. The
/// signal is high-passed, saturated with 2x oversampling and mixed back over
/// the dry signal.
/// </summary>
public sealed class ExciterProcessor : IAudioProcessor, IParameterizedProcessor
{
    public const string Id = "exciter";

    private const int OversampleFactor = 2;
    private const int MaxChannels = 2;

    // NAudio's zero-stuff/IIR oversampler has a small causal group delay. Dry
    // and wet must share it or the added high band combs against the dry path.
    private const int OversamplerLatencySamples = 2;

    private readonly BiquadProcessor _highPass;
    private readonly AudioParameter[] _parameters;
    private readonly Oversampler[] _oversamplers = new Oversampler[MaxChannels];
    private readonly Oversampler[] _dryOversamplers = new Oversampler[MaxChannels];

    private volatile float _frequency = 4000f;
    private volatile float _driveDb = 12f;
    private volatile float _amount = 0.5f;
    private float _currentDrive = 3.9810717f;
    private float _currentAmount = 0.5f;
    private bool _primed;

    private float[] _scratch = new float[8192];

    public ExciterProcessor()
    {
        for (int channel = 0; channel < MaxChannels; channel++)
        {
            _oversamplers[channel] = new Oversampler(OversampleFactor, AudioEngineConfig.SampleRate);
            _dryOversamplers[channel] = new Oversampler(OversampleFactor, AudioEngineConfig.SampleRate);
        }

        _highPass = new BiquadProcessor(
            BiquadKind.HighPass, "exciter-high-pass", "Exciter high-pass", 4000f, "Frequency", hasQ: true);
        _highPass.Frequency = 4000f;

        _parameters = new[]
        {
            new AudioParameter
            {
                Name = "Frequency",
                Min = 1000f,
                Max = 12000f,
                Default = 4000f,
                Unit = "Hz",
                Logarithmic = true,
                Get = () => _frequency,
                Set = value => _frequency = Math.Clamp(value, 1000f, 12000f),
            },
            new AudioParameter
            {
                Name = "Drive",
                Min = 0f,
                Max = 36f,
                Default = 12f,
                Unit = "dB",
                Get = () => _driveDb,
                Set = value => _driveDb = Math.Clamp(value, 0f, 36f),
            },
            new AudioParameter
            {
                Name = "Amount",
                Min = 0f,
                Max = 1f,
                Default = 0.5f,
                Get = () => _amount,
                Set = value => _amount = Math.Clamp(value, 0f, 1f),
            },
        };
    }

    public string TypeId => Id;
    public string DisplayName => "Exciter";
    public IReadOnlyList<AudioParameter> Parameters => _parameters;
    public int LatencySamples => OversamplerLatencySamples;

    public void Process(Span<float> samples, int frames)
    {
        if (samples.IsEmpty || frames <= 0)
        {
            return;
        }

        if (_scratch.Length < samples.Length)
        {
            _scratch = new float[samples.Length];
        }

        if (!_primed)
        {
            _currentDrive = MathF.Pow(10f, _driveDb / 20f);
            _currentAmount = _amount;
            _primed = true;
        }

        float targetDrive = MathF.Pow(10f, _driveDb / 20f);
        float targetAmount = _amount;

        samples.CopyTo(_scratch);
        _highPass.Frequency = _frequency;
        _highPass.Process(_scratch.AsSpan(0, samples.Length), frames);

        int channels = frames > 0 ? Math.Clamp(samples.Length / frames, 1, MaxChannels) : 1;
        Span<float> oversampled = stackalloc float[OversampleFactor];
        for (int frame = 0; frame < frames; frame++)
        {
            _currentDrive = ParameterSmoothing.Approach(_currentDrive, targetDrive, ParameterSmoothing.FastAlpha);
            _currentAmount = ParameterSmoothing.Approach(_currentAmount, targetAmount, ParameterSmoothing.FastAlpha);
            int index = frame * channels;
            for (int channel = 0; channel < channels; channel++)
            {
                int i = index + channel;
                float dry = samples[i];
                var dryOversampler = _dryOversamplers[channel];
                dryOversampler.Upsample(dry, oversampled);
                float alignedDry = dryOversampler.Downsample(oversampled);
                var oversampler = _oversamplers[channel];
                oversampler.Upsample(_scratch[i] * _currentDrive, oversampled);
                for (int s = 0; s < OversampleFactor; s++)
                {
                    oversampled[s] = MathF.Tanh(oversampled[s]);
                }

                samples[i] = alignedDry +
                    (oversampler.Downsample(oversampled) * _currentAmount);
            }

        }
    }

    public void Reset()
    {
        _primed = false;
        _highPass.Reset();
        for (int channel = 0; channel < MaxChannels; channel++)
        {
            _oversamplers[channel].Reset();
            _dryOversamplers[channel].Reset();
        }
    }
}
