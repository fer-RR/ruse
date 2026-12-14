using NAudio.Effects;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>
/// Pitch shifter built on NAudio's Bernsee phase vocoder, with a selectable
/// FFT size. The Quality control selects a 2048-point FFT (about 43 ms) or
/// 4096 points (about 85 ms).
/// </summary>
public sealed class PitchShiftProcessor : IAudioProcessor, IParameterizedProcessor
{
    public const string Id = "pitch-shift";
    public const string LegacyHqId = "pitch-shift-hq";

    // The NAudio effect allocates its working buffers for the FFT size it was
    // configured with. Changing FftSize on a live instance leaves those buffers
    // stale and the next Process throws, so a quality change swaps in a freshly
    // configured effect instead.
    private PitchShiftEffect _effect;
    private readonly AudioParameter[] _parameters;
    private int _fftSize;
    private int _oversampling;

    public PitchShiftProcessor(string typeId, string displayName, int fftSize)
    {
        TypeId = typeId;
        DisplayName = displayName;
        _fftSize = fftSize;
        _oversampling = 4;
        _effect = CreateEffect(_fftSize, _oversampling);

        _parameters = new[]
        {
            new AudioParameter
            {
                Name = "Pitch",
                Min = -12f,
                Max = 12f,
                Default = 0f,
                Unit = "st",
                Get = () => _effect.PitchSemitones,
                Set = value => _effect.PitchSemitones = Math.Clamp(value, -12f, 12f),
            },
            new AudioParameter
            {
                Name = "Quality",
                Min = 0f,
                Max = 1f,
                Default = 0f,
                IsChoice = true,
                IsInteger = true,
                Options = new[] { "Balanced", "HQ" },
                Get = () => _fftSize <= 2048 ? 0f : 1f,
                Set = value => SetQuality(value < 0.5f ? 2048 : 4096),
            },
            new AudioParameter
            {
                Name = "Oversampling",
                Min = 0f,
                Max = 2f,
                Default = 2f,
                IsChoice = true,
                IsInteger = true,
                Options = new[] { "1x", "2x", "4x" },
                Get = () => _oversampling switch
                {
                    1 => 0f,
                    2 => 1f,
                    _ => 2f,
                },
                Set = value => SetOversampling(value < 0.5f ? 1 : value < 1.5f ? 2 : 4),
            },
            new AudioParameter
            {
                Name = "Mix",
                Min = 0f,
                Max = 1f,
                Default = 1f,
                Get = () => _effect.Mix,
                Set = value => _effect.Mix = Math.Clamp(value, 0f, 1f),
            },
        };
    }

    public string TypeId { get; }
    public string DisplayName { get; }
    public IReadOnlyList<AudioParameter> Parameters => _parameters;
    public int LatencySamples => _effect.LatencySamples;

    public void Process(Span<float> samples, int frames) => _effect.Process(samples);

    public void Reset() => _effect.Reset();

    private static PitchShiftEffect CreateEffect(int fftSize, int oversampling)
    {
        var effect = new PitchShiftEffect
        {
            FftSize = fftSize,
            Oversampling = oversampling,
        };
        effect.Configure(WaveFormat.CreateIeeeFloatWaveFormat(AudioEngineConfig.SampleRate, 2));
        return effect;
    }

    private void SetQuality(int fftSize)
    {
        if (fftSize == _fftSize)
        {
            return;
        }

        _fftSize = fftSize;
        SwapEffect();
    }

    private void SetOversampling(int oversampling)
    {
        if (oversampling == _oversampling)
        {
            return;
        }

        _oversampling = oversampling;
        SwapEffect();
    }

    private void SwapEffect()
    {
        var previous = _effect;
        var pitch = previous.PitchSemitones;
        var mix = previous.Mix;
        var next = CreateEffect(_fftSize, _oversampling);
        next.PitchSemitones = pitch;
        next.Mix = mix;

        // Reference assignment is atomic. The render thread may finish its
        // current block on the old instance; it is left to the GC rather than
        // disposed while it could still be in use.
        _effect = next;
    }
}
