namespace Ruse.App.Audio;

/// <summary>A real-time effect on a route. Runs lock-free on the render thread.</summary>
public interface IAudioProcessor
{
    string TypeId { get; }
    string DisplayName { get; }

    /// <summary>Processes interleaved stereo at the active graph sample rate in place.</summary>
    void Process(Span<float> samples, int frames);

    void Reset();

    /// <summary>Look-ahead latency in frames per channel.</summary>
    int LatencySamples => 0;
}

/// <summary>
/// Receives a key signal that should drive this processor without being mixed
/// into its audible output. Called on the audio thread before <see cref="IAudioProcessor.Process"/>.
/// </summary>
public interface ISidechainProcessor
{
    void SetSidechain(ReadOnlySpan<float> samples, int frames);
}

/// <summary>
/// An effect that follows the project tempo for time-based parameters.
/// Called from the app when the timeline tempo changes or the graph is published.
/// </summary>
public interface ITempoAwareProcessor
{
    void SetTempo(double bpm);
}

/// <summary>
/// A processor whose pitch analysis must run synchronously when rendering
/// offline, because the background analysis worker cannot keep up with an
/// unpaced bounce.
/// </summary>
public interface IOfflinePitchProcessor
{
    void UseOfflinePitchAnalysis();
}

public static class SidechainRouting
{
    /// <summary>True when a processor (or a saved chain) can consume a key signal.</summary>
    public static bool Supports(IAudioProcessor processor) =>
        processor is ChainProcessor chain
            ? chain.Processors.Any(Supports)
            : processor is ISidechainProcessor;
}
/// <summary>A processor that feeds a display or transcription tap from a monitor.</summary>
public interface ITapProcessor
{
    int TapId { get; }
}

/// <summary>
/// A processor whose instance must be shared by every route that uses it.
/// VST3 plugins own native state and cannot be cloned cheaply or safely.
/// </summary>
public interface ISharedProcessor
{
}

/// <summary>Registry of modifier types, keyed by <see cref="IAudioProcessor.TypeId"/>.</summary>
public static class AudioProcessorCatalog
{
    public sealed record Descriptor(string TypeId, string DisplayName, string Description, Func<IAudioProcessor> Create);

    private static readonly Dictionary<string, Descriptor> ById = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registered descriptors in display order.</summary>
    public static IReadOnlyList<Descriptor> All => _ordered;

    private static readonly List<Descriptor> _ordered = new();

