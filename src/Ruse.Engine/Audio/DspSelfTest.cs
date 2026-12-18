using System.Diagnostics;
using NAudio.Dsp;
using NAudio.Wave;
using System.Runtime.InteropServices;

namespace Ruse.App.Audio;

public sealed record DspTestResult(bool Passed, string Summary);

/// <summary>
/// Deterministic, hardware-free checks for DSP primitives. Each check drives a
/// fixed signal through a processor and asserts level, spectrum or decay
/// behaviour; new effects should add a small number of these alongside their
/// catalog-wide smoke test in <see cref="LatencySelfTest.TestEffects"/>.
/// </summary>
public static partial class DspSelfTest
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BlockFrames = 240;
    private const int TestFrames = SampleRate;
    private const int FftSize = 8192;
    private const int FftLog2 = 13;
    private const int AnalysisStart = TestFrames / 2;
    private const int AnalysisFrames = TestFrames / 2;

    public static DspTestResult Run()
    {
        var failures = new List<string>();
        int checks = 0;

        void Check(string name, bool condition, string detail)
        {
            checks++;
            if (!condition)
            {
                failures.Add($"{name}: {detail}");
            }
        }

        var gainInput = Tone(1000.0, 0.25, TestFrames);
        var gain = new GainProcessor();
        Set(gain, "Gain", 0.5f);
        double gainRms = Rms(Process(gain, gainInput), AnalysisStart, AnalysisFrames);
        Check("gain", Math.Abs(gainRms - 0.0884) < 0.003,
            $"RMS {gainRms:0.###}, expected 0.088");

        // Non-finite recursive state must not survive a block-boundary flush.
        var denormalState = new[] { float.NaN, float.PositiveInfinity, 1e-30f, 0.5f };
        DenormalMath.Flush(denormalState);
        Check("denormal non-finite flush",
            denormalState[0] == 0f && denormalState[1] == 0f &&
            denormalState[2] == 0f && denormalState[3] == 0.5f,
            string.Join(", ", denormalState));

        // A driver block larger than the pre-sized scratch is split instead of
        // being truncated or allocating on the render thread.
        var parallel = new ParallelChainProcessor(
            new IAudioProcessor[] { new GainProcessor { Gain = 1f } }, 1f);
        var parallelBlock = new float[5000 * Channels];
        Array.Fill(parallelBlock, 0.5f);
        parallel.Process(parallelBlock, 5000);
        bool parallelOk = true;
        for (int i = 0; i < parallelBlock.Length; i++)
        {
            if (!float.IsFinite(parallelBlock[i]) || Math.Abs(parallelBlock[i] - 1f) > 0.02f)
            {
                parallelOk = false;
                break;
            }
        }

        Check("parallel chunking", parallelOk,
            $"last {parallelBlock[^1]:0.###}, expected 1.0");

        // A parameter write made while the renderer is live is applied at the
        // next block boundary, not on the caller's thread.
        var deferred = new GainProcessor();
        var deferredParameter = deferred.Parameters.First(parameter => parameter.Name == "Gain");
        AudioRealtime.Activate();
        try
        {
            deferredParameter.Request(0.25f);
            bool deferredOk =
                Math.Abs(deferredParameter.Value - 0.25f) < 1e-6f &&
                Math.Abs(deferredParameter.Get() - 1f) < 1e-6f;
            deferredParameter.ApplyPending();
            deferredOk &= Math.Abs(deferredParameter.Get() - 0.25f) < 1e-6f;
            Check("deferred parameter", deferredOk,
                $"value {deferredParameter.Value:0.###}, applied {deferredParameter.Get():0.###}");
        }
        finally
        {
            AudioRealtime.Deactivate();
            AudioRealtime.FlushPending();
        }

        var highPass = new HighPassProcessor();
        Set(highPass, "Cutoff", 1000f);
        double highPassPass = Rms(Process(highPass, Tone(2000.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        var highPassStopProcessor = new HighPassProcessor();
        Set(highPassStopProcessor, "Cutoff", 1000f);
        double highPassStop = Rms(Process(highPassStopProcessor, Tone(100.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        Check("high-pass", highPassPass > 0.15 && highPassStop < 0.02,
            $"2 kHz {highPassPass:0.###}, 100 Hz {highPassStop:0.###}");

        var lowPass = new BiquadProcessor(
            BiquadKind.LowPass, "dsp-lowpass", "DSP low-pass", 500f, "Frequency", hasQ: true);
        double lowPassPass = Rms(Process(lowPass, Tone(200.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        var lowPassStopProcessor = new BiquadProcessor(
            BiquadKind.LowPass, "dsp-lowpass", "DSP low-pass", 500f, "Frequency", hasQ: true);
        double lowPassStop = Rms(Process(lowPassStopProcessor, Tone(2000.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        Check("low-pass", lowPassPass > 0.15 && lowPassStop < 0.02,
            $"200 Hz {lowPassPass:0.###}, 2 kHz {lowPassStop:0.###}");

        var bandPass = new BiquadProcessor(
            BiquadKind.BandPass, "dsp-bandpass", "DSP band-pass", 1000f, "Frequency",
            hasQ: true, defaultQ: 2f);
        double bandPassPass = Rms(Process(bandPass, Tone(1000.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        var bandPassStopProcessor = new BiquadProcessor(
            BiquadKind.BandPass, "dsp-bandpass", "DSP band-pass", 1000f, "Frequency",
            hasQ: true, defaultQ: 2f);
        double bandPassStop = Rms(Process(bandPassStopProcessor, Tone(200.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        Check("band-pass", bandPassPass > 0.15 && bandPassStop < 0.03,
            $"1 kHz {bandPassPass:0.###}, 200 Hz {bandPassStop:0.###}");

        var allPass = new BiquadProcessor(
            BiquadKind.AllPass, "dsp-allpass", "DSP all-pass", 1000f, "Frequency", hasQ: true);
        double allPassLow = Rms(Process(allPass, Tone(250.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        var allPassHighProcessor = new BiquadProcessor(
            BiquadKind.AllPass, "dsp-allpass", "DSP all-pass", 1000f, "Frequency", hasQ: true);
        double allPassHigh = Rms(Process(allPassHighProcessor, Tone(4000.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        Check("all-pass flat magnitude",
            Math.Abs(allPassLow - allPassHigh) < 0.002,
            $"250 Hz {allPassLow:0.####}, 4 kHz {allPassHigh:0.####}");

        var allPassCenter = new BiquadProcessor(
            BiquadKind.AllPass, "dsp-allpass", "DSP all-pass", 1000f, "Frequency", hasQ: true);
        var allPassInput = Tone(1000.0, 0.25, TestFrames);
        var allPassOutput = Process(allPassCenter, allPassInput);
        var allPassDifference = new float[allPassInput.Length];
        for (int i = 0; i < allPassDifference.Length; i++)
        {
            allPassDifference[i] = allPassOutput[i] - allPassInput[i];
        }

        double allPassCenterRms = Rms(allPassOutput, AnalysisStart, AnalysisFrames);
        double allPassPhase = Rms(allPassDifference, AnalysisStart, AnalysisFrames);
        Check("all-pass phase shift",
            allPassCenterRms > 0.15 && allPassPhase > 0.01,
            $"1 kHz RMS {allPassCenterRms:0.###}, phase difference {allPassPhase:0.###}");

        var eq = new BiquadProcessor(
            BiquadKind.Peak, "dsp-eq", "DSP EQ", 1000f, "Frequency",
            hasGain: true, defaultGainDb: 12f, hasQ: true, defaultQ: 1f);
        double eqRms = Rms(Process(eq, Tone(1000.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        Check("eq boost", eqRms > 0.5, $"1 kHz RMS {eqRms:0.###}, expected > 0.5");

        var clipper = new ClipperProcessor();
        Set(clipper, "Drive", 12f);
        Set(clipper, "Ceiling", -6f);
        Set(clipper, "Mix", 1f);
        var clipped = Process(clipper, Tone(1000.0, 0.5, TestFrames));
        double clipPeak = Peak(clipped, AnalysisStart, AnalysisFrames);
        Check("clipper ceiling", clipPeak is > 0.4f and < 0.6f,
            $"peak {clipPeak:0.###}, expected about 0.5");

        var ring = new RingModulatorProcessor();
        Set(ring, "Frequency", 100f);
        Set(ring, "Mix", 1f);
        var ringOutput = Process(ring, Tone(1000.0, 0.25, TestFrames));
        double lower = AmplitudeAt(ringOutput, AnalysisStart, AnalysisFrames, 900.0);
        double upper = AmplitudeAt(ringOutput, AnalysisStart, AnalysisFrames, 1100.0);
        double carrier = AmplitudeAt(ringOutput, AnalysisStart, AnalysisFrames, 1000.0);
        Check("ring modulation", lower > 0.05 && upper > 0.05 && carrier < 0.02,
            $"900 Hz {lower:0.###}, 1100 Hz {upper:0.###}, 1 kHz {carrier:0.###}");

        var compressorInPhase = new CompressorProcessor();
        var compressorOutOfPhase = new CompressorProcessor();
        foreach (var compressor in new[] { compressorInPhase, compressorOutOfPhase })
        {
            Set(compressor, "Threshold", -30f);
            Set(compressor, "Ratio", 10f);
            Set(compressor, "Knee", 0f);
            Set(compressor, "Attack", 1f);
            Set(compressor, "Release", 100f);
            Set(compressor, "Lookahead", 0f);
            Set(compressor, "Mix", 1f);
        }

        var inPhaseSignal = new float[TestFrames * Channels];
        var outOfPhaseSignal = new float[TestFrames * Channels];
        for (int frame = 0; frame < TestFrames; frame++)
        {
            float value = (float)(0.25 * Math.Sin(2.0 * Math.PI * 1000.0 * frame / SampleRate));
            inPhaseSignal[frame * Channels] = value;
            inPhaseSignal[(frame * Channels) + 1] = value;
            outOfPhaseSignal[frame * Channels] = value;
            outOfPhaseSignal[(frame * Channels) + 1] = -value;
        }

        Process(compressorInPhase, inPhaseSignal);
        Process(compressorOutOfPhase, outOfPhaseSignal);
        double inPhaseReduction = compressorInPhase.GainReductionDb;
        double outOfPhaseReduction = compressorOutOfPhase.GainReductionDb;
        Check("compressor linked stereo detection",
            inPhaseReduction > 4.0 && outOfPhaseReduction > 4.0 &&
            Math.Abs(inPhaseReduction - outOfPhaseReduction) < 3.0,
            $"in-phase {inPhaseReduction:0.##} dB, out-of-phase {outOfPhaseReduction:0.##} dB");

        var compressorNoMakeup = new CompressorProcessor();
        var compressorMakeup = new CompressorProcessor();
        foreach (var compressor in new[] { compressorNoMakeup, compressorMakeup })
        {
            Set(compressor, "Threshold", -30f);
            Set(compressor, "Ratio", 4f);
            Set(compressor, "Knee", 6f);
            Set(compressor, "Attack", 1f);
            Set(compressor, "Release", 100f);
            Set(compressor, "Lookahead", 0f);
            Set(compressor, "Mix", 1f);
        }

        Set(compressorMakeup, "Make-up", 6f);
        var makeupSignal = Tone(1000.0, 0.5, TestFrames);
        double noMakeup = Rms(Process(compressorNoMakeup, makeupSignal), AnalysisStart, AnalysisFrames);
        double withMakeup = Rms(Process(compressorMakeup, makeupSignal), AnalysisStart, AnalysisFrames);
        Check("compressor make-up gain",
            withMakeup > noMakeup * 1.2,
            $"without {noMakeup:0.###}, with {withMakeup:0.###}");

        var dynamicEqLoud = new DynamicEqProcessor();
        var dynamicEqQuiet = new DynamicEqProcessor();
        double loudDynamicEq = Rms(Process(dynamicEqLoud, Tone(1000.0, 0.5, TestFrames)),
            AnalysisStart, AnalysisFrames);
        double quietDynamicEq = Rms(Process(dynamicEqQuiet, Tone(1000.0, 0.05, TestFrames)),
            AnalysisStart, AnalysisFrames);
        Check("dynamic eq threshold",
            loudDynamicEq < 0.25 && quietDynamicEq > 0.03,
            $"loud {loudDynamicEq:0.###}, quiet {quietDynamicEq:0.###}");

        var spring = new SpringReverbProcessor();
        var springImpulse = new float[TestFrames * Channels];
        springImpulse[0] = 1f;
        springImpulse[1] = 1f;
        var springOutput = Process(spring, springImpulse);
        double springTail = Rms(springOutput, 2000, 4000);
        Check("spring reverb tail",
            springOutput.All(float.IsFinite) && springTail > 1e-5,
            $"tail RMS {springTail:0.###e+0}");

        var leslie = new LeslieRotaryProcessor();
        var leslieOutput = Process(leslie, Tone(1000.0, 0.25, TestFrames));
        double leslieDifference = 0.0;
        for (int frame = AnalysisStart; frame < AnalysisStart + AnalysisFrames; frame++)
        {
            double difference = leslieOutput[(frame * Channels)] - leslieOutput[(frame * Channels) + 1];
            leslieDifference += difference * difference;
        }

        leslieDifference = Math.Sqrt(leslieDifference / AnalysisFrames);
        Check("leslie rotation",
            leslieOutput.All(float.IsFinite) && leslieDifference > 1e-4,
            $"stereo difference {leslieDifference:0.###e+0}");

        var tape = new TapeSaturationProcessor();
        var tapeOutput = Process(tape, Tone(1000.0, 0.5, TestFrames));
        double tapeRms = Rms(tapeOutput, AnalysisStart, AnalysisFrames);
        Check("tape saturation",
            tapeOutput.All(float.IsFinite) && tapeRms > 0.1,
            $"RMS {tapeRms:0.###}");

        var moogLatency = new MoogLadderProcessor().LatencySamples;
        var exciterLatency = new ExciterProcessor().LatencySamples;
        var tapeLatency = new TapeSaturationProcessor().LatencySamples;
        Check("oversampler latency",
            moogLatency > 0 && exciterLatency > 0 && tapeLatency > 0,
            $"moog {moogLatency}, exciter {exciterLatency}, tape {tapeLatency}");

        var granular = new GranularDelayProcessor();
        var granularOutput = Process(granular, Tone(1000.0, 0.5, TestFrames));
        double granularRms = Rms(granularOutput, AnalysisStart, AnalysisFrames);
        Check("granular delay",
            granularOutput.All(float.IsFinite) && granularRms > 0.05,
            $"RMS {granularRms:0.###}");

        var harmonizer = new HarmonizerProcessor();
        var harmonizerOutput = Process(harmonizer, Tone(440.0, 0.25, TestFrames));
        double harmonizerRms = Rms(harmonizerOutput, AnalysisStart, AnalysisFrames);
        Check("harmonizer",
            harmonizerOutput.All(float.IsFinite) && harmonizerRms > 0.01 &&
            harmonizer.LatencySamples > 0,
            $"RMS {harmonizerRms:0.###}, latency {harmonizer.LatencySamples}");
        harmonizer.Dispose();

        // The dry path must be delayed by the voice latency, otherwise the
        // default dry + harmony mix turns the voices into a slapback echo.
        var harmonizerDry = new HarmonizerProcessor();
        Set(harmonizerDry, "Dry", 100f);
        Set(harmonizerDry, "Voice 1", 0f);
        Set(harmonizerDry, "Voice 2", 0f);
        var dryImpulse = new float[TestFrames * Channels];
        dryImpulse[0] = 0.5f;
        dryImpulse[1] = 0.5f;
        var dryOutput = Process(harmonizerDry, dryImpulse);
        int dryPeakFrame = 0;
        float dryPeakLevel = 0f;
        for (int frame = 0; frame < TestFrames; frame++)
        {
            float magnitude = MathF.Abs(dryOutput[frame * Channels]);
            if (magnitude > dryPeakLevel)
            {
                dryPeakLevel = magnitude;
                dryPeakFrame = frame;
            }
        }

        int expectedDryFrame = harmonizerDry.LatencySamples;
        Check("harmonizer dry alignment",
            dryPeakLevel > 0.4f &&
            dryPeakFrame >= expectedDryFrame - 2 &&
            dryPeakFrame <= expectedDryFrame + 2,
            $"impulse at {dryPeakFrame}, expected {expectedDryFrame}");
        harmonizerDry.Dispose();

        RunEffectFollowUpChecks(Check);
        RunGraphRateChecks(Check);
        RunCrossRateDspChecks(Check);
        RunCaptureServoChecks(Check);
        RunDeviceClockChecks(Check);
        RunChannelLayoutChecks(Check);

        var tail = new BiquadProcessor(
            BiquadKind.LowPass, "dsp-lowpass", "DSP low-pass", 500f, "Frequency", hasQ: true);
        var impulse = new float[TestFrames * Channels];
        impulse[0] = 1f;
        impulse[1] = 1f;
        var tailOutput = Process(tail, impulse);
        bool tailFinite = tailOutput.All(float.IsFinite);
        double tailRms = Rms(tailOutput, TestFrames - (SampleRate / 10), SampleRate / 10);
        Check("filter decay", tailFinite && tailRms < 1e-4,
            $"finite {tailFinite}, tail RMS {tailRms:0.###e+0}");

        var denormalFilter = new BiquadProcessor(
            BiquadKind.LowPass, "dsp-denormal", "DSP denormal", 500f, "Frequency", hasQ: true);
        SetState(denormalFilter, "_x1L", 1e-30);
        SetState(denormalFilter, "_x2L", 1e-30);
        SetState(denormalFilter, "_y1L", 1e-30);
        SetState(denormalFilter, "_y2L", 1e-30);
        SetState(denormalFilter, "_x1R", 1e-30);
        SetState(denormalFilter, "_x2R", 1e-30);
        SetState(denormalFilter, "_y1R", 1e-30);
        SetState(denormalFilter, "_y2R", 1e-30);
        var silence = new float[BlockFrames * Channels];
        denormalFilter.Process(silence, BlockFrames);
        Check("biquad denormal state", !HasSubnormalState(denormalFilter),
            "recursive filter state remained subnormal");

        var denormalDucker = new SidechainDuckerProcessor();
        SetState(denormalDucker, "_keyLevel", 1e-30f);
        var duckerSilence = new float[BlockFrames * Channels];
        denormalDucker.Process(duckerSilence, BlockFrames);
        Check("ducker denormal state", !HasSubnormalState(denormalDucker),
            "envelope state remained subnormal");

        Check("denormal math",
            DenormalMath.Flush(1e-30) == 0.0 &&
            DenormalMath.Flush(1e-30f) == 0f &&
            DenormalMath.Flush(1.0) == 1.0 &&
            DenormalMath.Flush(1.0f) == 1f,
            "flush did not preserve normal values");


        Check("vst3 shared audio", TestVst3SharedAudio(), "shared-memory block round-trip failed");


        var lowLatencyGuard = new ClipGuard();
        lowLatencyGuard.SetLookahead(32);
        var guardBlock = new float[BlockFrames * Channels];
        Array.Fill(guardBlock, 2f);
        lowLatencyGuard.Process(guardBlock, BlockFrames);
        float guardPeak = Peak(guardBlock, 0, BlockFrames);
        Check("clip guard 32-frame lookahead",
            lowLatencyGuard.LatencySamples == 32 && guardPeak > 0.8f && guardPeak <= 0.981f,
            $"latency {lowLatencyGuard.LatencySamples}, peak {guardPeak:0.###}");

        var lowCeilingGuard = new ClipGuard(0.5f, 1f, 180f);
        lowCeilingGuard.SetLookahead(64);
        var lowCeilingBlock = new float[BlockFrames * Channels];
        Array.Fill(lowCeilingBlock, 2f);
        lowCeilingGuard.Process(lowCeilingBlock, BlockFrames);
        float lowCeilingPeak = Peak(lowCeilingBlock, 0, BlockFrames);
        Check("clip guard ceiling",
            lowCeilingPeak <= 0.501f,
            $"peak {lowCeilingPeak:0.###} above 0.5 ceiling");

        var nativeGuard = new ClipGuard();
        nativeGuard.ConfigureSampleRate(96000);
        var nativeGuardBlock = new float[BlockFrames * Channels];
        Array.Fill(nativeGuardBlock, 2f);
        nativeGuard.Process(nativeGuardBlock, BlockFrames);
        float nativeGuardPeak = Peak(nativeGuardBlock, 0, BlockFrames);
        Check("clip guard native-rate lookahead",
            nativeGuard.LatencySamples == 128 && nativeGuardPeak > 0.8f && nativeGuardPeak <= 0.981f,
            $"latency {nativeGuard.LatencySamples}, peak {nativeGuardPeak:0.###}");

        var emptySource = new SourceNode("empty read", SourceKind.Application);
        var emptySubscription = emptySource.Subscribe();
        bool emptyReadOk;
        try
        {
            emptyReadOk = emptySubscription.Read(new float[BlockFrames * Channels]) == 0;
        }
        catch
        {
            emptyReadOk = false;
        }

        emptySubscription.Dispose();
        emptySource.Dispose();
        Check("empty source read", emptyReadOk, "empty subscription threw or returned data");

        var legacyPitch = AudioProcessorCatalog.Create(PitchShiftProcessor.LegacyHqId) as IParameterizedProcessor;
        bool legacyPitchOk = legacyPitch != null &&
            Math.Abs(legacyPitch.Parameters.First(parameter => parameter.Name == "Quality").Get() - 1f) < 0.01f;
        Check("pitch shift legacy alias", legacyPitchOk, "legacy HQ preset did not restore HQ quality");


        double aliasDb = AliasEnergyDb(
            Tone(1000.0, 0.25, TestFrames), AnalysisStart, FftSize, 1000.0, harmonics: 1, halfWidthHz: 50.0);
        Check("alias measurement", aliasDb < -60.0,
            $"pure 1 kHz tone has {aliasDb:0.#} dB out-of-band energy");

        var aliasTape = new TapeSaturationProcessor();
        Set(aliasTape, "Drive", 24f);
        Set(aliasTape, "Bias", 0f);
        Set(aliasTape, "Tone", 100f);
        Set(aliasTape, "Mix", 1f);
        var aliasInput = Tone(7000.0, 0.5, TestFrames);
        var aliasTapeOutput = Process(aliasTape, aliasInput);
        double tapeAliasDb = AliasEnergyDb(
            aliasTapeOutput, AnalysisStart, AnalysisFrames, 7000.0, harmonics: 3, halfWidthHz: 100.0);
        var naiveAliasOutput = (float[])aliasInput.Clone();
        float drive = MathF.Pow(10f, 24f / 20f);
        for (int i = 0; i < naiveAliasOutput.Length; i++)
        {
            naiveAliasOutput[i] = MathF.Tanh(naiveAliasOutput[i] * drive);
        }

        double naiveAliasDb = AliasEnergyDb(
            naiveAliasOutput, AnalysisStart, AnalysisFrames, 7000.0, harmonics: 3, halfWidthHz: 100.0);
        Check("oversampled saturation alias",
            tapeAliasDb < naiveAliasDb - 6.0,
            $"oversampled {tapeAliasDb:0.#} dB, naive {naiveAliasDb:0.#} dB");

        var moog = new MoogLadderProcessor();
        Set(moog, "Cutoff", 500f);
        Set(moog, "Resonance", 0.3f);
        double moogPass = Rms(Process(moog, Tone(200.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        var moogStopProcessor = new MoogLadderProcessor();
        Set(moogStopProcessor, "Cutoff", 500f);
        Set(moogStopProcessor, "Resonance", 0.3f);
        double moogStop = Rms(Process(moogStopProcessor, Tone(2000.0, 0.25, TestFrames)),
            AnalysisStart, AnalysisFrames);
        Check("moog ladder", moogPass > 0.05 && moogStop < 0.05,
            $"200 Hz {moogPass:0.###}, 2 kHz {moogStop:0.###}");

        var moogHot = new MoogLadderProcessor();
        Set(moogHot, "Cutoff", 1000f);
        Set(moogHot, "Resonance", 1f);
        Set(moogHot, "Drive", 12f);
        var moogHotOutput = Process(moogHot, Tone(1000.0, 0.5, TestFrames));
        bool moogHotFinite = moogHotOutput.All(float.IsFinite);
        double moogHotRms = Rms(moogHotOutput, AnalysisStart, AnalysisFrames);
        Check("moog resonance", moogHotFinite && moogHotRms < 8.0,
            $"finite {moogHotFinite}, RMS {moogHotRms:0.###}");

        var wah = new AutowahProcessor();
        Set(wah, "Sensitivity", 50f);
        Set(wah, "Range", 100f);
        Set(wah, "Mix", 100f);
        Set(wah, "Level", 100f);
        var wahOutput = Process(wah, Tone(1000.0, 0.25, TestFrames));
        bool wahFinite = wahOutput.All(float.IsFinite);
        double wahRms = Rms(wahOutput, AnalysisStart, AnalysisFrames);
        Check("autowah", wahFinite && wahRms > 0.02,
            $"finite {wahFinite}, RMS {wahRms:0.###}");

        var shifter = new FrequencyShifterProcessor();
        Set(shifter, "Shift", 100f);
        Set(shifter, "Mix", 100f);
        var upShift = Process(shifter, Tone(1000.0, 0.25, TestFrames));
        double up = AmplitudeAt(upShift, AnalysisStart, AnalysisFrames, 1100.0);
        double upDry = AmplitudeAt(upShift, AnalysisStart, AnalysisFrames, 1000.0);
        double upRms = Rms(upShift, AnalysisStart, AnalysisFrames);
        Check("frequency shifter up", up > 0.1 && upDry < 0.05,
            $"1.1 kHz {up:0.###}, 1 kHz {upDry:0.###}, RMS {upRms:0.###}");

        var downShifter = new FrequencyShifterProcessor();
        Set(downShifter, "Shift", -100f);
        Set(downShifter, "Mix", 100f);
        var downShift = Process(downShifter, Tone(1000.0, 0.25, TestFrames));
        double down = AmplitudeAt(downShift, AnalysisStart, AnalysisFrames, 900.0);
        double downDry = AmplitudeAt(downShift, AnalysisStart, AnalysisFrames, 1000.0);
        double downRms = Rms(downShift, AnalysisStart, AnalysisFrames);
        Check("frequency shifter down", down > 0.1 && downDry < 0.05,
            $"900 Hz {down:0.###}, 1 kHz {downDry:0.###}, RMS {downRms:0.###}");

        var bandlimited = new ToneOscillator(seed: 7);
        var bandlimitedSaw = new float[TestFrames * Channels];
        for (int frame = 0; frame < TestFrames; frame++)
        {
            float value = bandlimited.Next(ToneWaveform.Saw, 5000.0);
            bandlimitedSaw[frame * Channels] = value;
            bandlimitedSaw[(frame * Channels) + 1] = value;
        }

        var naiveSaw = NaiveSaw(5000.0, TestFrames);
        double bandlimitedAlias = AliasEnergyDb(
            bandlimitedSaw, AnalysisStart, FftSize, 5000.0, harmonics: 4, halfWidthHz: 50.0);
        double naiveAlias = AliasEnergyDb(
            naiveSaw, AnalysisStart, FftSize, 5000.0, harmonics: 4, halfWidthHz: 50.0);
        Check("bandlimited saw", bandlimitedAlias < naiveAlias - 6.0,
            $"bandlimited {bandlimitedAlias:0.#} dB vs naive {naiveAlias:0.#} dB");

        var pinkOscillator = new ToneOscillator(seed: 11);
        var pinkNoise = new float[TestFrames * Channels];
        var brownOscillator = new ToneOscillator(seed: 13);
        var brownNoise = new float[TestFrames * Channels];
        for (int frame = 0; frame < TestFrames; frame++)
        {
            float pink = pinkOscillator.Next(ToneWaveform.PinkNoise, 1000.0);
            float brown = brownOscillator.Next(ToneWaveform.BrownNoise, 1000.0);
            pinkNoise[frame * Channels] = pink;
            pinkNoise[(frame * Channels) + 1] = pink;
            brownNoise[frame * Channels] = brown;
            brownNoise[(frame * Channels) + 1] = brown;
        }

        double pinkRms = Rms(pinkNoise, 0, TestFrames);
        double brownRms = Rms(brownNoise, 0, TestFrames);
        Check("pink noise", pinkNoise.All(float.IsFinite) && pinkRms is > 0.01 and < 0.5,
            $"RMS {pinkRms:0.###}");
        Check("brown noise", brownNoise.All(float.IsFinite) && brownRms is > 0.01 and < 0.5,
            $"RMS {brownRms:0.###}");

        double sawRms = WaveRms(ToneWaveform.Saw, 1000.0);
        double squareRms = WaveRms(ToneWaveform.Square, 1000.0);
        double triangleRms = WaveRms(ToneWaveform.Triangle, 1000.0);
        Check("tone shapes", sawRms is > 0.2 and < 1.1 &&
                             squareRms is > 0.2 and < 1.1 &&
                             triangleRms is > 0.2 and < 1.1,
            $"saw {sawRms:0.###}, square {squareRms:0.###}, triangle {triangleRms:0.###}");

        var noiseCarrier = NoiseBuffer(TestFrames, 17, 0.3);
        var modulator = Tone(1000.0, 0.25, TestFrames);
        var vocoder = new VocoderProcessor();
        Set(vocoder, "Attack", 10f);
        Set(vocoder, "Release", 60f);
        Set(vocoder, "Bandwidth", 1f);
        Set(vocoder, "Mix", 100f);
        Set(vocoder, "Level", 100f);
        var vocoded = ProcessWithSidechain(vocoder, noiseCarrier, modulator);
        double vocodedLow = AmplitudeAt(vocoded, AnalysisStart, AnalysisFrames, 1000.0);
        double vocodedHigh = AmplitudeAt(vocoded, AnalysisStart, AnalysisFrames, 4000.0);
        Check("vocoder", vocodedLow > 0.002 && vocodedHigh < vocodedLow * 0.5,
            $"1 kHz {vocodedLow:0.####}, 4 kHz {vocodedHigh:0.####}");

        var dryVocoder = new VocoderProcessor();
        var dryCarrier = Process(dryVocoder, noiseCarrier);
        double dryCarrierRms = Rms(dryCarrier, AnalysisStart, AnalysisFrames);
        double sourceRms = Rms(noiseCarrier, AnalysisStart, AnalysisFrames);
        Check("vocoder dry fallback", Math.Abs(dryCarrierRms - sourceRms) < 0.01,
            $"dry {dryCarrierRms:0.###}, source {sourceRms:0.###}");

        var burst = new float[TestFrames * Channels];
        int burstFrames = TestFrames / 10;
        for (int frame = 0; frame < burstFrames; frame++)
        {
            float value = (float)(0.5 * Math.Sin(2.0 * Math.PI * 220.0 * frame / SampleRate));
            burst[frame * Channels] = value;
            burst[(frame * Channels) + 1] = value;
        }

        var resonator = new StringResonatorProcessor();
        Set(resonator, "Frequency", 220f);
        Set(resonator, "Decay", 80f);
        Set(resonator, "Brightness", 70f);
        Set(resonator, "Mix", 100f);
        Set(resonator, "Level", 100f);
        var resonatorOutput = Process(resonator, burst);
        bool ringFinite = resonatorOutput.All(float.IsFinite);
        double early = Rms(resonatorOutput, SampleRate / 20, SampleRate / 5);
        double late = Rms(resonatorOutput, SampleRate * 4 / 5, SampleRate / 5);
        Check("string resonator", ringFinite && early > 0.01 && late < early * 0.2,
            $"finite {ringFinite}, early {early:0.###}, late {late:0.####}");

        var reverseInput = Tone(220.0, 0.2, TestFrames);
        var reverseOutput = (float[])reverseInput.Clone();
        var reverse = new ReverseDelayProcessor();
        Set(reverse, "Time", 500f);
        Set(reverse, "Mix", 100f);
        Set(reverse, "Level", 100f);
        reverse.Reset();
        int transitionFrame = TestFrames * 3 / 4;
        for (int offset = 0; offset < TestFrames; offset += BlockFrames)
        {
            if (offset == transitionFrame)
            {
                Set(reverse, "Time", 150f);
            }

            int count = Math.Min(BlockFrames, TestFrames - offset);
            reverse.Process(
                reverseOutput.AsSpan(offset * Channels, count * Channels), count);
        }

        float maxJump = 0f;
        int maxJumpFrame = 0;
        int jumpStart = Math.Max(1, transitionFrame - 1) * Channels;
        int jumpEnd = Math.Min(TestFrames, transitionFrame + 4096) * Channels;
        for (int i = jumpStart + Channels; i < jumpEnd; i += Channels)
        {
            float jump = MathF.Abs(reverseOutput[i] - reverseOutput[i - Channels]);
            if (jump > maxJump)
            {
                maxJump = jump;
                maxJumpFrame = i / Channels;
            }
        }

        Check("reverse delay crossfade",
            reverseOutput.All(float.IsFinite) && maxJump < 0.02f,
            $"finite {reverseOutput.All(float.IsFinite)}, max jump {maxJump:0.####} at frame {maxJumpFrame}");

        var wavesetInput = Tone(220.0, 0.2, TestFrames);
        var wavesetOutput = (float[])wavesetInput.Clone();
        var waveset = new WavesetProcessor();
        Set(waveset, "Length", 200f);
        Set(waveset, "Repeats", 2f);
        Set(waveset, "Mix", 100f);
        Set(waveset, "Level", 100f);
        waveset.Reset();
        for (int offset = 0; offset < TestFrames; offset += BlockFrames)
        {
            int count = Math.Min(BlockFrames, TestFrames - offset);
            waveset.Process(
                wavesetOutput.AsSpan(offset * Channels, count * Channels), count);
        }

        float wavesetJump = 0f;
        int wavesetJumpStart = (SampleRate / 10) * Channels;
        for (int i = wavesetJumpStart + Channels; i < wavesetOutput.Length; i += Channels)
        {
            wavesetJump = Math.Max(
                wavesetJump, MathF.Abs(wavesetOutput[i] - wavesetOutput[i - Channels]));
        }

        Check("waveset transitions",
            wavesetOutput.All(float.IsFinite) && wavesetJump < 0.03f,
            $"finite {wavesetOutput.All(float.IsFinite)}, max jump {wavesetJump:0.####}");

        var pitchTone = Tone(220.0, 0.25, TestFrames);
        var autocorrelation = new NotePitchTracker(highResolution: true);
        var amdf = new AmdfPitchTracker(highResolution: true);
        for (int offset = 0; offset < TestFrames; offset += BlockFrames)
        {
            int count = Math.Min(BlockFrames, TestFrames - offset);
            var block = pitchTone.AsSpan(offset * Channels, count * Channels);
            autocorrelation.Add(block, count);
            amdf.Add(block, count);
        }

        bool autoPitch = autocorrelation.TryGetPitch(out float autoHz) &&
                         Math.Abs(autoHz - 220f) < 5f &&
                         autocorrelation.Confidence > 0.3f;
        bool amdfPitch = amdf.TryGetPitch(out float amdfHz) &&
                         Math.Abs(amdfHz - 220f) < 5f &&
                         amdf.Confidence > 0.3f;
        Check("pitch trackers", autoPitch && amdfPitch,
            $"autocorrelation {autoHz:0.#} Hz ({autocorrelation.Confidence:0.##}), " +
            $"AMDF {amdfHz:0.#} Hz ({amdf.Confidence:0.##})");

        string noisePath = Path.Combine(
            Path.GetTempPath(), $"ruse-noise-{Guid.NewGuid():N}.wav");
        try
        {
            var random = new Random(23);
            using (var writer = new WaveFileWriter(
                noisePath, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels)))
            {
                var noise = new float[SampleRate * Channels / 2];
                for (int i = 0; i < noise.Length; i++)
                {
                    noise[i] = (float)(((random.NextDouble() * 2.0) - 1.0) * 0.05);
                }

                writer.WriteSamples(noise, 0, noise.Length);
            }

            var suppressor = new NoiseSuppressionProcessor();
            suppressor.LoadNoiseProfile(noisePath);
            var suppressed = Process(suppressor, Tone(1000.0, 0.25, TestFrames));
            bool suppressorFinite = suppressed.All(float.IsFinite);
            double suppressorRms = Rms(suppressed, AnalysisStart, AnalysisFrames);
            Check("noise profile FIR", suppressorFinite && suppressorRms > 0.001,
                $"finite {suppressorFinite}, RMS {suppressorRms:0.###}");
        }
        finally
        {
            try { File.Delete(noisePath); } catch { }
        }

        string analysisPath = Path.Combine(
            Path.GetTempPath(), $"ruse-analysis-{Guid.NewGuid():N}.wav");
        try
        {
            var tone = Tone(1000.0, 0.5, TestFrames);
            using (var writer = new WaveFileWriter(
                analysisPath, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels)))
            {
                writer.WriteSamples(tone, 0, tone.Length);
            }

            var analysis = AudioFileAnalysis.Analyze(analysisPath, CancellationToken.None);
            Check("file analysis",
                analysis.SampleRate == SampleRate &&
                analysis.Channels == Channels &&
                Math.Abs(analysis.DurationSeconds - 1.0) < 0.02 &&
                analysis.FrameCount >= TestFrames - 1 &&
                analysis.PeakDb is > -7f and < -5f &&
                analysis.RmsDb is > -10f and < -8f &&
                float.IsFinite(analysis.TruePeakDb),
                $"{analysis.SampleRate} Hz, {analysis.Channels} ch, " +
                $"peak {analysis.PeakDb:0.#} dB, RMS {analysis.RmsDb:0.#} dB");
        }
        finally
        {
            try { File.Delete(analysisPath); } catch { }
        }

        var ditherBytes = new byte[BlockFrames * Channels * sizeof(float)];
        var ditherOn = new TpdfDitherWaveProvider(
            new ConstantFloatProvider(SampleRate, Channels, 0.25f, BlockFrames),
            () => true);
        int ditherRead = ditherOn.Read(ditherBytes, 0, ditherBytes.Length);
        var dithered = MemoryMarshal.Cast<byte, float>(ditherBytes.AsSpan(0, ditherRead));
        double ditherMax = 0;
        double ditherSum = 0;
        for (int i = 0; i < dithered.Length; i++)
        {
            double delta = dithered[i] - 0.25;
            ditherMax = Math.Max(ditherMax, Math.Abs(delta));
            ditherSum += delta;
        }

        double ditherMean = dithered.Length > 0 ? ditherSum / dithered.Length : 0;
        double step = 1.0 / 32768.0;
        Check("tpdf dither bounds",
            ditherRead == ditherBytes.Length &&
            ditherMax <= step * 1.0001 &&
            ditherMax > step * 0.1,
            $"max {ditherMax / step:0.###} LSB");
        Check("tpdf dither zero mean",
            Math.Abs(ditherMean) < step * 0.02,
            $"mean {ditherMean / step:0.####} LSB");

        var ditherBypass = new TpdfDitherWaveProvider(
            new ConstantFloatProvider(SampleRate, Channels, 0.25f, BlockFrames),
            () => false);
        int bypassRead = ditherBypass.Read(ditherBytes, 0, ditherBytes.Length);
        var bypassed = MemoryMarshal.Cast<byte, float>(ditherBytes.AsSpan(0, bypassRead));
        bool bypassExact = true;
        for (int i = 0; i < bypassed.Length; i++)
        {
            if (bypassed[i] != 0.25f)
            {
                bypassExact = false;
                break;
            }
        }

        Check("tpdf dither bypass", bypassExact, "disabled dither changed the signal");

        var pcm16 = new WaveFormat(SampleRate, 16, Channels);
        var pcm24 = new WaveFormat(SampleRate, 24, Channels);
        var pcm16Extensible = new WaveFormatExtensible(
            SampleRate, 16, Channels, AudioMediaSubtypes.MEDIASUBTYPE_PCM, 16, 0);
        var float32 = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);
        Check("tpdf dither eligibility",
            TpdfDitherWaveProvider.IsSixteenBitPcm(pcm16) &&
            TpdfDitherWaveProvider.IsSixteenBitPcm(pcm16Extensible) &&
            !TpdfDitherWaveProvider.IsSixteenBitPcm(pcm24) &&
            !TpdfDitherWaveProvider.IsSixteenBitPcm(float32),
            "16-bit PCM detection failed");

        string summary = failures.Count == 0
            ? $"{checks} checks OK (DSP primitives, new effects and bandlimited tone)."
            : $"{failures.Count} of {checks} checks failed: " + string.Join("; ", failures);
        return new DspTestResult(failures.Count == 0, summary);
    }

    private static void SetState(object instance, string name, object value)
    {
        var field = instance.GetType().GetField(
            name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (field == null)
        {
            throw new InvalidOperationException($"Missing state field '{name}'.");
        }

        field.SetValue(instance, value);
    }

    private static bool HasSubnormalState(object instance)
    {
        foreach (var field in instance.GetType().GetFields(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic))
        {
            object? value = field.GetValue(instance);
            if (value is float single && float.IsSubnormal(single))
            {
                return true;
            }

            if (value is double number && double.IsSubnormal(number))
            {
                return true;
            }
        }

        return false;
    }


    private static bool TestVst3SharedAudio()
    {
        string name = "ruse-shm-test-" + Guid.NewGuid().ToString("N");
        using var owner = Vst3SharedAudio.Create(name);
        using var client = Vst3SharedAudio.Open(name);
        var samples = new float[240 * Vst3SharedAudio.Channels];
        Array.Fill(samples, 0.25f);
        bool clientOk = false;
        var thread = new Thread(() =>
        {
            var buffer = new float[Vst3SharedAudio.MaxFrames * Vst3SharedAudio.Channels];
            if (!client.Receive(buffer, out int frames))
            {
                return;
            }

            for (int i = 0; i < frames * Vst3SharedAudio.Channels; i++)
            {
                buffer[i] += 0.5f;
            }

            client.Send(buffer, frames);
            clientOk = true;
        })
        { IsBackground = true, Name = "Vst3SharedAudioTest" };
        thread.Start();
        bool ownerOk = owner.Process(samples, 240);
        thread.Join(4000);
        return ownerOk && clientOk && Math.Abs(samples[0] - 0.75f) < 0.001f;
    }


    private static void Set(IParameterizedProcessor processor, string name, float value)
    {
        var parameter = processor.Parameters.FirstOrDefault(candidate => candidate.Name == name);
        if (parameter == null)
        {
            throw new InvalidOperationException($"Missing parameter '{name}'.");
        }

        parameter.Set(value);
    }

    private static float[] Process(IAudioProcessor processor, float[] input)
    {
        int frames = input.Length / Channels;
        var output = (float[])input.Clone();
        processor.Reset();
        for (int offset = 0; offset < frames; offset += BlockFrames)
        {
            int count = Math.Min(BlockFrames, frames - offset);
            processor.Process(output.AsSpan(offset * Channels, count * Channels), count);
        }

        return output;
    }

    private static float[] Tone(double frequency, double amplitude, int frames)
    {
        var buffer = new float[frames * Channels];
        double increment = 2.0 * Math.PI * frequency / SampleRate;
        double phase = 0.0;
        for (int frame = 0; frame < frames; frame++)
        {
            float value = (float)(amplitude * Math.Sin(phase));
            buffer[frame * Channels] = value;
            buffer[(frame * Channels) + 1] = value;
            phase += increment;
            if (phase >= 2.0 * Math.PI)
            {
                phase -= 2.0 * Math.PI;
            }
        }

        return buffer;
    }

    private static float[] ProcessWithSidechain(
        VocoderProcessor processor, float[] input, float[] key)
    {
        int frames = input.Length / Channels;
        var output = (float[])input.Clone();
        processor.Reset();
        for (int offset = 0; offset < frames; offset += BlockFrames)
        {
            int count = Math.Min(BlockFrames, frames - offset);
            processor.SetSidechain(
                key.AsSpan(offset * Channels, count * Channels), count);
            processor.Process(output.AsSpan(offset * Channels, count * Channels), count);
        }

        return output;
    }

    private static float[] ProcessWithSidechain(
        IAudioProcessor processor, float[] input, float[] key)
    {
        int frames = input.Length / Channels;
        var output = (float[])input.Clone();
        processor.Reset();
        var sidechain = processor as ISidechainProcessor;
        for (int offset = 0; offset < frames; offset += BlockFrames)
        {
            int count = Math.Min(BlockFrames, frames - offset);
            sidechain?.SetSidechain(
                key.AsSpan(offset * Channels, count * Channels), count);
            processor.Process(output.AsSpan(offset * Channels, count * Channels), count);
        }

        return output;
    }

    private static float[] NoiseBuffer(int frames, int seed, double amplitude)
    {
        var random = new Random(seed);
        var buffer = new float[frames * Channels];
        for (int frame = 0; frame < frames; frame++)
        {
            float value = (float)(((random.NextDouble() * 2.0) - 1.0) * amplitude);
            buffer[frame * Channels] = value;
            buffer[(frame * Channels) + 1] = value;
        }

        return buffer;
    }

    private static double WaveRms(ToneWaveform waveform, double frequency)
    {
        var oscillator = new ToneOscillator(seed: 5);
        double sum = 0.0;
        for (int frame = 0; frame < TestFrames; frame++)
        {
            double value = oscillator.Next(waveform, frequency);
            sum += value * value;
        }

        return Math.Sqrt(sum / TestFrames);
    }

    private static float[] NaiveSaw(double frequency, int frames)
    {
        var buffer = new float[frames * Channels];
        double increment = 2.0 * Math.PI * frequency / SampleRate;
        double phase = 0.0;
        for (int frame = 0; frame < frames; frame++)
        {
            float value = (float)((phase / Math.PI) - 1.0);
            buffer[frame * Channels] = value;
            buffer[(frame * Channels) + 1] = value;
            phase += increment;
            if (phase >= 2.0 * Math.PI)
            {
                phase -= 2.0 * Math.PI;
            }
        }

        return buffer;
    }

    private static double Rms(ReadOnlySpan<float> samples, int startFrame, int frames)
    {
        double sum = 0.0;
        int start = startFrame * Channels;
        int count = frames * Channels;
        for (int i = 0; i < count; i++)
        {
            sum += (double)samples[start + i] * samples[start + i];
        }

        return count == 0 ? 0.0 : Math.Sqrt(sum / count);
    }

    private static float Peak(ReadOnlySpan<float> samples, int startFrame, int frames)
    {
        float peak = 0f;
        int start = startFrame * Channels;
        int count = frames * Channels;
        for (int i = 0; i < count; i++)
        {
            float magnitude = MathF.Abs(samples[start + i]);
            if (magnitude > peak)
            {
                peak = magnitude;
            }
        }

        return peak;
    }

    private static double AmplitudeAt(ReadOnlySpan<float> samples, int startFrame, int frames, double frequency)
    {
        double omega = 2.0 * Math.PI * frequency / SampleRate;
        double coefficient = 2.0 * Math.Cos(omega);
        double s1 = 0.0;
        double s2 = 0.0;
        int start = startFrame * Channels;
        for (int frame = 0; frame < frames; frame++)
        {
            double s0 = samples[start + (frame * Channels)] + (coefficient * s1) - s2;
            s2 = s1;
            s1 = s0;
        }

        double real = s1 - (s2 * Math.Cos(omega));
        double imaginary = s2 * Math.Sin(omega);
        return Math.Sqrt((real * real) + (imaginary * imaginary)) * 2.0 / frames;
    }

    /// <summary>
    /// Sums FFT power outside the harmonics of a test tone. Used by the
    /// bandlimited-oscillator tests to measure aliasing and by this harness to
    /// sanity-check itself with a pure sine.
    /// </summary>
    private static double AliasEnergyDb(
        ReadOnlySpan<float> samples,
        int startFrame,
        int frames,
        double fundamental,
        int harmonics,
        double halfWidthHz)
    {
        int length = Math.Min(FftSize, Math.Max(0, frames));
        if (length < 2)
        {
            return 0.0;
        }

        var spectrum = new Complex[FftSize];
        int start = startFrame * Channels;
        for (int i = 0; i < length; i++)
        {
            double window = 0.5 - (0.5 * Math.Cos(2.0 * Math.PI * i / (length - 1)));
            spectrum[i].X = (float)(samples[start + (i * Channels)] * window);
            spectrum[i].Y = 0f;
        }

        FastFourierTransform.FFT(true, FftLog2, spectrum);

        double pass = 0.0;
        double stop = 0.0;
        double binHz = (double)SampleRate / FftSize;
        for (int bin = 1; bin < FftSize / 2; bin++)
        {
            double power = ((double)spectrum[bin].X * spectrum[bin].X) +
                           ((double)spectrum[bin].Y * spectrum[bin].Y);
            double hz = bin * binHz;
            bool harmonic = false;
            for (int h = 1; h <= harmonics; h++)
            {
                if (Math.Abs(hz - (fundamental * h)) <= halfWidthHz)
                {
                    harmonic = true;
                    break;
                }
            }

            if (harmonic)
            {
                pass += power;
            }
            else
            {
                stop += power;
            }
        }

        return 10.0 * Math.Log10((stop + 1e-30) / (pass + 1e-30));
    }

    private static void RunChannelLayoutChecks(Action<string, bool, string> check)
    {
        AudioChannelLayout fiveOne = AudioChannelLayout.Resolve(6, 0x3F);
        check("channel layout 5.1 mask",
            fiveOne.Name == "5.1" &&
            fiveOne.SpeakerMask == 0x3F &&
            fiveOne.IndexOf(AudioChannelRole.FrontLeft) == 0 &&
            fiveOne.IndexOf(AudioChannelRole.FrontRight) == 1 &&
            fiveOne.IndexOf(AudioChannelRole.FrontCenter) == 2 &&
            fiveOne.IndexOf(AudioChannelRole.LowFrequency) == 3 &&
            fiveOne.IndexOf(AudioChannelRole.BackLeft) == 4 &&
            fiveOne.IndexOf(AudioChannelRole.BackRight) == 5,
            fiveOne.Name);

        AudioChannelLayout sevenOne = AudioChannelLayout.Resolve(8, 0x63F);
        check("channel layout 7.1 mask",
            sevenOne.Name == "7.1" &&
            sevenOne.IndexOf(AudioChannelRole.SideLeft) == 6 &&
            sevenOne.IndexOf(AudioChannelRole.SideRight) == 7,
            sevenOne.Name);

        AudioChannelLayout sevenOneFour = AudioChannelLayout.Resolve(12, 0x2D63F);
        check("channel layout 7.1.4 mask",
            sevenOneFour.Name == "7.1.4" &&
            sevenOneFour.HasHeightRoles &&
            sevenOneFour.IndexOf(AudioChannelRole.TopFrontLeft) == 8 &&
            sevenOneFour.IndexOf(AudioChannelRole.TopBackRight) == 11,
            sevenOneFour.Name);

        AudioChannelLayout sideFiveOne = AudioChannelLayout.Resolve(6, 0x60F);
        check("channel layout 5.1 side mask",
            sideFiveOne.Name == "5.1 side" &&
            sideFiveOne.IndexOf(AudioChannelRole.SideLeft) == 4 &&
            sideFiveOne.IndexOf(AudioChannelRole.SideRight) == 5,
            sideFiveOne.Name);

        AudioChannelLayout discrete = AudioChannelLayout.Resolve(4, 0, preferDiscrete: true);
        check("channel layout discrete inputs",
            discrete.IsDiscrete && !discrete.HasSurroundRoles && discrete.Name == "4 discrete",
            discrete.Name);

        AudioChannelLayout assumedQuad = AudioChannelLayout.Resolve(4, 0, preferDiscrete: false);
        check("channel layout assumed quad",
            !assumedQuad.IsDiscrete && assumedQuad.HasSurroundRoles &&
            assumedQuad.SpeakerMask == 0x33 &&
            assumedQuad.Name == "Quad (assumed)",
            assumedQuad.Name);

        var (frontLeft, frontRight) = MixChannels(
            fiveOne, SourceChannelMode.SurroundDownmix, frame: new float[] { 1f, 0f, 0f, 0f, 0f, 0f });
        check("5.1 front left",
            Math.Abs(frontLeft - 0.7071f) < 1e-3 && Math.Abs(frontRight) < 1e-5,
            $"L {frontLeft:0.###}, R {frontRight:0.###}");

        (frontLeft, frontRight) = MixChannels(
            fiveOne, SourceChannelMode.SurroundDownmix, frame: new float[] { 0f, 0f, 1f, 0f, 0f, 0f });
        check("5.1 center",
            Math.Abs(frontLeft - 0.5f) < 1e-3 && Math.Abs(frontRight - 0.5f) < 1e-3,
            $"L {frontLeft:0.###}, R {frontRight:0.###}");

        (frontLeft, frontRight) = MixChannels(
            fiveOne, SourceChannelMode.SurroundDownmix, frame: new float[] { 0f, 0f, 0f, 0f, 1f, 0f });
        check("5.1 back left",
            Math.Abs(frontLeft - 0.5f) < 1e-3 && Math.Abs(frontRight) < 1e-5,
            $"L {frontLeft:0.###}, R {frontRight:0.###}");

        (frontLeft, frontRight) = MixChannels(
            sevenOne, SourceChannelMode.SurroundDownmix,
            frame: new float[] { 0f, 0f, 0f, 0f, 1f, 0f, 1f, 0f });
        check("7.1 back and side pairs share surround energy",
            Math.Abs(frontLeft - 0.7071f) < 1e-3 && Math.Abs(frontRight) < 1e-5,
            $"L {frontLeft:0.###}, R {frontRight:0.###}");

        (frontLeft, frontRight) = MixChannels(
            sevenOneFour, SourceChannelMode.SurroundDownmix,
            frame: new float[] { 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f });
        check("7.1.4 top front left",
            Math.Abs(frontLeft - 0.3536f) < 1e-3 && Math.Abs(frontRight) < 1e-5,
            $"L {frontLeft:0.###}, R {frontRight:0.###}");

        (frontLeft, frontRight) = MixChannels(
            discrete,
            SourceChannelMode.StereoPair,
            frame: new float[] { 0.1f, 0.2f, 0.3f, 0.4f },
            pair: 1);
        check("discrete stereo pair selection",
            Math.Abs(frontLeft - 0.3f) < 1e-5 && Math.Abs(frontRight - 0.4f) < 1e-5,
            $"L {frontLeft:0.###}, R {frontRight:0.###}");

        (frontLeft, frontRight) = MixChannels(
            discrete,
            SourceChannelMode.Mono,
            frame: new float[] { 0.1f, 0.2f, 0.3f, 0.4f },
            mono: 2);
        check("discrete mono channel selection",
            Math.Abs(frontLeft - 0.3f) < 1e-5 && Math.Abs(frontRight - 0.3f) < 1e-5,
            $"L {frontLeft:0.###}, R {frontRight:0.###}");

        var lfeOff = MixFrames(fiveOne, SourceChannelMode.SurroundDownmix, lfe: false, channel: 3, frames: 480);
        var lfeOn = MixFrames(fiveOne, SourceChannelMode.SurroundDownmix, lfe: true, channel: 3, frames: 480);
        check("LFE stays out by default and folds when enabled",
            Math.Abs(lfeOff) < 1e-6 && lfeOn > 0.001f,
            $"off {lfeOff:0.######}, on {lfeOn:0.####}");

        var stereo = MixChannels(
            AudioChannelLayout.Stereo,
            SourceChannelMode.StereoPair,
            frame: new float[] { 0.1f, -0.2f });
        check("stereo remains bit exact",
            stereo.Left == 0.1f && stereo.Right == -0.2f,
            $"L {stereo.Left}, R {stereo.Right}");
    }

    private static (float Left, float Right) MixChannels(
        AudioChannelLayout layout,
        SourceChannelMode mode,
        float[] frame,
        int pair = 0,
        int mono = 0,
        bool includeLfe = false)
    {
        var converter = new FormatConverter(
            frame.Length,
            SampleRate,
            SampleRate,
            FormatConverterQuality.Auto,
            layout,
            mode,
            pair,
            mono,
            includeLfe);
        var output = new List<float>(2);
        converter.Convert(frame, output);
        return (output.Count > 0 ? output[0] : 0f, output.Count > 1 ? output[1] : 0f);
    }

    private static float MixFrames(
        AudioChannelLayout layout,
        SourceChannelMode mode,
        bool lfe,
        int channel,
        int frames)
    {
        var frame = new float[layout.Channels];
        frame[channel] = 1f;
        var input = new float[frames * layout.Channels];
        for (int i = 0; i < frames; i++)
        {
            Array.Copy(frame, 0, input, i * layout.Channels, layout.Channels);
        }

        var converter = new FormatConverter(
            layout.Channels,
            SampleRate,
            SampleRate,
            FormatConverterQuality.Auto,
            layout,
            mode,
            includeLfe: lfe);
        var output = new List<float>(frames * 2);
        converter.Convert(input, output);
        return output.Count >= 2 ? output[^2] : 0f;
    }

    private static void RunGraphRateChecks(Action<string, bool, string> check)
    {
        bool rateOk = AudioEngineConfig.SetSampleRate(44100) &&
            AudioEngineConfig.SampleRate == 44100 &&
            AudioEngineConfig.SetSampleRate(96000) &&
            AudioEngineConfig.SampleRate == 96000 &&
            AudioEngineConfig.SetSampleRate(48000) &&
            AudioEngineConfig.SampleRate == 48000 &&
            !AudioEngineConfig.SetSampleRate(32000);
        check("graph rate selection", rateOk, "supported rate set failed");

        foreach (int rate in new[] { 44100, 96000 })
        {
            AudioEngineConfig.SetSampleRate(rate);
            try
            {
                var processors = new IAudioProcessor[]
                {
                    new GainProcessor(),
                    new BiquadProcessor(
                        BiquadKind.HighPass, "rate-hp", "Rate HP", 120f, "Frequency", hasQ: true),
                    new CompressorProcessor(),
                    new ExciterProcessor(),
                    new PlateReverbProcessor(),
                    new TapeSaturationProcessor(),
                    new LoudnessProcessor(),
                };
                var tone = Tone(1000.0, 0.25, BlockFrames * 4);
                double peak = 0;
                bool finite = true;
                foreach (var processor in processors)
                {
                    var block = (float[])tone.Clone();
                    for (int start = 0; start < block.Length; start += BlockFrames * Channels)
                    {
                        int frames = Math.Min(BlockFrames, (block.Length - start) / Channels);
                        processor.Process(block.AsSpan(start, frames * Channels), frames);
                    }

                    for (int i = 0; i < block.Length; i++)
                    {
                        if (!float.IsFinite(block[i]))
                        {
                            finite = false;
                            break;
                        }

                        peak = Math.Max(peak, Math.Abs(block[i]));
                    }

                    processor.Reset();
                }

                check($"rate {rate} processor chain", finite && peak > 0.001,
                    $"finite={finite}, peak={peak:0.###}");

                var converter = new FormatConverter(Channels, 48000, rate);
                var input = Tone(1000.0, 0.25, 4800);
                var output = new List<float>(input.Length);
                converter.Convert(input, output);
                int expected = (int)Math.Round(4800.0 * rate / 48000.0);
                int latencyFrames = (int)Math.Ceiling(
                    converter.LatencyMilliseconds * rate / 1000.0);
                check($"rate {rate} converter",
                    Math.Abs(output.Count / Channels - (expected - latencyFrames)) <= 2,
                    $"{output.Count / Channels} frames, expected {expected - latencyFrames}");

                using var graph = new AudioGraph { AutoRun = false };
                var graphSource = new SourceNode("rate graph", SourceKind.Application);
                var graphModifier = new ModifierNode("rate graph");
                graphModifier.Add(new GainProcessor { Gain = 0.75f });
                graphModifier.Add(new BiquadProcessor(
                    BiquadKind.HighPass, "rate-graph-hp", "Rate graph HP", 120f,
                    "Frequency", hasQ: true));
                double graphPeak = 0;
                bool graphFinite = true;
                var graphOutput = graph.AddOutputForTest((mix, length) =>
                {
                    for (int i = 0; i < length; i++)
                    {
                        graphFinite &= float.IsFinite(mix[i]);
                    }
                });
                graphOutput.UseGraphEngine = true;
                graph.AddSource(graphSource);
                graph.AddModifier(graphModifier);
                graph.ConnectSourceToModifier(graphSource, graphModifier);
                graph.ConnectModifierToOutput(graphModifier, graphOutput);
                var graphBlock = new float[AudioEngineConfig.BlockFrames * Channels];
                for (int block = 0; block < 24; block++)
                {
                    for (int i = 0; i < graphBlock.Length; i++)
                    {
                        graphBlock[i] = 0.25f * MathF.Sin(
                            2f * MathF.PI * 1000f * (block * AudioEngineConfig.BlockFrames + i / 2) / rate);
                    }

                    graphSource.WriteTestSamples(graphBlock);
                    graph.RenderEngineOnceForTest();
                    graphPeak = Math.Max(graphPeak,
                        graphOutput.DrainEngineLevelForTest(AudioEngineConfig.BlockFrames));
                }

                check($"rate {rate} graph render",
                    graphFinite && graphPeak > 0.05,
                    $"finite={graphFinite}, peak={graphPeak:0.###}");
                graph.Dispose();
            }
            finally
            {
                AudioEngineConfig.SetSampleRate(48000);
            }
        }
    }

    private static void RunCrossRateDspChecks(Action<string, bool, string> check)
    {
        var loudnessByRate = new Dictionary<int, double>();
        foreach (int rate in new[] { 44100, 48000, 96000 })
        {
            AudioEngineConfig.SetSampleRate(rate);
            try
            {
                int blockFrames = Math.Max(1, rate / 100);

                // Loudness K-weighting must read the same 1 kHz tone identically
                // at every supported graph rate.
                var loudness = new LoudnessProcessor();
                int loudnessTap = LoudnessProcessor.NextTapId();
                loudness.SetTapId(loudnessTap);
                try
                {
                    var block = new float[blockFrames * Channels];
                    for (int pass = 0; pass < 200; pass++)
                    {
                        for (int frame = 0; frame < blockFrames; frame++)
                        {
                            double t = ((long)pass * blockFrames + frame) / (double)rate;
                            float sample = (float)(0.25 * Math.Sin(2.0 * Math.PI * 1000.0 * t));
                            block[frame * 2] = sample;
                            block[frame * 2 + 1] = sample;
                        }

                        loudness.Process(block, blockFrames);
                    }

                    loudnessByRate[rate] = LoudnessProcessor.GetIntegratedLufs(loudnessTap);
                }
                finally
                {
                    LoudnessProcessor.RemoveTap(loudnessTap);
                }

                // Speech tap must produce 16 kHz audio at every graph rate.
                var speech = new SpeechTap();
                var speechBlock = new float[blockFrames * Channels];
                for (int pass = 0; pass < 100; pass++)
                {
                    for (int frame = 0; frame < blockFrames; frame++)
                    {
                        double t = ((long)pass * blockFrames + frame) / (double)rate;
                        float sample = (float)(0.25 * Math.Sin(2.0 * Math.PI * 1000.0 * t));
                        speechBlock[frame * 2] = sample;
                        speechBlock[frame * 2 + 1] = sample;
                    }

                    speech.Write(speechBlock, blockFrames);
                }

                var speechOutput = new float[20000];
                int speechSamples = speech.Read(speechOutput);
                double speechEnergy = 0;
                for (int i = 0; i < speechSamples; i++)
                {
                    speechEnergy += speechOutput[i] * speechOutput[i];
                }

                double speechRms = speechSamples > 0
                    ? Math.Sqrt(speechEnergy / speechSamples)
                    : 0;
                check($"rate {rate} speech tap",
                    speechSamples is > 15600 and < 16300 && speechRms > 0.05,
                    $"{speechSamples} samples, RMS {speechRms:0.###}");

                // Both pitch trackers must agree with the graph sample rate.
                var autocorrelation = new NotePitchTracker(highResolution: true, rate);
                var amdf = new AmdfPitchTracker(highResolution: true, rate);
                var pitchBlock = new float[blockFrames * Channels];
                for (int pass = 0; pass < 100; pass++)
                {
                    for (int frame = 0; frame < blockFrames; frame++)
                    {
                        double t = ((long)pass * blockFrames + frame) / (double)rate;
                        float sample = (float)(0.2 * Math.Sin(2.0 * Math.PI * 220.0 * t));
                        pitchBlock[frame * 2] = sample;
                        pitchBlock[frame * 2 + 1] = sample;
                    }

                    autocorrelation.Add(pitchBlock, blockFrames);
                    amdf.Add(pitchBlock, blockFrames);
                }

                bool autoPitch = autocorrelation.TryGetPitch(out float autoHz) &&
                                 Math.Abs(autoHz - 220f) < 5f &&
                                 autocorrelation.Confidence > 0.3f;
                bool amdfPitch = amdf.TryGetPitch(out float amdfHz) &&
                                 Math.Abs(amdfHz - 220f) < 5f &&
                                 amdf.Confidence > 0.3f;
                check($"rate {rate} pitch trackers", autoPitch && amdfPitch,
                    $"autocorrelation {autoHz:0.#} Hz, AMDF {amdfHz:0.#} Hz");

                int noteTap = NoteDetectorProcessor.NextTapId();
                NoteDetectorProcessor.EnsureTap(noteTap);
                try
                {
                    for (int pass = 0; pass < 100; pass++)
                    {
                        for (int frame = 0; frame < blockFrames; frame++)
                        {
                            double t = ((long)pass * blockFrames + frame) / (double)rate;
                            float sample = (float)(0.2 * Math.Sin(2.0 * Math.PI * 440.0 * t));
                            pitchBlock[frame * 2] = sample;
                            pitchBlock[frame * 2 + 1] = sample;
                        }

                        NoteDetectorProcessor.WriteTap(noteTap, pitchBlock, blockFrames);
                    }

                    bool noteOk = NoteDetectorProcessor.TryGetReading(noteTap, out var reading) &&
                                  reading.Midi == 69 &&
                                  Math.Abs(reading.Cents) < 15f;
                    check($"rate {rate} note detector", noteOk,
                        $"reading midi {reading.Midi}, cents {reading.Cents:0.0}");
                }
                finally
                {
                    NoteDetectorProcessor.RemoveTap(noteTap);
                }

                using (var worker = new PitchAnalysisWorker(
                    highResolution: true, PitchTrackerMode.Autocorrelation))
                {
                    worker.UseSynchronousAnalysis();
                    for (int pass = 0; pass < 100; pass++)
                    {
                        for (int frame = 0; frame < blockFrames; frame++)
                        {
                            double t = ((long)pass * blockFrames + frame) / (double)rate;
                            float sample = (float)(0.2 * Math.Sin(2.0 * Math.PI * 440.0 * t));
                            pitchBlock[frame * 2] = sample;
                            pitchBlock[frame * 2 + 1] = sample;
                        }

                        worker.Submit(pitchBlock, blockFrames);
                    }

                    bool workerPitch = worker.TryGetPitch(out float workerHz, out _);
                    check($"rate {rate} pitch analysis worker",
                        workerPitch && Math.Abs(workerHz - 440f) < 10f,
                        $"detected {workerHz:0.#} Hz");
                }

                var compressor = new CompressorProcessor();
                Set(compressor, "Lookahead", 10f);
                int expectedLookahead = (int)MathF.Round(rate * 0.010f);
                check($"rate {rate} compressor lookahead",
                    Math.Abs(compressor.LatencySamples - expectedLookahead) <= 1,
                    $"latency {compressor.LatencySamples}, expected {expectedLookahead}");

                using (var rnnoise = new RnnoiseProcessor())
                {
                    bool finite = true;
                    for (int pass = 0; pass < 50; pass++)
                    {
                        for (int frame = 0; frame < blockFrames; frame++)
                        {
                            double t = ((long)pass * blockFrames + frame) / (double)rate;
                            float sample = (float)(0.1 * Math.Sin(2.0 * Math.PI * 440.0 * t));
                            pitchBlock[frame * 2] = sample;
                            pitchBlock[frame * 2 + 1] = sample;
                        }

                        rnnoise.Process(pitchBlock, blockFrames);
                        for (int i = 0; i < pitchBlock.Length; i++)
                        {
                            if (!float.IsFinite(pitchBlock[i]))
                            {
                                finite = false;
                                break;
                            }
                        }

                        if (!finite) break;
                    }

                    int frameLatency = (int)Math.Round(480.0 * rate / 48000.0);
                    check($"rate {rate} rnnoise bridge",
                        finite && rnnoise.LatencySamples >= frameLatency,
                        $"finite {finite}, latency {rnnoise.LatencySamples}, core {frameLatency}");
                }

                using (var deepFilter = new DeepFilterNetProcessor())
                {
                    if (deepFilter.IsAvailable)
                    {
                        bool finite = true;
                        for (int pass = 0; pass < 60; pass++)
                        {
                            for (int frame = 0; frame < blockFrames; frame++)
                            {
                                double t = ((long)pass * blockFrames + frame) / (double)rate;
                                float sample = (float)(0.1 * Math.Sin(2.0 * Math.PI * 440.0 * t));
                                pitchBlock[frame * 2] = sample;
                                pitchBlock[frame * 2 + 1] = sample;
                            }

                            deepFilter.Process(pitchBlock, blockFrames);
                            for (int i = 0; i < pitchBlock.Length; i++)
                            {
                                if (!float.IsFinite(pitchBlock[i]))
                                {
                                    finite = false;
                                    break;
                                }
                            }

                            if (!finite) break;
                        }

                        int frameLatency = (int)Math.Round(1920.0 * rate / 48000.0);
                        check($"rate {rate} deepfilternet bridge",
                            finite && deepFilter.LatencySamples >= frameLatency,
                            $"finite {finite}, latency {deepFilter.LatencySamples}, core {frameLatency}");
                    }
                }
            }
            finally
            {
                AudioEngineConfig.SetSampleRate(48000);
            }
        }

        if (loudnessByRate.TryGetValue(48000, out double referenceLufs))
        {
            foreach (var pair in loudnessByRate)
            {
                check($"rate {pair.Key} loudness weighting",
                    double.IsFinite(pair.Value) &&
                    Math.Abs(pair.Value - referenceLufs) < 0.4,
                    $"{pair.Value:0.00} LUFS, reference {referenceLufs:0.00} LUFS");
            }
        }

        // Streamed PCM caches must be keyed by graph sample rate.
        string cacheProbe = Path.Combine(
            Path.GetTempPath(), $"ruse-cache-key-{Guid.NewGuid():N}.wav");
        try
        {
            File.WriteAllBytes(cacheProbe, new byte[64]);
            AudioEngineConfig.SetSampleRate(48000);
            string path48 = StreamingAudioCache.CachePathFor(cacheProbe);
            AudioEngineConfig.SetSampleRate(96000);
            string path96 = StreamingAudioCache.CachePathFor(cacheProbe);
            check("stream cache graph rate key",
                !string.Equals(path48, path96, StringComparison.OrdinalIgnoreCase) &&
                path48.EndsWith(".pcm", StringComparison.OrdinalIgnoreCase) &&
                path96.EndsWith(".pcm", StringComparison.OrdinalIgnoreCase),
                $"{Path.GetFileName(path48)} vs {Path.GetFileName(path96)}");
        }
        finally
        {
            AudioEngineConfig.SetSampleRate(48000);
            try { File.Delete(cacheProbe); } catch { }
        }

        double previousHandoffMs = IsolatedVst3Processor.HandoffTargetMs;
        try
        {
            IsolatedVst3Processor.HandoffTargetMs = IsolatedVst3Processor.DefaultHandoffTargetMs;
            int block240 = IsolatedVst3Processor.HandoffBlocksFor(240, 12, 48000);
            int block128 = IsolatedVst3Processor.HandoffBlocksFor(128, 12, 48000);
            int block96k = IsolatedVst3Processor.HandoffBlocksFor(240, 12, 96000);
            int clampedLow = IsolatedVst3Processor.HandoffBlocksFor(240, 1, 48000);
            int clampedHigh = IsolatedVst3Processor.HandoffBlocksFor(240, 500, 48000);
            check("isolated vst3 handoff latency",
                block240 == 3 &&
                block128 == 5 &&
                block96k == 5 &&
                clampedLow == IsolatedVst3Processor.MinHandoffBlocks &&
                clampedHigh == IsolatedVst3Processor.MaxHandoffBlocks &&
                IsolatedVst3Processor.HandoffLatencyFrames(240, offline: false) == 3 * 240 &&
                IsolatedVst3Processor.HandoffLatencyFrames(240, offline: true) == 0,
                $"240@48k={block240}, 128@48k={block128}, 240@96k={block96k}, clamp={clampedLow}/{clampedHigh}");
        }
        finally
        {
            IsolatedVst3Processor.HandoffTargetMs = previousHandoffMs;
        }
    }

    private static void RunCaptureServoChecks(Action<string, bool, string> check)
    {
        var high = new CaptureServoController { TargetMs = 20.0 };
        high.Prime(30.0);
        double fillHigh = 30.0;
        double minimumHigh = fillHigh;
        for (int step = 0; step < 2400; step++) // 240 seconds of simulated 10 Hz ticks
        {
            high.Update(fillHigh, CaptureServoController.IntervalSeconds);
            // A positive servo ppm speeds the resampler and drains the ring.
            fillHigh -= high.Ppm * 1e-6 * 1000.0 * CaptureServoController.IntervalSeconds;
            minimumHigh = Math.Min(minimumHigh, fillHigh);
        }

        bool convergedHigh = Math.Abs(fillHigh - 20.0) < 0.5;
        bool noOvershootHigh = minimumHigh >= 19.5;
        check("capture servo high convergence",
            convergedHigh && noOvershootHigh,
            $"fill {fillHigh:0.00} ms, min {minimumHigh:0.00} ms, ppm {high.Ppm:0.0}");

        var low = new CaptureServoController { TargetMs = 20.0 };
        low.Prime(8.0);
        double fillLow = 8.0;
        double maximumLow = fillLow;
        for (int step = 0; step < 2400; step++)
        {
            low.Update(fillLow, CaptureServoController.IntervalSeconds);
            fillLow -= low.Ppm * 1e-6 * 1000.0 * CaptureServoController.IntervalSeconds;
            maximumLow = Math.Max(maximumLow, fillLow);
        }

        bool convergedLow = Math.Abs(fillLow - 20.0) < 0.5;
        bool noOvershootLow = maximumLow <= 20.5;
        check("capture servo low convergence",
            convergedLow && noOvershootLow,
            $"fill {fillLow:0.00} ms, max {maximumLow:0.00} ms, ppm {low.Ppm:0.0}");

        var app = new SourceNode("servo app", SourceKind.Application);
        var system = new SourceNode("servo system", SourceKind.SystemLoopback);
        var device = new SourceNode("servo device", SourceKind.Device);
        try
        {
            app.CaptureBufferMs = 30;
            system.CaptureBufferMs = 15;
            device.CaptureBufferMs = 15;
            bool targetsOk = Math.Abs(app.ServoTargetMs - 30.0) < 0.01 &&
                             Math.Abs(system.ServoTargetMs - 20.0) < 0.01 &&
                             Math.Abs(device.ServoTargetMs - 15.0) < 0.01;
            check("capture servo target policy", targetsOk,
                $"app {app.ServoTargetMs:0.#}, system {system.ServoTargetMs:0.#}, " +
                $"device {device.ServoTargetMs:0.#}");
        }
        finally
        {
            app.Dispose();
            system.Dispose();
            device.Dispose();
        }
    }

    private static void RunDeviceClockChecks(Action<string, bool, string> check)
    {
        const int streamRate = 48000;
        const double truePpm = 45.0;
        var estimator = new DeviceClockEstimator { StreamRate = streamRate };
        long start = 10_000_000;
        double trueRate = streamRate * (1.0 + (truePpm * 1e-6));
        double trueFrames = 0;
        double minPpm = double.MaxValue;
        double maxPpm = double.MinValue;
        for (int sample = 0; sample < 160; sample++) // 40 s at 4 Hz
        {
            long ticks = start + (long)Math.Round(
                sample * 0.25 * Stopwatch.Frequency);
            // Device position is reported in whole frames, adding realistic
            // sub-frame quantisation; timestamps wobble by a few microseconds.
            trueFrames += trueRate * 0.25;
            long reportedFrames = (long)Math.Round(trueFrames);
            if (sample % 2 == 1)
            {
                ticks += 37; // ~10 us at 3.6 MHz QPC
            }

            estimator.AddSample(ticks, reportedFrames);
            if (estimator.Ready && sample > 120)
            {
                minPpm = Math.Min(minPpm, estimator.Ppm);
                maxPpm = Math.Max(maxPpm, estimator.Ppm);
            }
        }

        // Pure regression over the long window should recover the simulated
        // clock and hold steady instead of wandering by hundreds of ppm.
        double minExpected = truePpm - 0.5;
        double maxExpected = truePpm + 0.5;
        check("output device clock estimate",
            estimator.Ready &&
            estimator.Ppm >= minExpected &&
            estimator.Ppm <= maxExpected &&
            (maxPpm - minPpm) < 3.0,
            $"ppm {estimator.Ppm:0.00}, range {minPpm:0.00}..{maxPpm:0.00}");

        var reset = new DeviceClockEstimator { StreamRate = streamRate };
        reset.AddSample(start, 1);
        reset.Reset();
        bool resetOk = !reset.Ready && reset.Ppm == 0;
        reset.AddSample(start + Stopwatch.Frequency, 48000 * 1.0);
        check("output device clock reset", resetOk && !reset.Ready,
            "reset left a published clock estimate");
    }

    private sealed class ConstantFloatProvider : IWaveProvider
    {
        private readonly float _value;
        private readonly int _samples;
        private int _position;

        public ConstantFloatProvider(int sampleRate, int channels, float value, int frames)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _value = value;
            _samples = frames * channels;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public int Read(Span<byte> buffer)
        {
            int available = Math.Max(0, _samples - _position);
            int samples = Math.Min(available, buffer.Length / sizeof(float));
            var destination = MemoryMarshal.Cast<byte, float>(buffer[..(samples * sizeof(float))]);
            destination.Fill(_value);
            _position += samples;
            return destination.Length * sizeof(float);
        }
    }
}
