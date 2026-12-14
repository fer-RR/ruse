using NAudio.Effects;
using NAudio.Wave;
using Signalsmith;

namespace Ruse.App.Audio;

public sealed class HarmonizerProcessor : IAudioProcessor, IParameterizedProcessor, ISidechainProcessor, IOfflinePitchProcessor, IDisposable
{
    public const string Id = "harmonizer";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private const int MaxDryDelayFrames = 4096;
    private const int StretchBlockSamples = 2048;
    private const int StretchIntervalSamples = 512;
    private static float StretchTonalityLimit => 8000f / SampleRate;

    private static readonly string[] NoteNames =
        ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    private static readonly string[] ScaleNames =
        ["Chromatic", "Major", "Minor", "Pentatonic", "Dorian", "Mixolydian", "Harmonic minor"];

    private static readonly string[] KeySourceNames = ["Input", "Sidechain"];

    private static readonly int[][] Scales =
    [
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11],
        [0, 2, 4, 5, 7, 9, 11],
        [0, 2, 3, 5, 7, 8, 10],
        [0, 2, 4, 7, 9],
        [0, 2, 3, 5, 7, 9, 10],
        [0, 2, 4, 5, 7, 9, 10],
        [0, 2, 3, 5, 7, 8, 11],
    ];

    private PitchShiftEffect _voice1;
    private PitchShiftEffect _voice2;
    private readonly Stretch _stretch1;
    private readonly Stretch _stretch2;
    private readonly int _stretchLatency;
    private readonly PitchAnalysisWorker _pitchWorker;
    private readonly PitchAnalysisWorker _keyPitchWorker;
    private readonly AudioParameter[] _parameters;
    private readonly float[] _dryLeft = new float[MaxDryDelayFrames];
    private readonly float[] _dryRight = new float[MaxDryDelayFrames];
    private float[] _wet1 = new float[8192 * 2];
    private float[] _wet2 = new float[8192 * 2];
    private int _dryWrite;
    private int _disposed;
    private float _currentDry = 100f;
    private float _currentVoice1 = 50f;
    private float _currentVoice2 = 35f;
    private float _currentLevel = 100f;

    private volatile float _key;
    private volatile float _scale = 1f;
    private volatile float _degree1 = 2f;
    private volatile float _degree2 = 4f;
    private volatile float _dry = 100f;
    private volatile float _voice1Level = 50f;
    private volatile float _voice2Level = 35f;
    private volatile float _level = 100f;
    private volatile float _quality;
    private volatile float _formant;
    private volatile float _keySource;

    public HarmonizerProcessor()
    {
        _voice1 = CreateVoice();
        _voice2 = CreateVoice();
        _stretch1 = CreateStretch();
        _stretch2 = CreateStretch();
        _stretchLatency = Math.Max(0, _stretch1.InputLatency() + _stretch1.OutputLatency());
        _pitchWorker = new PitchAnalysisWorker(
            highResolution: false, PitchTrackerMode.Autocorrelation);
        _keyPitchWorker = new PitchAnalysisWorker(
            highResolution: false, PitchTrackerMode.Autocorrelation);

        _parameters =
        [
            Choice("Key", NoteNames, () => _key, v => _key = Math.Clamp(MathF.Round(v), 0f, NoteNames.Length - 1)),
            Choice("Scale", ScaleNames, () => _scale, v => _scale = Math.Clamp(MathF.Round(v), 0f, ScaleNames.Length - 1)),
            Choice("Harmony 1", ["2nd", "3rd", "4th", "5th", "6th", "7th", "Octave"], () => _degree1,
                v => _degree1 = Math.Clamp(MathF.Round(v), 0f, 6f)),
            Choice("Harmony 2", ["2nd", "3rd", "4th", "5th", "6th", "7th", "Octave"], () => _degree2,
                v => _degree2 = Math.Clamp(MathF.Round(v), 0f, 6f)),
            Parameter("Dry", 0f, 100f, 100f, "%", () => _dry, v => _dry = Math.Clamp(v, 0f, 100f)),
            Parameter("Voice 1", 0f, 100f, 50f, "%", () => _voice1Level, v => _voice1Level = Math.Clamp(v, 0f, 100f)),
            Parameter("Voice 2", 0f, 100f, 35f, "%", () => _voice2Level, v => _voice2Level = Math.Clamp(v, 0f, 100f)),
            Parameter("Level", 0f, 200f, 100f, "%", () => _level, v => _level = Math.Clamp(v, 0f, 200f)),
            Choice("Quality", ["Balanced", "HQ", "Low latency", "Formant (Stretch)"], () => _quality, v =>
            {
                _quality = Math.Clamp(MathF.Round(v), 0f, 3f);
                if (_quality < 2.5f)
                {
                    int fftSize = _quality < 0.5f ? 1024 : _quality < 1.5f ? 2048 : 512;
                    SwapVoices(fftSize);
                }
            }),
            Parameter("Formant", -12f, 12f, 0f, "st", () => _formant, v => _formant = Math.Clamp(v, -12f, 12f)),
            Choice("Key source", KeySourceNames, () => _keySource,
                v => _keySource = Math.Clamp(MathF.Round(v), 0f, KeySourceNames.Length - 1)),
        ];
    }

    public string TypeId => Id;
    public string DisplayName => "Harmonizer";
    public IReadOnlyList<AudioParameter> Parameters => _parameters;
    public int LatencySamples => _quality >= 2.5f ? _stretchLatency : _voice1.LatencySamples;

    public void UseOfflinePitchAnalysis()
    {
        _pitchWorker.UseSynchronousAnalysis();
        _keyPitchWorker.UseSynchronousAnalysis();
    }

    public void SetSidechain(ReadOnlySpan<float> samples, int frames)
    {
        if (_keySource < 0.5f || frames <= 0 || samples.Length == 0)
        {
            return;
        }

        _keyPitchWorker.Submit(samples, frames);
    }

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0 || samples.Length == 0)
        {
            return;
        }

        if (_wet1.Length < samples.Length)
        {
            _wet1 = new float[samples.Length];
            _wet2 = new float[samples.Length];
        }

        _pitchWorker.Submit(samples, frames);
        bool voiced = _pitchWorker.TryGetPitch(out float hz, out _);
        float keyHz = 0f;
        bool keyed = _keySource >= 0.5f && _keyPitchWorker.TryGetPitch(out keyHz, out _);
        float shift1 = voiced
            ? keyed
                ? KeyedHarmonyShift(keyHz, hz, (int)MathF.Round(_degree1) + 1)
                : HarmonyShift(hz, (int)MathF.Round(_degree1) + 1)
            : 0f;
        float shift2 = voiced
            ? keyed
                ? KeyedHarmonyShift(keyHz, hz, (int)MathF.Round(_degree2) + 1)
                : HarmonyShift(hz, (int)MathF.Round(_degree2) + 1)
            : 0f;

        bool stretch = _quality >= 2.5f;
        if (stretch)
        {
            _stretch1.SetTransposeSemitones(shift1, StretchTonalityLimit);
            _stretch2.SetTransposeSemitones(shift2, StretchTonalityLimit);
            _stretch1.SetFormantSemitones(_formant, compensatePitch: true);
            _stretch2.SetFormantSemitones(_formant, compensatePitch: true);
            _stretch1.Process(samples, frames, _wet1.AsSpan(0, samples.Length), frames);
            _stretch2.Process(samples, frames, _wet2.AsSpan(0, samples.Length), frames);
        }
        else
        {
            _voice1.PitchSemitones = shift1;
            _voice2.PitchSemitones = shift2;
            _voice1.Mix = 1f;
            _voice2.Mix = 1f;
            samples.CopyTo(_wet1);
            samples.CopyTo(_wet2);
            _voice1.Process(_wet1.AsSpan(0, samples.Length));
            _voice2.Process(_wet2.AsSpan(0, samples.Length));
        }

        float dryTarget = _dry / 100f;
        float voice1Target = voiced ? _voice1Level / 100f : 0f;
        float voice2Target = voiced ? _voice2Level / 100f : 0f;
        float levelTarget = _level / 100f;

        // The voices are delayed by their own latency. Delay the dry signal by
        // the same amount so the harmony is added in time instead of arriving
        // as a slapback echo.
        int channels = Math.Clamp(samples.Length / frames, 1, 2);
        int voiceLatency = stretch ? _stretchLatency : _voice1.LatencySamples;
        int dryDelay = Math.Clamp(voiceLatency, 1, MaxDryDelayFrames - 2);
        for (int frame = 0; frame < frames; frame++)
        {
            _currentDry = ParameterSmoothing.Approach(
                _currentDry, dryTarget, ParameterSmoothing.FastAlpha);
            _currentVoice1 = ParameterSmoothing.Approach(
                _currentVoice1, voice1Target, ParameterSmoothing.FastAlpha);
            _currentVoice2 = ParameterSmoothing.Approach(
                _currentVoice2, voice2Target, ParameterSmoothing.FastAlpha);
            _currentLevel = ParameterSmoothing.Approach(
                _currentLevel, levelTarget, ParameterSmoothing.FastAlpha);
            float dry = _currentDry;
            float voice1 = _currentVoice1;
            float voice2 = _currentVoice2;
            float level = _currentLevel;
            int index = frame * channels;
            float left = samples[index];
            float right = channels > 1 ? samples[index + 1] : left;
            _dryLeft[_dryWrite] = left;
            _dryRight[_dryWrite] = right;

            int read = _dryWrite - dryDelay;
            if (read < 0)
            {
                read += MaxDryDelayFrames;
            }

            float alignedLeft = _dryLeft[read];
            float alignedRight = _dryRight[read];
            _dryWrite++;
            if (_dryWrite >= MaxDryDelayFrames)
            {
                _dryWrite = 0;
            }

            samples[index] = Math.Clamp(
                (alignedLeft * dry + _wet1[index] * voice1 + _wet2[index] * voice2) * level,
                -4f, 4f);
            if (channels > 1)
            {
                samples[index + 1] = Math.Clamp(
                    (alignedRight * dry + _wet1[index + 1] * voice1 + _wet2[index + 1] * voice2) * level,
                    -4f, 4f);
            }
        }
    }

    public void Reset()
    {
        _voice1.Reset();
        _voice2.Reset();
        _stretch1.Reset();
        _stretch2.Reset();
        _pitchWorker.Reset();
        _keyPitchWorker.Reset();
        Array.Clear(_wet1);
        Array.Clear(_wet2);
        Array.Clear(_dryLeft);
        Array.Clear(_dryRight);
        _dryWrite = 0;
        _currentDry = _dry / 100f;
        _currentVoice1 = _voice1Level / 100f;
        _currentVoice2 = _voice2Level / 100f;
        _currentLevel = _level / 100f;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _pitchWorker.Dispose();
        _keyPitchWorker.Dispose();
        _stretch1.Dispose();
        _stretch2.Dispose();
    }

    private static PitchShiftEffect CreateVoice(int fftSize = 1024)
    {
        var voice = new PitchShiftEffect
        {
            FftSize = fftSize,
            Oversampling = 2,
        };
        voice.Configure(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        voice.Mix = 1f;
        return voice;
    }

    private void SwapVoices(int fftSize)
    {
        // PitchShiftEffect allocates its FFT buffers for the configured size;
        // changing FftSize in place leaves stale buffers and the next Process
        // throws. Swap in fresh instances instead.
        _voice1 = CreateVoice(fftSize);
        _voice2 = CreateVoice(fftSize);
    }

    private static Stretch CreateStretch()
    {
        var stretch = new Stretch();
        stretch.PresetDefault(2, SampleRate, splitComputation: false);
        stretch.Configure(2, StretchBlockSamples, StretchIntervalSamples, splitComputation: false);
        stretch.SetTransposeSemitones(0f, StretchTonalityLimit);
        stretch.SetFormantSemitones(0f, compensatePitch: true);
        stretch.Reset();
        return stretch;
    }

    internal float KeyedHarmonyShift(float keyHz, float inputHz, int degree)
    {
        if (keyHz < 70f || keyHz > 1100f || inputHz < 70f || inputHz > 1100f)
        {
            return 0f;
        }

        double keyMidi = MidiFromHz(keyHz);
        double inputMidi = MidiFromHz(inputHz);
        float interval = HarmonyShiftFromMidi(keyMidi, degree);
        return Math.Clamp((float)(interval + (keyMidi - inputMidi)), -12f, 12f);
    }

    private float HarmonyShift(float hz, int degree)
    {
        if (hz < 70f || hz > 1100f)
        {
            return 0f;
        }

        return HarmonyShiftFromMidi(MidiFromHz(hz), degree);
    }

    private float HarmonyShiftFromMidi(double midi, int degree)
    {
        int key = Math.Clamp((int)MathF.Round(_key), 0, 11);
        int[] scale = Scales[Math.Clamp((int)MathF.Round(_scale), 0, Scales.Length - 1)];
        int note = (int)Math.Floor(midi);
        int counted = 0;
        while (counted < degree && note < 127)
        {
            note++;
            int pitchClass = ((note - key) % 12 + 12) % 12;
            if (Array.IndexOf(scale, pitchClass) >= 0)
            {
                counted++;
            }
        }

        return Math.Clamp((float)(note - midi), -12f, 12f);
    }

    private static double MidiFromHz(float hz) =>
        69.0 + (12.0 * Math.Log2(hz / 440.0));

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
}