    static AudioProcessorCatalog()
    {
        Register(new Descriptor(
            GainProcessor.Id,
            "Gain",
            "Adjusts the signal level along this route.",
            () => new GainProcessor()));

        Register(new Descriptor(
            HighPassProcessor.Id,
            "High-pass",
            "Removes low-frequency rumble below the cutoff.",
            () => new HighPassProcessor()));

        Register(new Descriptor(
            CompressorProcessor.Id,
            "Compressor",
            "Soft-knee compressor with lookahead, RMS/peak detection and a sidechain high-pass.",
            () => new CompressorProcessor()));

        Register(new Descriptor(
            DbMeterProcessor.Id,
            "dB meter",
            "Shows the RMS and peak level in dBFS.",
            () => new DbMeterProcessor()));

        Register(new Descriptor(
            SpectrumProcessor.Id,
            "Spectrum",
            "Shows a smoothed FFT spectrum of this route.",
            () => new SpectrumProcessor()));

        Register(new Descriptor(
            SpectrogramProcessor.Id,
            "Spectrogram",
            "Scrolls a short FFT history of this route.",
            () => new SpectrogramProcessor()));

        Register(new Descriptor(
            WaveformProcessor.Id,
            "Waveform",
            "Shows the recent time-domain waveform of this route.",
            () => new WaveformProcessor()));

        Register(new Descriptor(
            TranscriptionProcessor.Id,
            "Transcriber",
            "Transcribes speech from this route offline.",
            () => new TranscriptionProcessor()));

        Register(new Descriptor(
            TranslatorProcessor.Id,
            "Translator",
            "Translates speech from this route into another language, offline.",
            () => new TranslatorProcessor()));

        Register(new Descriptor(
            "lowpass",
            "Low-pass",
            "Removes high-frequency hiss above the cutoff.",
            () => new BiquadProcessor(BiquadKind.LowPass, "lowpass", "Low-pass", 8000f, "Cutoff", hasQ: true)));

        Register(new Descriptor(
            "bandpass",
            "Band-pass",
            "Keeps a band of frequencies around the centre and removes the rest.",
            () => new BiquadProcessor(BiquadKind.BandPass, "bandpass", "Band-pass", 1000f, "Frequency", hasQ: true, defaultQ: 1f)));

        Register(new Descriptor(
            "allpass",
            "All-pass",
            "Passes all frequencies but shifts their phase around the centre.",
            () => new BiquadProcessor(BiquadKind.AllPass, "allpass", "All-pass", 1000f, "Frequency", hasQ: true)));

        Register(new Descriptor(
            "eq-bell",
            "EQ bell",
            "Boosts or cuts a band of frequencies around the centre.",
            () => new BiquadProcessor(BiquadKind.Peak, "eq-bell", "EQ bell", 1000f, "Frequency", hasGain: true, hasQ: true)));

        Register(new Descriptor(
            "eq-low-shelf",
            "EQ low shelf",
            "Shapes the low end below the corner frequency.",
            () => new BiquadProcessor(BiquadKind.LowShelf, "eq-low-shelf", "EQ low shelf", 200f, "Frequency", hasGain: true)));

        Register(new Descriptor(
            "eq-high-shelf",
            "EQ high shelf",
            "Shapes the high end above the corner frequency.",
            () => new BiquadProcessor(BiquadKind.HighShelf, "eq-high-shelf", "EQ high shelf", 4000f, "Frequency", hasGain: true)));

        Register(new Descriptor(
            MoogLadderProcessor.Id,
            "Moog ladder",
            "Four-pole nonlinear low-pass with resonance and drive.",
            () => new MoogLadderProcessor()));

        Register(new Descriptor(
            GraphicEqualizerProcessor.Id,
            "Graphic EQ",
            "Ten-band ISO octave equalizer with click-free band changes.",
            () => new GraphicEqualizerProcessor()));

        Register(new Descriptor(
            ParametricEqProcessor.Id,
            "Parametric EQ",
            "Six-band parametric EQ with shelves and four peaking bands.",
            () => new ParametricEqProcessor()));

        Register(new Descriptor(
            ConvolutionReverbProcessor.Id,
            "Convolution reverb",
            "Convolves the signal with a built-in room or a loaded impulse response.",
            () => new ConvolutionReverbProcessor()));

        Register(new Descriptor(
            PlateReverbProcessor.Id,
            "Plate reverb",
            "Diffused, modulated plate-style reverb with predelay, damping and width.",
            () => new PlateReverbProcessor()));

        Register(new Descriptor(
            PolarityProcessor.Id,
            "Polarity",
            "Inverts the phase of the left, right or both channels.",
            () => new PolarityProcessor()));

        Register(new Descriptor(
            ClipperProcessor.Id,
            "Clipper",
            "Hard-clips peaks at a ceiling, with 4x oversampling.",
            () => new ClipperProcessor()));

        Register(new Descriptor(
            AutoTuneProcessor.Id,
            "Auto-tune",
            "Scale-aware monophonic vocal pitch correction.",
            () => new AutoTuneProcessor()));

        Register(new Descriptor(
            AutoTuneExperimentalProcessor.Id,
            "Auto-tune (experimental)",
            "TD-PSOLA vocal tuning with formant preservation; experimental.",
            () => new AutoTuneExperimentalProcessor()));

        Register(new Descriptor(
            NoteDetectorProcessor.Id,
            "Note detector",
            "Detects the stable note of a monophonic vocal or instrument and sends it through a key link.",
            () => new NoteDetectorProcessor()));

        Register(new Descriptor(
            ClipGuardProcessor.Id,
            "Clip guard",
            "Soft-knee peak limiting with adjustable ceiling, attack and release.",
            () => new ClipGuardProcessor()));

        Register(new Descriptor(
            VibratoProcessor.Id,
            "Vibrato",
            "Modulates pitch with a short, smoothly moving delay.",
            () => new VibratoProcessor()));

        Register(new Descriptor(
            DopplerProcessor.Id,
            "Doppler",
            "Physical pass-by pitch shift and distance/pan movement from a moving source.",
            () => new DopplerProcessor()));

        Register(new Descriptor(
            RingModulatorProcessor.Id,
            "Ring mod",
            "Multiplies the signal by a sine carrier for metallic tones.",
            () => new RingModulatorProcessor()));

        Register(new Descriptor(
            AutowahProcessor.Id,
            "Auto-wah",
            "Envelope-following band-pass wah.",
            () => new AutowahProcessor()));

        Register(new Descriptor(
            FrequencyShifterProcessor.Id,
            "Frequency shifter",
            "Shifts the spectrum in hertz without changing pitch relationships.",
            () => new FrequencyShifterProcessor()));

        Register(new Descriptor(
            VocoderProcessor.Id,
            "Vocoder",
            "16-band channel vocoder. Patch the modulator into the sidechain; this route is the carrier.",
            () => new VocoderProcessor()));

        Register(new Descriptor(
            StringResonatorProcessor.Id,
            "String resonator",
            "Tuned feedback delay with damping for string and resonance effects.",
            () => new StringResonatorProcessor()));

        Register(new Descriptor(
            FormantFilterProcessor.Id,
            "Formant filter",
            "Three-band vowel filter with A-E-I-O-U presets and morph.",
            () => new FormantFilterProcessor()));

        Register(new Descriptor(
            ReverseDelayProcessor.Id,
            "Reverse delay",
            "Reversed echo built from a captured audio segment.",
            () => new ReverseDelayProcessor()));

        Register(new Descriptor(
            WavesetProcessor.Id,
            "Waveset",
            "Repeats short waveform segments between zero crossings.",
            () => new WavesetProcessor()));

        Register(new Descriptor(
            PhaseDistortionProcessor.Id,
            "Phase distortion",
            "Bends the phase inside each cycle for bright or hollow harmonics.",
            () => new PhaseDistortionProcessor()));

        Register(new Descriptor(
            HaasProcessor.Id,
            "Haas widener",
            "Delays one channel by a few milliseconds to widen the image.",
            () => new HaasProcessor()));

        Register(new Descriptor(
            ExciterProcessor.Id,
            "Exciter",
            "Adds high-frequency harmonics for perceived brightness.",
            () => new ExciterProcessor()));

        Register(new Descriptor(
            SpringReverbProcessor.Id,
            "Spring reverb",
            "Dispersive spring tank with a metallic, characterful tail.",
            () => new SpringReverbProcessor()));

        Register(new Descriptor(
            LeslieRotaryProcessor.Id,
            "Leslie / rotary",
            "Rotating-speaker amplitude, pan and Doppler movement.",
            () => new LeslieRotaryProcessor()));

        Register(new Descriptor(
            TapeSaturationProcessor.Id,
            "Tape saturation",
            "Bias-shaped soft saturation with tape-style high-frequency loss.",
            () => new TapeSaturationProcessor()));

        Register(new Descriptor(
            GranularDelayProcessor.Id,
            "Granular delay",
            "Overlapping windowed grains from a delayed buffer.",
            () => new GranularDelayProcessor()));

        Register(new Descriptor(
            DynamicEqProcessor.Id,
            "Dynamic EQ",
            "Three-band threshold-dependent EQ that cuts only when a band gets loud.",
            () => new DynamicEqProcessor()));

        Register(new Descriptor(
            HarmonizerProcessor.Id,
            "Harmonizer",
            "Diatonic two-voice harmony above a detected monophonic pitch.",
            () => new HarmonizerProcessor()));

        Register(new Descriptor(
            MidSideProcessor.Id,
            "Mid/Side",
            "Balances the centre and stereo difference, with width control.",
            () => new MidSideProcessor()));

        Register(new Descriptor(
            LoudnessProcessor.Id,
            "Loudness",
            "Shows integrated, short-term, LRA and true-peak loudness.",
            () => new LoudnessProcessor()));

        Register(new Descriptor(
            SidechainDuckerProcessor.Id,
            "Sidechain ducker",
            "Ducks this route when a separate key source passes the threshold.",
            () => new SidechainDuckerProcessor()));

        Register(new Descriptor(
            HearingProfileProcessor.Id,
            "Hearing profile",
            "Per-ear EQ and gain, monitor delay, loudness matching and a safety limiter.",
            () => new HearingProfileProcessor()));

        NaudioEffects.RegisterAll();
    }

    public static void Register(Descriptor descriptor)
    {
        if (ById.ContainsKey(descriptor.TypeId))
        {
            return;
        }

        ById[descriptor.TypeId] = descriptor;
        _ordered.Add(descriptor);
    }

    public static Descriptor? Find(string typeId)
    {
        if (string.Equals(typeId, PitchShiftProcessor.LegacyHqId, StringComparison.OrdinalIgnoreCase))
        {
            typeId = PitchShiftProcessor.Id;
        }

        return ById.TryGetValue(typeId, out var descriptor) ? descriptor : null;
    }

    /// <summary>Creates a fresh instance of the given type, or null if unknown.</summary>
    public static IAudioProcessor? Create(string typeId)
    {
        if (string.Equals(typeId, PitchShiftProcessor.LegacyHqId, StringComparison.OrdinalIgnoreCase))
        {
            return new PitchShiftProcessor(PitchShiftProcessor.Id, "Pitch shift", 4096);
        }

        return Find(typeId)?.Create();
    }
}
