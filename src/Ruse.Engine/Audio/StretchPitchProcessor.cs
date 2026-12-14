using Signalsmith;

namespace Ruse.App.Audio;

/// <summary>
/// High-quality pitch shifting via Signalsmith Stretch (MIT). The processor
/// uses a 2048-sample STFT block and reports the library's combined
/// input/output latency. The old phase-vocoder effect remains available for
/// lower-latency work.
/// </summary>
public sealed class StretchPitchProcessor : IAudioProcessor, IParameterizedProcessor, IDisposable
{
    public const string Id = "pitch-shift-stretch";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private const int Channels = 2;
    private const int BlockSamples = 2048;
    private const int IntervalSamples = 512;
    private const int MaxFrames = 8192;
    private static float TonalityLimit => 8000f / SampleRate;

    private readonly Stretch _stretch;
    private readonly float[] _wet = new float[MaxFrames * Channels];
    private readonly float[] _dryLeft;
    private readonly float[] _dryRight;
    private readonly AudioParameter[] _parameters;
    private readonly int _latency;

    private volatile float _pitch;
    private volatile float _formant;
    private volatile float _mix = 1f;

    private float _appliedPitch = float.NaN;
    private float _appliedFormant = float.NaN;
    private int _dryPosition;
    private int _disposed;

    public StretchPitchProcessor()
    {
        _stretch = new Stretch();
        // PresetDefault is what records the channel count for the native
        // interleaved-buffer view. Configure then replaces the block sizes.
        _stretch.PresetDefault(Channels, SampleRate, splitComputation: false);
        _stretch.Configure(Channels, BlockSamples, IntervalSamples, splitComputation: false);
        _stretch.SetTransposeSemitones(0f, TonalityLimit);
        _stretch.SetFormantSemitones(0f, compensatePitch: true);
        _stretch.Reset();

        _latency = Math.Max(0, _stretch.InputLatency() + _stretch.OutputLatency());
        _dryLeft = new float[_latency + 2];
        _dryRight = new float[_latency + 2];

        _parameters =
        [
            new AudioParameter
            {
                Name = "Pitch",
                Min = -24f,
                Max = 24f,
                Default = 0f,
                Unit = "st",
                Get = () => _pitch,
                Set = value => _pitch = Math.Clamp(value, -24f, 24f),
            },
            new AudioParameter
            {
                Name = "Formant",
                Min = -12f,
                Max = 12f,
                Default = 0f,
                Unit = "st",
                Get = () => _formant,
                Set = value => _formant = Math.Clamp(value, -12f, 12f),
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
    public string DisplayName => "Pitch shift (Stretch)";

    public IReadOnlyList<AudioParameter> Parameters => _parameters;

    public int LatencySamples => _latency;

    public void Process(Span<float> samples, int frames)
    {
        if (Volatile.Read(ref _disposed) != 0 || frames <= 0)
        {
            return;
        }

        while (frames > 0)
        {
            int chunk = Math.Min(MaxFrames, frames);
            ProcessChunk(samples[..(chunk * Channels)], chunk);
            samples = samples[(chunk * Channels)..];
            frames -= chunk;
        }
    }

    private void ProcessChunk(Span<float> samples, int frames)
    {
        float pitch = _pitch;
        float formant = _formant;
        if (pitch != _appliedPitch)
        {
            _stretch.SetTransposeSemitones(pitch, TonalityLimit);
            _appliedPitch = pitch;
        }

        if (formant != _appliedFormant)
        {
            _stretch.SetFormantSemitones(formant, compensatePitch: true);
            _appliedFormant = formant;
        }

        var input = samples[..(frames * Channels)];
        var wet = _wet.AsSpan(0, frames * Channels);
        _stretch.Process(input, frames, wet, frames);

        float mix = _mix;
        float dryGain = 1f - mix;
        for (int frame = 0; frame < frames; frame++)
        {
            int index = frame * Channels;
            float left = samples[index];
            float right = samples[index + 1];
            _dryLeft[_dryPosition] = left;
            _dryRight[_dryPosition] = right;

            int readPosition = _dryPosition - _latency;
            if (readPosition < 0)
            {
                readPosition += _dryLeft.Length;
            }

            float dryLeft = _dryLeft[readPosition];
            float dryRight = _dryRight[readPosition];
            samples[index] = dryLeft * dryGain + wet[index] * mix;
            samples[index + 1] = dryRight * dryGain + wet[index + 1] * mix;

            _dryPosition++;
            if (_dryPosition >= _dryLeft.Length)
            {
                _dryPosition = 0;
            }
        }
    }

    public void Reset()
    {
        _stretch.Reset();
        Array.Clear(_dryLeft);
        Array.Clear(_dryRight);
        _dryPosition = 0;
        _appliedPitch = float.NaN;
        _appliedFormant = float.NaN;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stretch.Dispose();
    }
}
