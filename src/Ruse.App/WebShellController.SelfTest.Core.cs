using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using NAudio.Midi;
using NAudio.Wave;
using Ruse.App.Audio;


namespace Ruse.App;

internal sealed partial class WebShellController
{
    private (float[] Tone, byte[] TapBytes) RunCoreSelfTests(SelfTestContext run)
    {
        SubgraphLibrary.Load();

        const string groupTestKey = "selftest:group";
        MixerGroupBus.SetGain(groupTestKey, 0.5f);
        MixerGroupBus.SetMuted(groupTestKey, true);
        MixerGroupBus.SetSolo(groupTestKey, true);
        run.Check("output wave buffer", LatencySelfTest.TestOutputWaveBuffer());
        run.Check("output pump target", LatencySelfTest.TestOutputPumpTarget());
        run.Check("adaptive render headroom", LatencySelfTest.TestAdaptiveRenderHeadroom());
        run.Check("exclusive optimizer contract", LatencySelfTest.TestExclusiveOptimizerContract());
        run.Check("optimizer clock rate", LatencySelfTest.TestOptimizerClockRate());
        run.Check("recorder follows direct master", TestRecorderFollowsDirectMaster());
        run.Check("direct engine trim", LatencySelfTest.TestDirectEngineTrim());
        run.Check("elastic restart reset", LatencySelfTest.TestElasticRestartReset());
        run.Check("capture jitter buffer", LatencySelfTest.TestCaptureJitterBuffer());
    run.Check("capture buffer floor", LatencySelfTest.TestCaptureBufferFloor());
    run.Check("subscription overflow counter", LatencySelfTest.TestSubscriptionOverflowCounter());
    run.Check("file start sync window", LatencySelfTest.TestFileStartWindow());
        run.Check("ring frame alignment", LatencySelfTest.TestRingFrameAlignment());
    run.Check("subscription reset replaces ring", LatencySelfTest.TestSubscriptionResetReplacesRing());
        run.Check("output wave frame alignment", LatencySelfTest.TestOutputWaveFrameAlignment());
        run.Check("graph swap under load", LatencySelfTest.TestGraphSwapUnderLoad());
        run.Check("graph mutation/compile race", LatencySelfTest.TestGraphMutationCompileRace());
        run.Check("engine graph boundary fade", LatencySelfTest.TestEngineBlockBoundaryFade());
        run.Check("modifier fault recovery", LatencySelfTest.TestModifierFaultRecovery());
        run.Check("network packet reorder", LatencySelfTest.TestNetworkPacketReorder());
        run.Check("mixer node pan/mute/solo/crossfade/auto gain/width", LatencySelfTest.TestMixerNode());
        run.Check("mixer input delay", LatencySelfTest.TestMixerInputDelay());
        run.Check("output resampler zero delay", LatencySelfTest.TestOutputDriftResampler());
        run.Check("drift mode crossfade", LatencySelfTest.TestModeCrossfade());
        run.Check("timestamp capture tracker", LatencySelfTest.TestTimestampDriftTracker());
        run.Check("variable delay line", LatencySelfTest.TestVariableDelayLine());
        run.Check("mixer preset round-trip", LatencySelfTest.TestMixerPresetRoundTrip());
        run.Check("timeline markers, time signature and clip copy", LatencySelfTest.TestTimelineMarkersAndCopy());
        run.Check("timeline normalize, reverse and consolidate", LatencySelfTest.TestTimelineClipProcessing());
        var mixerSnapshotSource = RegisterModifier(
            new ModifierNode("Mixer snapshot")
            {
                IsMixer = true,
                MixerWidth = 0.25f,
                MixerAutoGain = true,
                MixerCrossfade = 0.75f,
            },
            0, 0, flavor: "mixer", subtitle: "Mixer");
        var mixerSnapshot = CaptureNode(mixerSnapshotSource);
        RemoveEntryInternal(mixerSnapshotSource.Id);
        var mixerRestored = RestoreNodeSnapshot(mixerSnapshot);
        run.Check("mixer node history snapshot",
            mixerRestored?.Modifier is
            {
                IsMixer: true,
                MixerAutoGain: true,
            } mixerRestoredModifier &&
            Math.Abs(mixerRestoredModifier.MixerWidth - 0.25f) < 1e-6f &&
            Math.Abs(mixerRestoredModifier.MixerCrossfade - 0.75f) < 1e-6f);
        if (mixerRestored != null)
        {
            RemoveEntryInternal(mixerRestored.Id);
        }
    
        var mixerSourceEntry = RegisterSource(new SourceNode("Mixer history source", SourceKind.Tone), 0, 0);
        var mixerEntry = AddMixer(0, 0);
        var mixerLink = ConnectEntries(mixerSourceEntry, mixerEntry);
        var linkIndexBefore = GetLinkIndex();
        run.Check("link index cache reuse", ReferenceEquals(linkIndexBefore, GetLinkIndex()));
        run.Check("link index includes connected input",
            linkIndexBefore.Incoming.TryGetValue(mixerEntry.Id, out var indexedInputs) &&
            indexedInputs.Any(link => link.Id == mixerLink.Id));
        mixerLink.Gain = 0.6f;
        mixerLink.Pan = 0.4f;
        mixerLink.DelayMs = 12f;
        mixerLink.Solo = true;
        mixerLink.BusB = true;
        mixerLink.Inverted = true;
        SyncMixerInput(mixerLink);
        var mixerLinkSnapshot = CloneLink(mixerLink);
        RemoveLinkInternal(mixerLink);
        var linkIndexAfterRemove = GetLinkIndex();
        run.Check("link index invalidates on remove",
            !ReferenceEquals(linkIndexBefore, linkIndexAfterRemove) &&
            (!linkIndexAfterRemove.Incoming.TryGetValue(mixerEntry.Id, out var removedInputs) ||
             removedInputs.All(link => link.Id != mixerLink.Id)));
        RestoreLink(mixerLinkSnapshot);
        var restoredMixerLink = _links.FirstOrDefault(link => link.Id == mixerLinkSnapshot.Id);
        run.Check("mixer link undo restores input settings",
            restoredMixerLink is { Pan: 0.4f, DelayMs: 12f, Solo: true, BusB: true, Inverted: true } &&
            mixerEntry.Modifier?.MixerSourceInputs.TryGetValue(mixerSourceEntry.Source!, out var restoredSettings) == true &&
            Math.Abs(restoredSettings.Pan - 0.4f) < 1e-6f &&
            Math.Abs(restoredSettings.DelayMs - 12f) < 1e-6f &&
            restoredSettings.Solo && restoredSettings.BusB && restoredSettings.Inverted);
        if (restoredMixerLink != null)
        {
            RemoveLinkInternal(restoredMixerLink);
        }
    
        RemoveEntryInternal(mixerSourceEntry.Id);
        RemoveEntryInternal(mixerEntry.Id);
        run.Check("mixer group solo audio", LatencySelfTest.TestMixerGroupSolo());
        run.Check("mixer output group solo", LatencySelfTest.TestMixerOutputGroupSolo());
        run.Check("mixer group bus",
            Math.Abs(MixerGroupBus.Gain(groupTestKey) - 0.5f) < 1e-6f &&
            MixerGroupBus.Muted(groupTestKey) && MixerGroupBus.Solo(groupTestKey));
        MixerGroupBus.Configure(null);
    
        run.Check("non-finite telemetry", Meter(float.NaN) == 0 &&
                                      Meter(float.PositiveInfinity) == 0 &&
                                      Finite(double.NegativeInfinity) == 0);
    
        var reusedMeter = new NodeTelemetryDto
        {
            Level = 1,
            Clipping = true,
            Spectrum = new[] { 1f, 2f },
            NoteName = "A4",
        };
        reusedMeter.Reset();
        run.Check("telemetry dto reset",
            reusedMeter.Level == 0 &&
            !reusedMeter.Clipping &&
            reusedMeter.Spectrum == null &&
            reusedMeter.NoteName == null &&
            Math.Abs(reusedMeter.MeterDbLeft + 60f) < 1e-6f);
    
        string nodeStateJson = JsonSerializer.Serialize(new NodeStateDto
        {
            Id = "node",
            Volume = 0.5f,
            Muted = true,
            GroupGain = 0.75f,
            GroupMuted = false,
            GroupSolo = true,
            Send = 0.25f,
            Parallel = true,
            Color = "",
            Accent = "#4F8DFF",
        }, _json);
        run.Check("node-state delta contract",
            nodeStateJson.Contains("\"volume\":0.5", StringComparison.Ordinal) &&
            nodeStateJson.Contains("\"muted\":true", StringComparison.Ordinal) &&
            nodeStateJson.Contains("\"groupGain\":0.75", StringComparison.Ordinal) &&
            nodeStateJson.Contains("\"groupMuted\":false", StringComparison.Ordinal) &&
            nodeStateJson.Contains("\"groupSolo\":true", StringComparison.Ordinal) &&
            nodeStateJson.Contains("\"send\":0.25", StringComparison.Ordinal) &&
            nodeStateJson.Contains("\"parallel\":true", StringComparison.Ordinal) &&
            !nodeStateJson.Contains("\"solo\"", StringComparison.Ordinal) &&
            !nodeStateJson.Contains("\"enabled\"", StringComparison.Ordinal));
    
        string mixerInputStateJson = JsonSerializer.Serialize(new MixerInputStateDto
        {
            MixerId = "mixer",
            Input = new MixerInputDto
            {
                LinkId = "link",
                Title = "Mic",
                Gain = 0.5f,
                Pan = -0.25f,
            },
        }, _json);
        run.Check("mixer-input-state delta contract",
            mixerInputStateJson.Contains("\"mixerId\":\"mixer\"", StringComparison.Ordinal) &&
            mixerInputStateJson.Contains("\"linkId\":\"link\"", StringComparison.Ordinal) &&
            mixerInputStateJson.Contains("\"input\":", StringComparison.Ordinal) &&
            !mixerInputStateJson.Contains("\"inputs\":", StringComparison.Ordinal));
    
        const int fftFrames = 4096;
        var fftTone = new float[fftFrames * 2];
        for (int frame = 0; frame < fftFrames; frame++)
        {
            float sample = 0.5f * MathF.Sin(2f * MathF.PI * 1000f * frame / 48000f);
            fftTone[frame * 2] = sample;
            fftTone[frame * 2 + 1] = sample;
        }
    
        var spectrum = new SpectrumProcessor();
        spectrum.SetTapId(SpectrumProcessor.NextTapId());
        spectrum.Process(fftTone, fftFrames);
        var bands = SpectrumProcessor.GetBands(spectrum.TapId);
        run.Check("spectrum tap", bands is { Length: 256 } &&
                              bands.Max() > -60f &&
                              SpectrumProcessor.GetPeakHz(spectrum.TapId) is > 900f and < 1100f);
        SpectrumProcessor.RemoveTap(spectrum.TapId);
    
        var highTone = new float[fftFrames * 2];
        for (int frame = 0; frame < fftFrames; frame++)
        {
            float sample = (float)(0.5 * Math.Sin(2.0 * Math.PI * 10000.0 * frame / 48000.0));
            highTone[frame * 2] = sample;
            highTone[frame * 2 + 1] = sample;
        }
    
        var highSpectrum = new SpectrumProcessor();
        highSpectrum.Parameters.First(parameter => parameter.Name == "Ceiling").Set(0f);
        highSpectrum.SetTapId(SpectrumProcessor.NextTapId());
        for (int block = 0; block < 6; block++)
        {
            highSpectrum.Process(highTone, fftFrames);
        }
    
        var highBands = SpectrumProcessor.GetBands(highSpectrum.TapId);
        int highBand = (int)Math.Floor(256 * Math.Log(10000.0 / 20.0) / Math.Log(1000.0));
        run.Check("spectrum high band", highBands is { Length: 256 } &&
                                    Enumerable.Range(highBand - 1, 3)
                                        .Max(index => highBands[index]) > -12f);
        SpectrumProcessor.RemoveTap(highSpectrum.TapId);
    
        var spectrogram = new SpectrogramProcessor();
        spectrogram.Parameters.First(parameter => parameter.Name == "History").Set(2f);
        spectrogram.SetTapId(SpectrogramProcessor.NextTapId());
        spectrogram.Process(fftTone, fftFrames);
        var columns = SpectrogramProcessor.GetColumns(spectrogram.TapId);
        run.Check("spectrogram tap", columns is { Length: 512 * 256 } &&
                                 SpectrogramProcessor.GetCapacity(spectrogram.TapId) == 512 &&
                                 columns.Any(value => value > 0));
        SpectrogramProcessor.RemoveTap(spectrogram.TapId);

        var qualitySpectrogram = new SpectrogramProcessor();
        qualitySpectrogram.Parameters.First(parameter => parameter.Name == "Quality").Set(2f);
        qualitySpectrogram.SetTapId(SpectrogramProcessor.NextTapId());
        var qualityTone = new float[16384 * 2];
        for (int frame = 0; frame < 16384; frame++)
        {
            float sample = 0.2f * MathF.Sin(2f * MathF.PI * 1000f * frame / 48000f);
            qualityTone[frame * 2] = sample;
            qualityTone[frame * 2 + 1] = sample;
        }

        qualitySpectrogram.Process(qualityTone, 16384);
        var qualityColumns = SpectrogramProcessor.GetColumns(qualitySpectrogram.TapId);
        int qualityBands = SpectrogramProcessor.GetBands(qualitySpectrogram.TapId);
        double qualityWindow = SpectrogramProcessor.GetWindowSeconds(qualitySpectrogram.TapId);
        run.Check("spectrogram quality modes",
            qualityBands == 1024 &&
            qualityColumns is { Length: SpectrogramProcessor.Columns * 1024 } &&
            qualityColumns.Any(value => value > 0) &&
            qualityWindow > 10.5 && qualityWindow < 11.0);
        SpectrogramProcessor.RemoveTap(qualitySpectrogram.TapId);

        var waveform = new WaveformProcessor();
        waveform.SetTapId(WaveformProcessor.NextTapId());
        waveform.Process(fftTone, fftFrames);
        var waveformReading = WaveformProcessor.GetReading(waveform.TapId, WaveformProcessor.TriggerRising);
        run.Check("waveform tap", waveformReading is { } wave &&
                              wave.Samples.Length == WaveformProcessor.SampleCount &&
                              wave.Peak is > 0.45f and < 0.55f &&
                              Math.Abs(wave.Samples[0]) < 0.07f &&
                              wave.Samples[1] > wave.Samples[0]);
        WaveformProcessor.RemoveTap(waveform.TapId);
    
        var dbMeter = new DbMeterProcessor();
        dbMeter.SetTapId(DbMeterProcessor.NextTapId());
        var quiet = new float[480 * 2];
        for (int block = 0; block < 160; block++)
        {
            for (int frame = 0; frame < 480; frame++)
            {
                float sample = 0.0005f * MathF.Sin(2f * MathF.PI * 1000f * frame / 48000f);
                quiet[frame * 2] = sample;
                quiet[frame * 2 + 1] = sample;
            }
    
            dbMeter.Process(quiet, 480);
        }
    
        float lowDb = DbMeterProcessor.GetDb(dbMeter.TapId);
        Array.Clear(quiet);
        for (int block = 0; block < 80; block++) dbMeter.Process(quiet, 480);
        float silentDb = DbMeterProcessor.GetDb(dbMeter.TapId);
        run.Check("db meter low signal", lowDb is > -90f and < -45f && silentDb < lowDb);
        DbMeterProcessor.RemoveTap(dbMeter.TapId);
    
        var stereoMeter = new DbMeterProcessor();
        stereoMeter.SetTapId(DbMeterProcessor.NextTapId());
        var stereoBlock = new float[480 * 2];
        for (int frame = 0; frame < 480; frame++)
        {
            stereoBlock[frame * 2] = 0.4f;
            stereoBlock[frame * 2 + 1] = 0.02f;
        }
    
        for (int block = 0; block < 20; block++)
        {
            stereoMeter.Process(stereoBlock, 480);
        }
    
        run.Check("db meter stereo",
            DbMeterProcessor.GetDbLeft(stereoMeter.TapId) >
            DbMeterProcessor.GetDbRight(stereoMeter.TapId) + 6f &&
            DbMeterProcessor.GetPeakDbLeft(stereoMeter.TapId) >
            DbMeterProcessor.GetPeakDbRight(stereoMeter.TapId) + 6f);
        DbMeterProcessor.RemoveTap(stereoMeter.TapId);
    
        var loudness = new LoudnessProcessor();
        loudness.SetTapId(LoudnessProcessor.NextTapId());
        var loudnessBlock = new float[480 * 2];
        for (int frame = 0; frame < 480; frame++)
        {
            float sample = 0.25f * MathF.Sin(2f * MathF.PI * 1000f * frame / 48000f);
            loudnessBlock[frame * 2] = sample;
            loudnessBlock[frame * 2 + 1] = sample;
        }
    
        for (int block = 0; block < 160; block++)
        {
            loudness.Process(loudnessBlock, 480);
        }
    
        run.Check("loudness tap",
            LoudnessProcessor.GetMomentaryLufs(loudness.TapId) > -40f &&
            LoudnessProcessor.GetIntegratedLufs(loudness.TapId) > -40f &&
            LoudnessProcessor.GetTruePeakDb(loudness.TapId) > -12f);
        LoudnessProcessor.RemoveTap(loudness.TapId);
        run.Check("loudness tap cleanup",
            LoudnessProcessor.GetMomentaryLufs(loudness.TapId) <= -119f);
    
        var transcriber = new TranscriptionProcessor();
        transcriber.SetTapId(TranscriptionProcessor.NextTapId());
        const int toneFrames = 480;
        var tone = new float[toneFrames * 2];
        for (int frame = 0; frame < toneFrames; frame++)
        {
            float sample = 0.5f * MathF.Sin(2f * MathF.PI * 1000f * frame / 48000f);
            tone[frame * 2] = sample;
            tone[frame * 2 + 1] = sample;
        }
    
        transcriber.Process(tone, toneFrames);
        var tapBytes = new byte[4096];
        int tapRead = TranscriptionProcessor.ReadAvailable(transcriber.TapId, tapBytes);
        run.Check("transcriber resample", tapRead == 320 &&
                                      TranscriptionProcessor.GetLevel(transcriber.TapId) > 0.1f &&
                                      TranscriptionProcessor.GetLastAudioTick(transcriber.TapId) > 0);
        TranscriptionProcessor.RemoveTap(transcriber.TapId);
    
        var translator = new TranslatorProcessor();
        translator.SetTapId(TranscriptionProcessor.NextTapId());
        translator.Process(tone, toneFrames);
        int translatorTapRead = TranscriptionProcessor.ReadAvailable(translator.TapId, tapBytes);
        run.Check("translator resample", translatorTapRead == 320 &&
                                     TranscriptionProcessor.GetLevel(translator.TapId) > 0.1f);
        TranscriptionProcessor.RemoveTap(translator.TapId);
    
        run.Check("translator catalog",
            AudioProcessorCatalog.Find(TranslatorProcessor.Id) != null &&
            TranslationLanguages.Normalize("pt-br") == "pt-BR" &&
            TranslationLanguages.Normalize("unknown") == TranslationLanguages.DefaultCode &&
            TranslationLanguages.NeedsModel("pt-BR") &&
            !TranslationLanguages.NeedsModel("en"));
    
        run.Check("translation model catalog",
            TranslationModels.All.Count >= 3 &&
            TranslationModels.Find(TranslationModels.DefaultId) != null &&
            TranslationModels.All.All(model => model.Url.EndsWith(".gguf", StringComparison.Ordinal)) &&
            TranslationModels.All.All(model => model.License == "Apache-2.0") &&
            TranslationModels.FormatSize(600L * 1024 * 1024).Contains("MB"));
    
        var retarget = new SourceNode("App retarget", SourceKind.Application, 111);
        retarget.RetargetApplication(222, "testapp");
        run.Check("app retarget", retarget.ProcessId == 222 && retarget.ProcessName == "testapp");
        retarget.Dispose();

        bool keepsLiveApp = !ApplicationProcessResolver.CanRetarget(
            111, 222, pid => pid == 111);
        bool acceptsReplacementApp = ApplicationProcessResolver.CanRetarget(
            111, 222, _ => false);
        bool ignoresSameApp = !ApplicationProcessResolver.CanRetarget(
            111, 111, _ => false);
        bool ignoresMissingReplacement = !ApplicationProcessResolver.CanRetarget(
            null, 0, _ => false);
        run.Check("app process resolver keeps live pid", keepsLiveApp);
        run.Check("app process resolver finds replacement", acceptsReplacementApp);
        run.Check("app process resolver ignores same pid", ignoresSameApp);
        run.Check("app process resolver ignores missing process", ignoresMissingReplacement);
        run.Check("app process resolver sees own process",
            ApplicationProcessResolver.IsAlive((uint)Environment.ProcessId) &&
            string.Equals(
                ApplicationProcessResolver.GetProcessName((uint)Environment.ProcessId),
                Process.GetCurrentProcess().ProcessName,
                StringComparison.OrdinalIgnoreCase));
    
        run.Check("speech model catalog", TranscriptionModels.All.Count >= 8 &&
                                      TranscriptionModels.Find(TranscriptionModels.DefaultId) != null &&
                                      TranscriptionModels.All.All(model => !string.IsNullOrEmpty(model.Tier)) &&
                                      TranscriptionModels.All.Any(model => model.Tier == "Base") &&
                                      TranscriptionModels.All.Any(model => model.Tier == "Small") &&
                                      TranscriptionModels.All.Any(model => model.Tier == "Large") &&
                                      TranscriptionModels.All.All(model => model.Url.EndsWith(".bin", StringComparison.Ordinal)) &&
                                      TranscriptionModels.All.All(model => model.Note?.Contains("MIT", StringComparison.Ordinal) == true) &&
                                      TranscriptionModels.FormatSize(40L * 1024 * 1024).Contains("MB"));
    
        var sentenceCues = SentenceSplitter.Split("Hello world. How are you?", 1, 3);
        var srt = SubtitleExporter.Srt(sentenceCues);
        var vtt = SubtitleExporter.Vtt(sentenceCues);
        run.Check("sentence segmentation",
            sentenceCues.Count == 2 &&
            sentenceCues[0].Text == "Hello world." &&
            sentenceCues[0].StartSeconds == 1 &&
            sentenceCues[1].EndSeconds == 3);
        run.Check("subtitle export",
            srt.Contains("00:00:01,000 --> 00:00:02,000", StringComparison.Ordinal) &&
            srt.Contains("Hello world.", StringComparison.Ordinal) &&
            vtt.StartsWith("WEBVTT", StringComparison.Ordinal) &&
            vtt.Contains("00:00:01.000 --> 00:00:02.000", StringComparison.Ordinal));
    
        var clauses = SpeechText.Clauses(
            "Hello, world. This is a longer clause, with a comma, and another clause that should be short enough for streaming.");
        run.Check("speech clause splitting",
            clauses.Count >= 3 && clauses.All(clause => clause.Length <= 110));
    
        var ttsClauses = SpeechText.TtsClauses(
            "This is the first part of a deliberately long spoken sentence, with several " +
            "commas, and enough words to require more than one chunk while still sounding natural.");
        run.Check("tts fast-start chunking",
            ttsClauses.Count > 1 &&
            ttsClauses[0].Length <= 48 &&
            ttsClauses.All(clause => clause.Length <= 140));
        var shortTts = SpeechText.TtsClauses("Short sentence.");
        run.Check("tts short text stays whole",
            shortTts.Count == 1 && shortTts[0] == "Short sentence.");
    
        run.Check("speech language detection",
            SpeechLanguage.Detect("Olá, como você está?") == "pt" &&
            SpeechLanguage.Detect("The quick brown fox jumps over the lazy dog.") == "en" &&
            SpeechLanguage.Detect("Hola, ¿cómo estás?") == "es" &&
            SpeechLanguage.Detect("こんにちは世界") == "ja");
        run.Check("Kokoro Portuguese voices",
            TtsModels.KokoroStreamingVoices.Contains("pf_dora") &&
            TtsModels.KokoroStreamingVoices.Contains("pm_alex"));
        run.Check("speech language model support",
            SpeechLanguage.IsSupported("supertonic", "pt") &&
            SpeechLanguage.IsSupported("kokoro-sharp", "pt") &&
            !SpeechLanguage.IsSupported("piper", "pt") &&
            !SpeechLanguage.IsSupported("kokoro-sharp", "ko") &&
            SpeechLanguage.SupportedFor("supertonic").Contains("pt"));
        run.Check("default TTS uses a permissive model",
            TtsModels.DefaultId == "kokoro-streaming" &&
            TtsModels.Find(TtsModels.DefaultId)?.License.Contains("MIT", StringComparison.Ordinal) == true);
    
        var cjkCues = SentenceSplitter.Split("你好。世界！", 0, 2);
        var cjkClauses = SpeechText.Clauses("你好。世界！");
        run.Check("CJK sentence segmentation",
            cjkCues.Count == 2 &&
            cjkCues[0].Text == "你好。" &&
            cjkCues[1].Text == "世界！" &&
            cjkClauses.Count == 2);
    
        run.Check("transcript hallucination filter",
            TranscriptFilter.IsLikelyHallucination("[Music]", 0f, 1f) &&
            TranscriptFilter.IsLikelyHallucination("hello", 0.9f, 0.2f) &&
            TranscriptFilter.IsLikelyHallucination(
                "thank you thank you thank you thank you thank you thank you " +
                "thank you thank you thank you thank you thank you thank you", 0f, 1f) &&
            !TranscriptFilter.IsLikelyHallucination(
                "Hello world, this is a normal sentence.", 0.1f, 0.9f));
    
        run.Check("streaming tts catalog",
            TtsModels.All.Any(model => model.Family == "kokoro-sharp") &&
            TtsModels.All.Any(model => model.Family == "piper"));
        run.Check("Pocket and Kitten TTS catalog",
            TtsModels.Find("pocket-tts-en")?.Family == "pocket" &&
            TtsModels.Find("pocket-tts-en")?.Voices.Any(voice => voice.StartsWith("Bria", StringComparison.Ordinal)) == true &&
            TtsModels.Find("kitten-nano-en-v0_8")?.Family == "kitten" &&
            TtsModels.Find("kitten-nano-en-v0_8")?.ExtraFiles?.Count == 1 &&
            SpeechLanguage.IsSupported("pocket", "en") &&
            SpeechLanguage.IsSupported("kitten", "en") &&
            !SpeechLanguage.IsSupported("pocket", "pt"));
        run.Check("compressed export formats",
            AudioFileFormats.All.Any(format => format.Format == AudioFileFormat.Aac) &&
            AudioFileFormats.All.Any(format => format.Format == AudioFileFormat.Wma) &&
            AudioFileFormats.Get(AudioFileFormat.Aac).Extension == "m4a" &&
            AudioFileFormats.SupportsSampleRate(AudioFileFormat.Wma, 48_000) &&
            !AudioFileFormats.SupportsSampleRate(AudioFileFormat.Aac, 96_000));
    
        run.Check("effect catalog defers probes", _effectParameterCache == null);
        RefreshEffectsAndChains();
        run.Check("effect catalog lists effects without probes",
            _catalog.Effects.Count > 10 &&
            _catalog.Effects.All(item => item.Parameters.Count == 0));
        var effectProbe = BuildEffectParameterCatalog(new[] { GainProcessor.Id });
        run.Check("effect parameter catalog builds on demand",
            effectProbe.TryGetValue(GainProcessor.Id, out var gainParameters) &&
            gainParameters.Count > 0);
        run.Check("VST3 scan starts deferred", !_vst3ScanRequested);
    
        int resampledFrames = 0;
        var resampler = new MonoToStereo48k(24000, (_, frames) => resampledFrames += frames);
        resampler.Push(new float[240]);
        resampler.Flush();
        run.Check("tts pcm resample", resampledFrames >= 470);
    
        var chunker = new SpeechChunker();
        var vadSamples = new float[16000 * 5];
        for (int i = 0; i < 16000 * 2; i++)
        {
            vadSamples[i] = 0.05f * MathF.Sin(2f * MathF.PI * 180f * i / 16000f);
        }
    
        bool vadCut = chunker.Add(vadSamples, out var vadChunk, out double vadStart);
        run.Check("vad chunking",
            vadCut &&
            vadChunk.Length >= 16000 * 2 &&
            Math.Abs(vadStart) < 0.001);
    
        int segmentedTap = TranscriptionProcessor.NextTapId();
        TranscriptionProcessor.EnsureTap(segmentedTap);
        try
        {
            var segmentInput = new float[48000 * 3 * 2];
            for (int frame = 0; frame < 48000 * 2; frame++)
            {
                float sample = 0.05f * MathF.Sin(2f * MathF.PI * 180f * frame / 48000f);
                segmentInput[frame * 2] = sample;
                segmentInput[frame * 2 + 1] = sample;
            }
    
            TranscriptionProcessor.WriteTap(segmentedTap, segmentInput, 48000 * 3);
            using var segmenter = new VadSegmenter(segmentedTap, silero: null);
            bool segmentStarted = false;
            segmenter.SpeechStarted += () => segmentStarted = true;
            using var segmentCancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var segment = segmenter.ReadAsync(segmentCancel.Token).GetAwaiter().GetResult();
            run.Check("endpointed speech segment",
                segmentStarted && segment != null && segment.Samples.Length >= 16000 * 2);
        }
        finally
        {
            TranscriptionProcessor.RemoveTap(segmentedTap);
        }

        int idleTap = TranscriptionProcessor.NextTapId();
        TranscriptionProcessor.EnsureTap(idleTap);
        try
        {
            // A source that stops without a trailing silence frame must still
            // commit the in-progress speech segment instead of waiting forever.
            var idleInput = new float[48000 * 2];
            for (int frame = 0; frame < 48000; frame++)
            {
                float sample = 0.05f * MathF.Sin(2f * MathF.PI * 180f * frame / 48000f);
                idleInput[frame * 2] = sample;
                idleInput[frame * 2 + 1] = sample;
            }

            TranscriptionProcessor.WriteTap(idleTap, idleInput, 48000);
            using var idleSegmenter = new VadSegmenter(idleTap, silero: null);
            using var idleCancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            // Run off the UI thread: ReadAsync awaits the tap and would
            // otherwise deadlock this synchronous self-test.
            var idleSegment = Task.Run(async () =>
                await idleSegmenter.ReadAsync(idleCancel.Token)).GetAwaiter().GetResult();
            run.Check("vad idle flush",
                idleSegment != null && idleSegment.Samples.Length >= 16000 / 2);
        }
        finally
        {
            TranscriptionProcessor.RemoveTap(idleTap);
        }

        int shortPauseTap = TranscriptionProcessor.NextTapId();
        TranscriptionProcessor.EnsureTap(shortPauseTap);
        try
        {
            // 2 s speech, 200 ms pause, 2 s speech. A short pause must commit
            // the first phrase instead of waiting for the 500 ms fallback.
            const int shortPauseFrames = (48000 * 4) + 9600;
            var shortPauseInput = new float[shortPauseFrames * 2];
            for (int frame = 0; frame < shortPauseFrames; frame++)
            {
                float sample = frame is >= 96000 and < 105600
                    ? 0f
                    : 0.05f * MathF.Sin(2f * MathF.PI * 180f * frame / 48000f);
                shortPauseInput[frame * 2] = sample;
                shortPauseInput[frame * 2 + 1] = sample;
            }

            TranscriptionProcessor.WriteTap(shortPauseTap, shortPauseInput, shortPauseFrames);
            using var shortPauseSegmenter = new VadSegmenter(shortPauseTap, silero: null);
            using var shortPauseCancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var shortPauseSegment = Task.Run(async () =>
                await shortPauseSegmenter.ReadAsync(shortPauseCancel.Token)).GetAwaiter().GetResult();
            run.Check("vad short pause",
                shortPauseSegment != null &&
                shortPauseSegment.Samples.Length > 16000 &&
                shortPauseSegment.Samples.Length < 16000 * 3);
        }
        finally
        {
            TranscriptionProcessor.RemoveTap(shortPauseTap);
        }
    
        float vadProbability = -1f;
        using (var silero = SileroVad.TryCreate())
        {
            if (silero != null)
            {
                var frame = new float[SileroVad.WindowSamples];
                for (int block = 0; block < 8; block++)
                {
                    for (int i = 0; i < frame.Length; i++)
                    {
                        int n = (block * frame.Length) + i;
                        float envelope = 0.5f + (0.5f * MathF.Sin(
                            2f * MathF.PI * 4f * n / SileroVad.SampleRate));
                        frame[i] = 0.15f * envelope * (
                            MathF.Sin(2f * MathF.PI * 180f * n / SileroVad.SampleRate) +
                            (0.5f * MathF.Sin(2f * MathF.PI * 360f * n / SileroVad.SampleRate)));
                    }

                    vadProbability = Math.Max(vadProbability, silero.Process(frame));
                }
            }
    
            run.Check("silero vad model",
                silero != null && float.IsFinite(vadProbability) &&
                vadProbability >= 0f && vadProbability <= 1f);
        }
    
        var quietChunker = new SpeechChunker();
        var quietSamples = new float[16000 * 7];
        for (int i = 0; i < quietSamples.Length; i++)
        {
            quietSamples[i] = 0.00015f * MathF.Sin(2f * MathF.PI * 180f * i / 16000f);
        }
    
        bool quietCut = quietChunker.Add(quietSamples, out var quietChunk, out _);
        SpeechAudio.Normalize(quietChunk);
        run.Check("quiet speech chunking",
            quietCut && quietChunk.Length >= 16000 * 6 && quietChunk.Max(MathF.Abs) > 0.01f);
    
        string fileTestPath = Path.Combine(Path.GetTempPath(), $"ruse-file-test-{Guid.NewGuid():N}.wav");
        bool fileTransportOk = false;
        try
        {
            using (var writer = new WaveFileWriter(fileTestPath, new WaveFormat(48000, 16, 2)))
            {
                var seconds = new byte[48000 * 2 * 2];
                for (int i = 0; i < 48000; i++)
                {
                    short sample = (short)(8000 * Math.Sin(2 * Math.PI * 220 * i / 48000.0));
                    seconds[i * 4] = (byte)sample;
                    seconds[i * 4 + 1] = (byte)(sample >> 8);
                    seconds[i * 4 + 2] = (byte)sample;
                    seconds[i * 4 + 3] = (byte)(sample >> 8);
                }
    
                writer.Write(seconds, 0, seconds.Length);
                writer.Write(seconds, 0, seconds.Length);
            }
    
            using var file = new AudioFileCapture(fileTestPath, loop: false);
            var fileSource = new SourceNode("File test", SourceKind.File);
            fileSource.SetFile(fileTestPath, loop: false);
            file.Start();
            Thread.Sleep(300);
            file.Pause();
            float pausedPosition = file.PositionSeconds;
            Thread.Sleep(200);
            bool pausedStable = Math.Abs(file.PositionSeconds - pausedPosition) < 0.08f;
            file.Seek(1.0);
            Thread.Sleep(80);
            file.Resume();
            Thread.Sleep(250);
            fileTransportOk = file.DurationSeconds >= 1.9 &&
                              pausedStable &&
                              file.PositionSeconds >= 1.05f &&
                              Math.Abs(fileSource.FileDurationSeconds - file.DurationSeconds) < 0.05;
            file.Stop();
            fileSource.Dispose();
            int detectedRoot = SampleNoteDetector.DetectRootMidi(fileTestPath, out float detectedConfidence);
            run.Check("sample root note detection",
                detectedRoot == 57 && detectedConfidence >= 0.4f);
        }
        catch
        {
            fileTransportOk = false;
        }
        finally
        {
            try { File.Delete(fileTestPath); } catch { }
        }
    
        run.Check("file player transport", fileTransportOk);

        IReadOnlySet<string> groupPlay = new HashSet<string> { "a" };
        run.Check("routing respects file autoplay",
            !ShouldAutostartFile("a", null, fileAutoplay: false) &&
            ShouldAutostartFile("a", null, fileAutoplay: true) &&
            ShouldAutostartFile("a", groupPlay, fileAutoplay: false) &&
            !ShouldAutostartFile("b", groupPlay, fileAutoplay: false));

        var lrcLines = LrcParser.Parse(
            "[ar:Queen]\n[offset:100]\n[00:01.50]Hello\n[00:02.00][00:03.00]World\n", 50);
        run.Check("lrc parser",
            lrcLines.Count == 3 &&
            lrcLines[0].StartMs == 1650 &&
            lrcLines[1].StartMs == 2150 &&
            lrcLines[1].EndMs == 3150 &&
            lrcLines[2].Text == "World");

        var enhancedLrc = LrcParser.Parse(
            "[00:01.00]<00:01.00>Hello <00:02.00>world\n[00:03.00]Next\n");
        run.Check("lrc word timing",
            enhancedLrc.Count == 2 &&
            enhancedLrc[0].Text == "Hello world" &&
            enhancedLrc[0].Words is { Count: 2 } enhancedWords &&
            enhancedWords[0].StartMs == 1000 &&
            enhancedWords[1].StartMs == 2000 &&
            enhancedWords[1].EndMs == 3000);

        var lyricsFile = LyricsFileParser.Parse(
            "version: '1.0'\n" +
            "metadata:\n" +
            "  title: Hello\n" +
            "lines:\n" +
            "- text: Hello world\n" +
            "  start_ms: 1000\n" +
            "  end_ms: 3000\n" +
            "  words:\n" +
            "  - text: 'Hello '\n" +
            "    start_ms: 1000\n" +
            "  - text: world\n" +
            "    start_ms: 2000\n", 50);
        run.Check("lyricsfile word timing",
            lyricsFile.Count == 1 &&
            lyricsFile[0].StartMs == 1050 &&
            lyricsFile[0].Words is { Count: 2 } yamlWords &&
            yamlWords[0].Text == "Hello " &&
            yamlWords[1].StartMs == 2050 &&
            yamlWords[1].EndMs == 3050);

        var stemMetadata = LyricsService.DescribeForTest(
            Path.Combine(Path.GetTempPath(), "Queen - Bohemian Rhapsody", "Karaoke.wav"), 355);
        run.Check("lyrics stem metadata",
            stemMetadata.Artist == "Queen" &&
            stemMetadata.Title == "Bohemian Rhapsody" &&
            Math.Abs(stemMetadata.DurationSeconds - 355) < 0.01);

        string lyricsRoot = Path.Combine(
            Path.GetTempPath(), "ruse-lyrics-local-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(lyricsRoot);
            string audioPath = Path.Combine(lyricsRoot, "Queen - Local Song.flac");
            string lrcPath = Path.Combine(lyricsRoot, "Queen - Local Song.lrc");
            File.WriteAllText(lrcPath, "[00:01.00]Local line\n");
            LyricsState? localLyrics = LyricsService.FindLocalForTest(
                "local", audioPath, 120);
            run.Check("lyrics local sidecar",
                localLyrics is { Status: "synced" } &&
                localLyrics.Lines.Count == 1 &&
                localLyrics.Lines[0].Text == "Local line" &&
                localLyrics.Provider?.StartsWith("Local", StringComparison.Ordinal) == true);

            string stemRoot = Path.Combine(lyricsRoot, "Queen - Local Song");
            Directory.CreateDirectory(stemRoot);
            var metadata = new StemMetadata
            {
                Title = "Local Song",
                Artist = "Queen",
                Album = "Local Album",
                DurationSeconds = 120,
                SourceFile = audioPath,
            };
            metadata.Write(stemRoot);
            LyricsMetadata recognized = LyricsService.DescribeForTest(
                Path.Combine(stemRoot, "Karaoke.wav"), 0);
            run.Check("stem metadata recognition",
                recognized.Artist == "Queen" &&
                recognized.Title == "Local Song" &&
                recognized.Album == "Local Album" &&
                Math.Abs(recognized.DurationSeconds - 120) < 0.01);

            LyricsState? stemLyrics = LyricsService.FindLocalForTest(
                "stem", Path.Combine(stemRoot, "Karaoke.wav"), 0);
            run.Check("stem lyrics from source sidecar",
                stemLyrics is { Status: "synced" } &&
                stemLyrics.Lines.Count == 1 &&
                stemLyrics.Lines[0].Text == "Local line");
        }
        finally
        {
            try
            {
                Directory.Delete(lyricsRoot, recursive: true);
            }
            catch
            {
            }
        }
    
        var fileNoteSource = new SourceNode("File note test", SourceKind.File);
        fileNoteSource.SetFileNote(60, 72, 25);
        fileNoteSource.SetFileTapeMode(true);
        run.Check("file player note transpose",
            fileNoteSource.FileRootNote == 60 &&
            fileNoteSource.FileTargetNote == 72 &&
            Math.Abs(fileNoteSource.FilePitchCents - 25f) < 0.01f &&
            Math.Abs(fileNoteSource.FilePitchSemitones - 12.25f) < 0.01f &&
            fileNoteSource.FileTapeMode);
        fileNoteSource.Dispose();
    return (tone, tapBytes);
    }
}