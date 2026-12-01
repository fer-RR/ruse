using System;

namespace Ruse.App.Audio;

public static partial class DspSelfTest
{
    /// <summary>
    /// Follow-up regressions for the 2026-11-29 effects pass. Kept out of the
    /// main DSP runner so the primitive/primitive-effect checks stay readable.
    /// </summary>
    private static void RunEffectFollowUpChecks(Action<string, bool, string> check)
    {
        var formantHarmonizer = new HarmonizerProcessor();
        Set(formantHarmonizer, "Quality", 3f);
        Set(formantHarmonizer, "Dry", 100f);
        Set(formantHarmonizer, "Voice 1", 0f);
        Set(formantHarmonizer, "Voice 2", 0f);
        var formantImpulse = new float[TestFrames * Channels];
        formantImpulse[0] = 0.5f;
        formantImpulse[1] = 0.5f;
        var formantOutput = Process(formantHarmonizer, formantImpulse);
        int formantPeakFrame = 0;
        float formantPeak = 0f;
        for (int frame = 0; frame < TestFrames; frame++)
        {
            float magnitude = MathF.Abs(formantOutput[frame * Channels]);
            if (magnitude > formantPeak)
            {
                formantPeak = magnitude;
                formantPeakFrame = frame;
            }
        }

        int formantLatency = formantHarmonizer.LatencySamples;
        check("harmonizer formant alignment",
            formantPeak > 0.4f &&
            formantPeakFrame >= formantLatency - 2 &&
            formantPeakFrame <= formantLatency + 2,
            $"impulse at {formantPeakFrame}, expected {formantLatency}");
        formantHarmonizer.Dispose();

        var keyedHarmonizer = new HarmonizerProcessor();
        Set(keyedHarmonizer, "Key", 9f);
        Set(keyedHarmonizer, "Scale", 0f);
        float keyedShift = keyedHarmonizer.KeyedHarmonyShift(440f, 330f, 2);
        check("harmonizer sidechain key",
            Math.Abs(keyedShift - 7f) < 0.2f,
            $"E4 under an A4 key shifted {keyedShift:0.##} st, expected 7");
        keyedHarmonizer.Dispose();

        var offlinePitchWorker = new PitchAnalysisWorker(
            highResolution: false, PitchTrackerMode.Autocorrelation);
        offlinePitchWorker.UseSynchronousAnalysis();
        var pitchTone = Tone(440.0, 0.5, 480 * 20);
        for (int offset = 0; offset < 480 * 20; offset += 480)
        {
            offlinePitchWorker.Submit(pitchTone.AsSpan(offset * Channels, 480 * Channels), 480);
        }

        bool offlinePitch = offlinePitchWorker.TryGetPitch(out float offlineHz, out float offlineConfidence);
        check("offline pitch analysis",
            offlinePitch && Math.Abs(offlineHz - 440f) < 12f,
            $"detected {offlineHz:0.#} Hz, confidence {offlineConfidence:0.###}");
        offlinePitchWorker.Dispose();

        var dynamicEqCut = new DynamicEqProcessor();
        var dynamicEqBoost = new DynamicEqProcessor();
        foreach (var equalizer in new[] { dynamicEqCut, dynamicEqBoost })
        {
            Set(equalizer, "Detector", 0f);
            Set(equalizer, "Mid Threshold", -30f);
            Set(equalizer, "Mid Ratio", 4f);
            Set(equalizer, "Mid Range", 12f);
        }

        Set(dynamicEqBoost, "Mid Direction", 1f);
        var equalizerTone = Tone(1000.0, 0.1, TestFrames);
        double cutBand = Rms(Process(dynamicEqCut, equalizerTone), AnalysisStart, AnalysisFrames);
        double boostedBand = Rms(Process(dynamicEqBoost, equalizerTone), AnalysisStart, AnalysisFrames);
        check("dynamic eq boost",
            boostedBand > cutBand * 1.3,
            $"cut {cutBand:0.###}, boost {boostedBand:0.###}");

        var sidechainEq = new DynamicEqProcessor();
        Set(sidechainEq, "Detector", 1f);
        Set(sidechainEq, "Mid Threshold", -12f);
        Set(sidechainEq, "Mid Ratio", 8f);
        Set(sidechainEq, "Mid Range", 12f);
        var quietEqualizerTone = Tone(1000.0, 0.02, TestFrames);
        var silentKey = new float[quietEqualizerTone.Length];
        var loudKey = Tone(1000.0, 0.5, TestFrames);
        double noKey = Rms(ProcessWithSidechain(sidechainEq, quietEqualizerTone, silentKey),
            AnalysisStart, AnalysisFrames);
        double withKey = Rms(ProcessWithSidechain(sidechainEq, quietEqualizerTone, loudKey),
            AnalysisStart, AnalysisFrames);
        check("dynamic eq sidechain",
            withKey < noKey * 0.8,
            $"no key {noKey:0.###}, key {withKey:0.###}");

        var springImpulse = new float[TestFrames * Channels];
        springImpulse[0] = 1f;
        springImpulse[1] = 1f;
        var springWide = new SpringReverbProcessor();
        Set(springWide, "Tank", 2f);
        Set(springWide, "Drip", 100f);
        var springWideOutput = Process(springWide, springImpulse);
        double springWideTail = Rms(springWideOutput, 2000, 4000);
        check("spring reverb tank/drip",
            springWideOutput.All(float.IsFinite) && springWideTail > 1e-5,
            $"tail RMS {springWideTail:0.###e+0}");

        var granularFlat = new GranularDelayProcessor();
        var granularFeedback = new GranularDelayProcessor();
        foreach (var granularProcessor in new[] { granularFlat, granularFeedback })
        {
            Set(granularProcessor, "Grain size", 60f);
            Set(granularProcessor, "Density", 20f);
            Set(granularProcessor, "Delay", 200f);
            Set(granularProcessor, "Mix", 100f);
            Set(granularProcessor, "Level", 100f);
        }

        Set(granularFeedback, "Feedback", 80f);
        var granularBurst = Tone(1000.0, 0.4, TestFrames);
        Array.Clear(granularBurst, AnalysisStart * Channels, AnalysisFrames * Channels);
        double flatTail = Rms(Process(granularFlat, granularBurst), AnalysisStart, AnalysisFrames);
        var feedbackOutput = Process(granularFeedback, granularBurst);
        double feedbackTail = Rms(feedbackOutput, AnalysisStart, AnalysisFrames);
        check("granular feedback",
            feedbackOutput.All(float.IsFinite) && feedbackTail > flatTail * 1.1,
            $"flat {flatTail:0.###e+0}, feedback {feedbackTail:0.###e+0}");

        var granularReverse = new GranularDelayProcessor();
        Set(granularReverse, "Delay", 300f);
        Set(granularReverse, "Mix", 100f);
        Set(granularReverse, "Reverse", 1f);
        var reverseGrainOutput = Process(granularReverse, Tone(1000.0, 0.4, TestFrames));
        check("granular reverse",
            reverseGrainOutput.All(float.IsFinite) &&
            Rms(reverseGrainOutput, AnalysisStart, AnalysisFrames) > 0.02,
            $"RMS {Rms(reverseGrainOutput, AnalysisStart, AnalysisFrames):0.###}");

        var leslieWide = new LeslieRotaryProcessor();
        Set(leslieWide, "Drum rate", 5f);
        Set(leslieWide, "Crossover", 1200f);
        Set(leslieWide, "Acceleration", 100f);
        var leslieWideOutput = Process(leslieWide, Tone(1000.0, 0.25, TestFrames));
        double leslieWideDifference = 0.0;
        for (int frame = AnalysisStart; frame < AnalysisStart + AnalysisFrames; frame++)
        {
            double difference = leslieWideOutput[frame * Channels] -
                leslieWideOutput[(frame * Channels) + 1];
            leslieWideDifference += difference * difference;
        }

        leslieWideDifference = Math.Sqrt(leslieWideDifference / AnalysisFrames);
        check("leslie dual rotors",
            leslieWideOutput.All(float.IsFinite) && leslieWideDifference > 1e-4,
            $"stereo difference {leslieWideDifference:0.###e+0}");

        var tapeFlat = new TapeSaturationProcessor();
        var tapeBump = new TapeSaturationProcessor();
        foreach (var tapeProcessor in new[] { tapeFlat, tapeBump })
        {
            Set(tapeProcessor, "Drive", 0f);
            Set(tapeProcessor, "Tone", 100f);
            Set(tapeProcessor, "Mix", 1f);
            Set(tapeProcessor, "Compression", 0f);
        }

        Set(tapeBump, "Head bump", 100f);
        var lowTone = Tone(60.0, 0.2, TestFrames);
        double flatLow = Rms(Process(tapeFlat, lowTone), AnalysisStart, AnalysisFrames);
        double bumpedLow = Rms(Process(tapeBump, lowTone), AnalysisStart, AnalysisFrames);
        check("tape head bump",
            bumpedLow > flatLow * 1.05,
            $"flat {flatLow:0.###}, bump {bumpedLow:0.###}");

        var tapeCompression = new TapeSaturationProcessor();
        Set(tapeCompression, "Drive", 0f);
        Set(tapeCompression, "Tone", 100f);
        Set(tapeCompression, "Mix", 1f);
        Set(tapeCompression, "Compression", 100f);
        var loudTapeTone = Tone(1000.0, 0.5, TestFrames);
        double uncompressed = Rms(Process(tapeFlat, loudTapeTone), AnalysisStart, AnalysisFrames);
        double compressed = Rms(Process(tapeCompression, loudTapeTone), AnalysisStart, AnalysisFrames);
        check("tape compression",
            compressed < uncompressed * 0.95,
            $"flat {uncompressed:0.###}, compressed {compressed:0.###}");

        var tapeWow = new TapeSaturationProcessor();
        Set(tapeWow, "Wow/flutter", 100f);
        var wowOutput = Process(tapeWow, Tone(1000.0, 0.25, TestFrames));
        check("tape wow/flutter",
            wowOutput.All(float.IsFinite) &&
            Rms(wowOutput, AnalysisStart, AnalysisFrames) > 0.1,
            $"RMS {Rms(wowOutput, AnalysisStart, AnalysisFrames):0.###}");

        var tapeDc = new TapeSaturationProcessor();
        var tapeDcOutput = Process(tapeDc, Tone(1000.0, 0.5, TestFrames));
        double dcSum = 0.0;
        for (int frame = AnalysisStart; frame < AnalysisStart + AnalysisFrames; frame++)
        {
            dcSum += tapeDcOutput[frame * Channels];
        }

        double dcMean = dcSum / AnalysisFrames;
        check("tape dc offset",
            Math.Abs(dcMean) < 1e-4,
            $"mean {dcMean:0.000000}");

        // A broken or hand-edited parameter value must never index outside the
        // wow buffer (the 0.9.27 build could throw there and fault the chain).
        var tapeHostile = new TapeSaturationProcessor();
        Set(tapeHostile, "Wow/flutter", 100f);
        var hostileOutput = Process(tapeHostile, Tone(1000.0, 0.5, TestFrames));
        Set(tapeHostile, "Wow/flutter", float.NaN);
        var nanOutput = Process(tapeHostile, Tone(1000.0, 0.5, TestFrames));
        check("tape wow range",
            hostileOutput.All(float.IsFinite) && nanOutput.All(float.IsFinite) &&
            Rms(hostileOutput, AnalysisStart, AnalysisFrames) > 0.1,
            $"wow {Rms(hostileOutput, AnalysisStart, AnalysisFrames):0.###}, " +
            $"nan {Rms(nanOutput, AnalysisStart, AnalysisFrames):0.###}");

        // Changing the FFT size used to leave NAudio's buffers stale and threw
        // on the next block. The processor now swaps in a recreated effect.
        var pitchSwitch = new PitchShiftProcessor(PitchShiftProcessor.Id, "Pitch shift", 2048);
        var pitchSwitchTone = Tone(440.0, 0.2, TestFrames);
        var pitchBlock = new float[BlockFrames * Channels];
        bool pitchSwitchOk = true;
        void RunPitch()
        {
            for (int offset = 0; offset < TestFrames; offset += BlockFrames)
            {
                int count = Math.Min(BlockFrames, TestFrames - offset);
                Array.Copy(pitchSwitchTone, offset * Channels, pitchBlock, 0, count * Channels);
                try
                {
                    pitchSwitch.Process(pitchBlock.AsSpan(0, count * Channels), count);
                }
                catch
                {
                    pitchSwitchOk = false;
                    break;
                }
            }
        }

        RunPitch();
        Set(pitchSwitch, "Quality", 1f);
        RunPitch();
        check("pitch quality switch",
            pitchSwitchOk && pitchBlock.All(float.IsFinite) &&
            pitchSwitch.LatencySamples > 2048,
            $"latency {pitchSwitch.LatencySamples}, ok {pitchSwitchOk}");
    }
}

