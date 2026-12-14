using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using NAudio.Midi;
using NAudio.Wave;
using Ruse.App.Audio;


namespace Ruse.App;

internal sealed partial class WebShellController
{
    private bool TestRecorderFollowsDirectMaster()
    {
        string path = Path.Combine(
            Path.GetTempPath(), $"ruse-direct-policy-{Guid.NewGuid():N}.wav");
        var source = new SourceNode("Direct policy source", SourceKind.Tone);
        var output = OutputNode.CreateForTest(static (_, _) => { });
        output.EnableGraphEngine();
        var recorder = OutputNode.CreateForFile(path, AudioFileFormat.Wav16);
        recorder.RecorderMode = RecorderMode.On;
        bool oldDirect = _directMasterOutput;
        try
        {
            _graph.AddSource(source);
            _graph.AddOutputNode(output);
            _graph.AddOutputNode(recorder);
            _graph.Connect(source, output);
            _graph.Connect(source, recorder);
            _directMasterOutput = true;
            ApplyDirectOutputPolicy();
            return output.DirectGraphOutput && recorder.FollowGraphClock;
        }
        finally
        {
            _directMasterOutput = oldDirect;
            _graph.RemoveOutput(output, invalidateEngine: false);
            _graph.RemoveOutput(recorder, invalidateEngine: false);
            _graph.RemoveSource(source, invalidateEngine: false);
            ApplyDirectOutputPolicy();
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private void RunEngineSelfTests(SelfTestContext run, float[] tone, byte[] tapBytes)
    {
        bool autoRun = _graph.AutoRun;
        _graph.AutoRun = false;
        try
        {
            var tapSource = RegisterSource(
                new SourceNode("Tap test source", SourceKind.Application, 12345), 40, 480);
            var tapModifier = new ModifierNode("Tap test");
            var tap = new TranscriptionProcessor();
            tap.SetTapId(TranscriptionProcessor.NextTapId());
            tapModifier.Add(tap);
            _graph.AddModifier(tapModifier);
            _graph.ConnectSourceToModifier(tapSource.Source!, tapModifier);
            _graph.StartEngine();
            run.Check("standalone tap worker", _graph.TapWorkerCount == 1);
    
            tapSource.Source!.WriteTestSamples(tone);
            Thread.Sleep(200);
            int monitored = TranscriptionProcessor.ReadAvailable(tap.TapId, tapBytes);
            run.Check("standalone tap audio", monitored > 0);
            _graph.StopEngine();
    
            _graph.RemoveModifier(tapModifier);
            run.Check("tap worker cleanup", _graph.TapWorkerCount == 0);
            _graph.RemoveSource(tapSource.Source!);
            _nodes.Remove(tapSource.Id);
            TranscriptionProcessor.RemoveTap(tap.TapId);
        }
        finally
        {
            _graph.AutoRun = autoRun;
        }
    
        bool singlePassAutoRun = _graph.AutoRun;
        _graph.AutoRun = false;
        string singlePassPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"ruse-single-pass-{Guid.NewGuid():N}.wav");
        try
        {
            var singleSource = new SourceNode("Single-pass source", SourceKind.Application, 12345);
            _graph.AddSource(singleSource);
            var counter = new CountingSharedProcessor();
            var singleModifier = new ModifierNode("Single-pass chain");
            singleModifier.Add(counter);
            var singleSpectrum = new SpectrumProcessor();
            singleSpectrum.SetTapId(SpectrumProcessor.NextTapId());
            singleModifier.Add(singleSpectrum);
            _graph.AddModifier(singleModifier);
            _graph.ConnectSourceToModifier(singleSource, singleModifier);
            var singleOutput = _graph.AddOutputForFile(singlePassPath, AudioFileFormat.Wav16);
            _graph.ConnectModifierToOutput(singleModifier, singleOutput);
            _graph.StartEngine();
            singleOutput.Start();
    
            const int blocks = 60;
            var block = new float[240 * 2];
            for (int part = 0; part < blocks; part++)
            {
                for (int frame = 0; frame < 240; frame++)
                {
                    float value = (float)(0.3 * Math.Sin(
                        2 * Math.PI * 440 * (part * 240 + frame) / 48000.0));
                    block[frame * 2] = value;
                    block[frame * 2 + 1] = value;
                }
    
                singleSource.WriteTestSamples(block);
                Thread.Sleep(5);
            }
    
            Thread.Sleep(120);
            _graph.StopEngine();
            singleOutput.Stop();
    
            // A tap monitor used to run the shared processor twice. Use a
            // deterministic offline render so timing cannot affect the count.
            {
                var onceGraph = new AudioGraph { AutoRun = false };
                var onceSource = new SourceNode("Shared processor count", SourceKind.Application, 4242);
                var onceCounter = new CountingSharedProcessor();
                var onceModifier = new ModifierNode("Shared processor chain");
                onceModifier.Add(onceCounter);
                var onceSpectrum = new SpectrumProcessor();
                onceSpectrum.SetTapId(SpectrumProcessor.NextTapId());
                onceModifier.Add(onceSpectrum);
                onceGraph.AddSource(onceSource);
                onceGraph.AddModifier(onceModifier);
                var onceOutput = OutputNode.CreateForTest(static (_, _) => { });
                onceOutput.EnableGraphEngine();
                onceGraph.AddOutputNode(onceOutput);
                onceGraph.ConnectSourceToModifier(onceSource, onceModifier);
                onceGraph.ConnectModifierToOutput(onceModifier, onceOutput);
                var onceBlock = new float[240 * 2];
                Array.Fill(onceBlock, 0.1f);
                for (int i = 0; i < 60; i++)
                {
                    onceSource.WriteTestSamples(onceBlock);
                    onceGraph.RenderOfflineBlock();
                }
    
                run.Check($"shared processor runs once ({onceCounter.Calls}/60)", onceCounter.Calls == 60);
                onceGraph.Dispose();
                SpectrumProcessor.RemoveTap(onceSpectrum.TapId);
            }
    
            run.Check("single-pass recording",
                singleOutput.RecordedSeconds > 0.15 && string.IsNullOrEmpty(singleOutput.RecordingError));
    
            _graph.RemoveOutput(singleOutput);
            _graph.RemoveModifier(singleModifier);
            _graph.RemoveSource(singleSource);
            SpectrumProcessor.RemoveTap(singleSpectrum.TapId);
        }
        finally
        {
            _graph.AutoRun = singlePassAutoRun;
            try
            {
                if (System.IO.File.Exists(singlePassPath))
                {
                    System.IO.File.Delete(singlePassPath);
                }
            }
            catch
            {
            }
        }
    
        bool warningAutoRun = _graph.AutoRun;
        _graph.AutoRun = false;
        try
        {
            var warningSource = RegisterSource(
                new SourceNode("Duplicate warning source", SourceKind.Application, 12345), 40, 640);
            var warningOutput = RegisterOutput(
                OutputNode.CreateForTest(static (_, _) => { }), 360, 640);
            warningSource.SourceEndpointId = warningOutput.Output!.DeviceId;
            warningSource.SourceEndpointName = "Test output";
            ConnectEntries(warningSource, warningOutput, publish: false);
            var warnings = BuildGraphWarnings();
            run.Check("duplicate warning", warnings.Any(item =>
                item.SourceId == warningSource.Id && item.OutputId == warningOutput.Id));
            warningSource.SourceEndpointId = "different-endpoint";
            run.Check("different device ignored", !BuildGraphWarnings().Any(item =>
                item.SourceId == warningSource.Id && item.OutputId == warningOutput.Id));
            RemoveEntryInternal(warningSource.Id);
            RemoveEntryInternal(warningOutput.Id);
        }
        finally
        {
            _graph.AutoRun = warningAutoRun;
        }
    
        bool invalidNodeAutoRun = _graph.AutoRun;
        _graph.AutoRun = false;
        try
        {
            var invalidSource = RegisterSource(
                new SourceNode(
                    "Missing input device",
                    SourceKind.Device,
                    deviceId: "{0.0.1.00000000}.{00000000-0000-0000-0000-000000000000}"),
                40,
                700);
            var skippedNames = new List<string>();
            var savedWithoutInvalid = BuildPreset(skipped: skippedNames);
            run.Check("invalid device node skipped on save",
                savedWithoutInvalid.Sources.All(source => source.Id != invalidSource.Id) &&
                skippedNames.Count == 1 &&
                skippedNames[0] == invalidSource.Title);
            var missingFile = RegisterSource(new SourceNode("Missing file", SourceKind.File), 40, 760);
            missingFile.Source!.SetFile(
                Path.Combine(Path.GetTempPath(), $"ruse-missing-{Guid.NewGuid():N}.wav"),
                loop: false);
            var savedWithMissingFile = BuildPreset();
            run.Check("missing file node is kept on save",
                savedWithMissingFile.Sources.Any(source => source.Id == missingFile.Id));
            RemoveEntryInternal(missingFile.Id);
            RemoveEntryInternal(invalidSource.Id);
        }
        finally
        {
            _graph.AutoRun = invalidNodeAutoRun;
        }
    
        bool freezeAutoRun = _graph.AutoRun;
        _graph.AutoRun = false;
        string freezeInput = Path.Combine(Path.GetTempPath(), $"ruse-freeze-in-{Guid.NewGuid():N}.wav");
        string freezeOutput = Path.Combine(Path.GetTempPath(), $"ruse-freeze-out-{Guid.NewGuid():N}.wav");
        string freezeSourceId = "";
        string freezeModifierId = "";
        string freezeOutputId = "";
        string freezeSecondOutputId = "";
        try
        {
            using (var writer = new WaveFileWriter(freezeInput, new WaveFormat(48000, 16, 2)))
            {
                var toneSamples = new float[9600 * 2];
                for (int frame = 0; frame < 9600; frame++)
                {
                    float value = 0.3f * MathF.Sin(2f * MathF.PI * 440f * frame / 48000f);
                    toneSamples[frame * 2] = value;
                    toneSamples[frame * 2 + 1] = value;
                }
    
                writer.WriteSamples(toneSamples, 0, toneSamples.Length);
            }
    
            var freezeSource = RegisterSource(new SourceNode("Freeze self test", SourceKind.File), 40, 900);
            freezeSourceId = freezeSource.Id;
            freezeSource.Source!.SetFile(freezeInput, false);
            freezeSource.Source.Gain = 0.5f;
            var freezeModifier = new ModifierNode("Freeze self test chain");
            freezeModifier.Add(new GainProcessor { Gain = 0.5f });
            var freezeModifierEntry = RegisterModifier(freezeModifier, 40, 1000);
            freezeModifierId = freezeModifierEntry.Id;
            var freezeTarget = RegisterOutput(OutputNode.CreateForTest(static (_, _) => { }), 300, 1000);
            freezeOutputId = freezeTarget.Id;
            ConnectEntries(freezeSource, freezeModifierEntry, publish: false);
            ConnectEntries(freezeModifierEntry, freezeTarget, publish: false);
    
            var freezeBounce = BuildSourceFreezeGraph(freezeSource.Id, out _, out string freezeError);
            bool frozen = false;
            try
            {
                frozen = freezeBounce != null && freezeBounce.Render(freezeOutput, out freezeError);
            }
            finally
            {
                freezeBounce?.Dispose();
            }
    
            float freezePeak = 0;
            using (var reader = new AudioFileReader(freezeOutput))
            {
                var readBuffer = new float[4096];
                int read;
                while ((read = reader.Read(readBuffer.AsSpan())) > 0)
                {
                    for (int sample = 0; sample < read; sample++)
                    {
                        freezePeak = Math.Max(freezePeak, Math.Abs(readBuffer[sample]));
                    }
                }
            }
    
            run.Check("source freeze gain", freezePeak is > 0.12f and < 0.18f);
            run.Check("source freeze render", frozen &&
                File.Exists(freezeOutput) &&
                new FileInfo(freezeOutput).Length > 1000);
    
            var freezeSecondTarget = RegisterOutput(OutputNode.CreateForTest(static (_, _) => { }), 300, 1100);
            freezeSecondOutputId = freezeSecondTarget.Id;
            ConnectEntries(freezeModifierEntry, freezeSecondTarget, publish: false);
            var sharedFreeze = BuildSourceFreezeGraph(freezeSource.Id, out _, out _);
            sharedFreeze?.Dispose();
            run.Check("source freeze dedicated route", sharedFreeze == null);
        }
        finally
        {
            if (_nodes.ContainsKey(freezeSourceId)) RemoveEntryInternal(freezeSourceId);
            if (_nodes.ContainsKey(freezeModifierId)) RemoveEntryInternal(freezeModifierId);
            if (_nodes.ContainsKey(freezeOutputId)) RemoveEntryInternal(freezeOutputId);
            if (_nodes.ContainsKey(freezeSecondOutputId)) RemoveEntryInternal(freezeSecondOutputId);
            _graph.AutoRun = freezeAutoRun;
            try { if (File.Exists(freezeInput)) File.Delete(freezeInput); } catch { }
            try { if (File.Exists(freezeOutput)) File.Delete(freezeOutput); } catch { }
        }
    
        string cleanupFrozenPath = Path.Combine(Path.GetTempPath(), $"ruse-frozen-cleanup-{Guid.NewGuid():N}.wav");
        string cleanupFrozenSourceId = "";
        try
        {
            File.WriteAllBytes(cleanupFrozenPath, new byte[4096]);
            FrozenProxyStore.Track(cleanupFrozenPath);
            var cleanupFrozenSource = RegisterSource(new SourceNode("Frozen cleanup", SourceKind.File), 40, 1200);
            cleanupFrozenSourceId = cleanupFrozenSource.Id;
            cleanupFrozenSource.Source!.SetFile(cleanupFrozenPath, false);
            var cleanupFrozenSnapshot = CaptureNode(cleanupFrozenSource);
            RemoveEntryInternal(cleanupFrozenSource.Id);
            bool moved = !File.Exists(cleanupFrozenPath);
            var restoredFrozenSource = RestoreNodeSnapshot(cleanupFrozenSnapshot);
            bool restored = restoredFrozenSource != null && File.Exists(cleanupFrozenPath);
            if (restoredFrozenSource != null) RemoveEntryInternal(restoredFrozenSource.Id);
            run.Check("frozen proxy cleanup", moved && restored);
        }
        finally
        {
            if (_nodes.ContainsKey(cleanupFrozenSourceId)) RemoveEntryInternal(cleanupFrozenSourceId);
            FrozenProxyStore.Forget(cleanupFrozenPath);
            try { if (File.Exists(cleanupFrozenPath)) File.Delete(cleanupFrozenPath); } catch { }
        }
    
        bool nativeAutoRun = _graph.AutoRun;
        _graph.AutoRun = false;
        string nativeSourceId = "";
        string nativeOutputId = "";
        string nativeSecondSourceId = "";
        try
        {
            var nativeSource = RegisterSource(new SourceNode("Native toggle", SourceKind.Tone), 40, 1400);
            nativeSourceId = nativeSource.Id;
            nativeSource.Source!.Start();
            var nativeOutput = RegisterOutput(OutputNode.CreateForTest(static (_, _) => { }), 300, 1400);
            nativeOutputId = nativeOutput.Id;
            var nativeLink = ConnectEntries(nativeSource, nativeOutput, publish: false);
            SetLinkNative(nativeLink.Id, true);
            bool nativeEnabled = nativeLink.Native && nativeOutput.Output!.IsNativePassthrough &&
                nativeOutput.Output.NativeSource != null;
    
            var nativeSecondSource = RegisterSource(new SourceNode("Native toggle 2", SourceKind.Tone), 40, 1500);
            nativeSecondSourceId = nativeSecondSource.Id;
            nativeSecondSource.Source!.Start();
            ConnectEntries(nativeSecondSource, nativeOutput, publish: false);
            bool nativeAutoDisabled = !nativeLink.Native && !nativeOutput.Output!.IsNativePassthrough &&
                nativeOutput.Output.NativeSource == null;
            SetLinkNative(nativeLink.Id, false);
            bool nativeDisabled = !nativeLink.Native && !nativeOutput.Output!.IsNativePassthrough &&
                nativeOutput.Output.NativeSource == null;
            run.Check("native passthrough auto-disables on second route",
                nativeEnabled && nativeAutoDisabled && nativeDisabled);
    
        var metronomeSource = new SourceNode("Metronome self test", SourceKind.Tone);
        metronomeSource.SetMetronome(120f, 4);
        metronomeSource.Start();
        bool metronomeRunning = metronomeSource.IsRunning;
        metronomeSource.Stop();
        metronomeSource.Dispose();
        run.Check("timeline metronome source", metronomeRunning);
        }
        finally
        {
            if (_nodes.ContainsKey(nativeSourceId)) RemoveEntryInternal(nativeSourceId);
            if (_nodes.ContainsKey(nativeSecondSourceId)) RemoveEntryInternal(nativeSecondSourceId);
            if (_nodes.ContainsKey(nativeOutputId)) RemoveEntryInternal(nativeOutputId);
            _graph.AutoRun = nativeAutoRun;
        }
    
        string gateGuardSourceId = "";
        string gateGuardMetronomeId = "";
        string gateGuardModifierId = "";
        try
        {
            var gateGuardSource = RegisterSource(
                new SourceNode("Gate guard timeline", SourceKind.Timeline), 40, 1600);
            gateGuardSourceId = gateGuardSource.Id;
            gateGuardSource.Source!.TimelineGate = 0.75f;
            ApplyGeneratorGate(gateGuardSourceId, 0f);
            run.Check("generator gate ignores timeline sources",
                Math.Abs(gateGuardSource.Source.TimelineGate - 0.75f) < 1e-6f);
    
            var gateGuardMetronome = RegisterSource(
                new SourceNode("Gate guard metronome", SourceKind.Tone), 40, 1700);
            gateGuardMetronomeId = gateGuardMetronome.Id;
            gateGuardMetronome.Source!.SetMetronome(120f, 4);
            gateGuardMetronome.Source.TimelineGate = 1f;
            ApplyGeneratorGate(gateGuardMetronomeId, 0.25f);
            run.Check("generator gate applies to metronome nodes",
                Math.Abs(gateGuardMetronome.Source.TimelineGate - 0.25f) < 1e-6f);
    
            var gateGuardModifierNode = new ModifierNode("Gate guard instrument");
            gateGuardModifierNode.Add(new GainProcessor());
            var gateGuardModifier = RegisterModifier(gateGuardModifierNode, 40, 1750);
            gateGuardModifierId = gateGuardModifier.Id;
            ApplyGeneratorGate(gateGuardModifierId, 0.4f);
            run.Check("generator gate applies to modifier nodes",
                Math.Abs(gateGuardModifierNode.TimelineGate - 0.4f) < 1e-6f);
        }
        finally
        {
            if (_nodes.ContainsKey(gateGuardSourceId)) RemoveEntryInternal(gateGuardSourceId);
            if (_nodes.ContainsKey(gateGuardMetronomeId)) RemoveEntryInternal(gateGuardMetronomeId);
            if (_nodes.ContainsKey(gateGuardModifierId)) RemoveEntryInternal(gateGuardModifierId);
        }
    
        {
            var gateGraph = new AudioGraph { AutoRun = false };
            var gateSource = new SourceNode("Instrument gate test", SourceKind.Application, 4343);
            var gateNode = new ModifierNode("Instrument gate");
            gateNode.Add(new GainProcessor());
            var gateOutput = OutputNode.CreateForTest(static (_, _) => { });
            gateOutput.EnableGraphEngine();
            gateGraph.AddSource(gateSource);
            gateGraph.AddModifier(gateNode);
            gateGraph.AddOutputNode(gateOutput);
            gateGraph.ConnectSourceToModifier(gateSource, gateNode);
            gateGraph.ConnectModifierToOutput(gateNode, gateOutput);
    
            float observed = -1f;
            gateNode.MixObserver = (block, channels) =>
            {
                if (channels == 2 && block.Length > 0) observed = block[0];
            };
    
            var gateBlock = new float[240 * 2];
            Array.Fill(gateBlock, 0.5f);
            gateGraph.RenderOfflineBlock();
            gateNode.TimelineGate = 0.5f;
            for (int block = 0; block < 3; block++)
            {
                gateSource.WriteTestSamples(gateBlock);
                gateGraph.RenderOfflineBlock();
            }
            bool gated = Math.Abs(observed - 0.25f) < 1e-4f;
    
            gateNode.TimelineGate = 0f;
            for (int block = 0; block < 3; block++)
            {
                gateSource.WriteTestSamples(gateBlock);
                gateGraph.RenderOfflineBlock();
            }
            bool muted = Math.Abs(observed) < 1e-3f;
    
            run.Check("instrument gate and capture", gated && muted);
            gateNode.MixObserver = null;
            gateGraph.Dispose();
        }
    
        var outputMeterNode = new ModifierNode("Output meter test");
        outputMeterNode.UpdateOutputLevel(0.6f, 480);
        run.Check("modifier output level", outputMeterNode.OutputLevel >= 0.5f);

        var generatorLoop = new SourceNode("Generator loop test", SourceKind.Tone);
        generatorLoop.SetTone(440f, ToneWaveform.Sine, -18f);
        var generatorSamples = GeneratorLoopRenderer.Render(generatorLoop, 4800);
        run.Check("generator loop render", generatorSamples.Length == 9600 &&
            generatorSamples.Any(sample => Math.Abs(sample) > 0.001f));
    
        var sourceAutomation = SourceAutomationParameters(generatorLoop);
        sourceAutomation[0].Set(440f);
        run.Check("source automation parameters", sourceAutomation.Count >= 3 &&
            Math.Abs(generatorLoop.ToneFrequency - 440f) < 1f);
        generatorLoop.Dispose();
    }
}