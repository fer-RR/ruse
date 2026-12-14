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
    private void RunMidiSelfTests(SelfTestContext run)
    {
        var midiModifier = new ModifierNode("MIDI test");
        var midiGain = new GainProcessor();
        midiModifier.Add(midiGain);
        var midiEntry = RegisterModifier(midiModifier, 0, 0);
        _midiLearnTarget = new MidiLearnTarget(midiEntry.Id, 0, 0);
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.ControlChange, 7, 127));
        bool midiBound = _midiBindings.Any(binding =>
            binding.NodeId == midiEntry.Id && binding.Kind == MidiInputKind.ControlChange && binding.Number == 7);
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.ControlChange, 7, 0));
        bool midiApplied = midiGain.Gain < 0.01f;
        _midiLearnTarget = new MidiLearnTarget(midiEntry.Id, 0, 0);
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.PitchBend, 0, 16383));
        bool bendBound = _midiBindings.Any(binding =>
            binding.NodeId == midiEntry.Id && binding.Kind == MidiInputKind.PitchBend);
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.PitchBend, 0, 0));
        bool bendApplied = midiGain.Gain < 0.01f;
        _midiLearnTarget = new MidiLearnTarget(midiEntry.Id, 0, 0);
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.ControlChange, 99, 1));
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.ControlChange, 98, 2));
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.ControlChange, 6, 127));
        bool nrpnBound = _midiBindings.Any(binding =>
            binding.NodeId == midiEntry.Id &&
            binding.Kind == MidiInputKind.Nrpn &&
            binding.Number == ((1 << 7) | 2));
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.ControlChange, 6, 0));
        bool nrpnApplied = midiGain.Gain < 0.01f;
        _nrpnActive = false;
        _nrpnChannel = -1;
        _midiBindings.Clear();
        _midiLearnTarget = new MidiLearnTarget(midiEntry.Id, 0, 0);
        ApplyMidiMessage(new MidiInputEvent(1, MidiInputKind.ControlChange, 6, 127, 1000));
        bool cc6Bound = _midiBindings.Any(binding =>
            binding.NodeId == midiEntry.Id &&
            binding.Kind == MidiInputKind.ControlChange &&
            binding.Number == 6 && binding.Channel == 1);
        ApplyMidiMessage(new MidiInputEvent(1, MidiInputKind.ControlChange, 6, 0, 1001));
        bool cc6Applied = midiGain.Gain < 0.01f;
        // An NRPN selection on another channel must not consume this CC6.
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.ControlChange, 99, 1, 1100));
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.ControlChange, 98, 2, 1101));
        ApplyMidiMessage(new MidiInputEvent(1, MidiInputKind.ControlChange, 6, 127, 1102));
        bool cc6ChannelIsolated = midiGain.Gain > 1.49f;
        // On the bound channel NRPN still owns CC6 inside the sequence...
        ApplyMidiMessage(new MidiInputEvent(1, MidiInputKind.ControlChange, 99, 1, 2000));
        ApplyMidiMessage(new MidiInputEvent(1, MidiInputKind.ControlChange, 98, 2, 2001));
        ApplyMidiMessage(new MidiInputEvent(1, MidiInputKind.ControlChange, 6, 0, 2002));
        bool nrpnHasPriority = midiGain.Gain > 1.49f;
        // ...but a stale selection expires so CC6 works normally again.
        ApplyMidiMessage(new MidiInputEvent(1, MidiInputKind.ControlChange, 6, 0, 4002));
        bool cc6Recovered = midiGain.Gain < 0.01f;
        run.Check("NRPN channel isolation and timeout",
            cc6Bound && cc6Applied && cc6ChannelIsolated && nrpnHasPriority && cc6Recovered);
        _nrpnActive = false;
        _nrpnChannel = -1;
        _midiBindings.Clear();
        _midiLearnTarget = null;
        RemoveEntryInternal(midiEntry.Id);
        run.Check("MIDI learn and CC control",
            midiBound && midiApplied && bendBound && bendApplied && nrpnBound && nrpnApplied);
    
        var nodeMidiSource = RegisterSource(new SourceNode("MIDI node test", SourceKind.Tone), 0, 0);
        _midiLearnTarget = new MidiLearnTarget(nodeMidiSource.Id, -1, -1, "gain");
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.ControlChange, 11, 127));
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.ControlChange, 11, 127));
        bool nodeGainBound = nodeMidiSource.Source?.Gain > 1.49f;
        _midiLearnTarget = new MidiLearnTarget(nodeMidiSource.Id, -1, -1, "mute");
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.Note, 60, 127));
        ApplyMidiMessage(new MidiInputEvent(0, MidiInputKind.Note, 60, 127));
        bool nodeMuteBound = nodeMidiSource.Source?.Muted == true;
        _midiBindings.Clear();
        _midiLearnTarget = null;
        RemoveEntryInternal(nodeMidiSource.Id);
        run.Check("MIDI node gain and mute", nodeGainBound && nodeMuteBound);

        var originalActionMatches = _midiActionMatches;
        _midiActionMatches = new[]
        {
            new MidiActionMatch(MidiTransportActions.PlayPause, 0, MidiInputKind.Note, 94),
        };
        bool actionMatchOk =
            TryFindMidiAction(new MidiInputEvent(0, MidiInputKind.Note, 94, 127), out var matchedAction) &&
            matchedAction.Action == MidiTransportActions.PlayPause &&
            !TryFindMidiAction(new MidiInputEvent(0, MidiInputKind.Note, 93, 127), out _) &&
            !TryFindMidiAction(new MidiInputEvent(1, MidiInputKind.Note, 94, 127), out _);
        _midiActionMatches = originalActionMatches;
        bool mcuNotesOk =
            McuTransportNotes.Length == 6 &&
            McuTransportNotes.Any(item => item.Note == 91 && item.Action == MidiTransportActions.Rewind) &&
            McuTransportNotes.Any(item => item.Note == 92 && item.Action == MidiTransportActions.Forward) &&
            McuTransportNotes.Any(item => item.Note == 93 && item.Action == MidiTransportActions.Stop) &&
            McuTransportNotes.Any(item => item.Note == 94 && item.Action == MidiTransportActions.PlayPause) &&
            McuTransportNotes.Any(item => item.Note == 95 && item.Action == MidiTransportActions.Record) &&
            McuTransportNotes.Any(item => item.Note == 86 && item.Action == MidiTransportActions.Loop);
        run.Check("MIDI transport actions", actionMatchOk && mcuNotesOk);

        var transportDispatchMatches = _midiActionMatches;
        bool transportDispatchMetronome = _timelineMetronome;
        bool transportDispatchOk;
        try
        {
            _midiActionMatches = new[]
            {
                new MidiActionMatch(MidiTransportActions.Metronome, 0, MidiInputKind.Note, 87),
            };
            lock (_midiActionLock)
            {
                _midiActionTriggerAt.Remove(MidiTransportActions.Metronome);
            }
            _timelineMetronome = true;
            ApplyMidiTransportMessage(new MidiInputEvent(0, MidiInputKind.Note, 87, 127));
            transportDispatchOk = !_timelineMetronome;
        }
        finally
        {
            _timelineMetronome = transportDispatchMetronome;
            _midiActionMatches = transportDispatchMatches;
            lock (_midiActionLock)
            {
                _midiActionTriggerAt.Remove(MidiTransportActions.Metronome);
            }
        }
        run.Check("MIDI transport input dispatch", transportDispatchOk);

        _midiFeedbackSent.Clear();
        _midiFeedbackSent[(0, MidiInputKind.Note, 94, true)] = Environment.TickCount64;
        bool echoSuppressed =
            IsMidiFeedbackEcho(new MidiInputEvent(0, MidiInputKind.Note, 94, 127)) &&
            !IsMidiFeedbackEcho(new MidiInputEvent(0, MidiInputKind.Note, 94, 127)) &&
            !IsMidiFeedbackEcho(new MidiInputEvent(0, MidiInputKind.Note, 94, 0));
        _midiFeedbackSent[(0, MidiInputKind.Note, 95, true)] =
            Environment.TickCount64 - MidiFeedbackEchoMs - 1000;
        bool echoExpired = !IsMidiFeedbackEcho(new MidiInputEvent(0, MidiInputKind.Note, 95, 127));
        _midiFeedbackSent.Clear();
        run.Check("MIDI feedback echo suppression", echoSuppressed && echoExpired);
    
        bool channelFilterOk =
            MidiRouting.AcceptsChannel(-1, 0) &&
            MidiRouting.AcceptsChannel(-1, 15) &&
            MidiRouting.AcceptsChannel(2, 2) &&
            !MidiRouting.AcceptsChannel(2, 1) &&
            !MidiRouting.AcceptsChannel(15, 14);
        var panicEvents = new List<(byte Status, byte Data1, byte Data2)>();
        MidiRouting.EnqueueAllNotesOff((status, data1, data2) =>
            panicEvents.Add((status, data1, data2)));
        bool panicOk = panicEvents.Count == 64;
        for (int channel = 0; channel < 16 && panicOk; channel++)
        {
            byte status = (byte)(0xB0 | channel);
            panicOk =
                panicEvents.Contains((status, (byte)120, (byte)0)) &&
                panicEvents.Contains((status, (byte)123, (byte)0)) &&
                panicEvents.Contains((status, (byte)64, (byte)0)) &&
                panicEvents.Contains(((byte)(0xE0 | channel), (byte)0, (byte)64));
        }
    
        run.Check("MIDI channel and panic", channelFilterOk && panicOk);
    
        var midiSnapshotModifier = new ModifierNode("MIDI history test");
        midiSnapshotModifier.Add(new GainProcessor());
        var midiSnapshotEntry = RegisterModifier(midiSnapshotModifier, 0, 0);
        midiSnapshotEntry.Vst3MidiEnabled = true;
        midiSnapshotEntry.Vst3MidiConfigured = true;
        midiSnapshotEntry.Vst3MidiChannel = 5;
        midiSnapshotEntry.Vst3TransportEnabled = false;
        _midiBindings.Add(new MidiBindingEntry
        {
            NodeId = midiSnapshotEntry.Id,
            Target = "gain",
            Channel = 4,
            Kind = MidiInputKind.ControlChange,
            Number = 21,
            Min = 0f,
            Max = 1.5f,
        });
        var midiSnapshot = CaptureNode(midiSnapshotEntry);
        RemoveEntryInternal(midiSnapshotEntry.Id);
        var midiRestored = RestoreNodeSnapshot(midiSnapshot);
        string restoredMidiNodeId = midiRestored?.Id ?? "";
        bool midiHistoryOk = midiRestored != null &&
            midiRestored.Vst3MidiEnabled &&
            midiRestored.Vst3MidiConfigured &&
            midiRestored.Vst3MidiChannel == 5 &&
            !midiRestored.Vst3TransportEnabled &&
            _midiBindings.Any(binding =>
                binding.NodeId == restoredMidiNodeId &&
                binding.Target == "gain" &&
                binding.Channel == 4 &&
                binding.Number == 21);
        if (midiRestored != null)
        {
            RemoveEntryInternal(midiRestored.Id);
        }
    
        _midiBindings.Clear();
        run.Check("MIDI history snapshot", midiHistoryOk);
    
        static int RawMidi(int status, int data1, int data2) =>
            status | (data1 << 8) | (data2 << 16);
        var parsedOn = MidiInputManager.ParseChannelEvent(
            MidiEvent.FromRawMessage(RawMidi(0x90, 60, 100)));
        var parsedOff = MidiInputManager.ParseChannelEvent(
            MidiEvent.FromRawMessage(RawMidi(0x80, 60, 64)));
        var parsedZeroVelocity = MidiInputManager.ParseChannelEvent(
            MidiEvent.FromRawMessage(RawMidi(0x90, 60, 0)));
        var parsedCc = MidiInputManager.ParseChannelEvent(
            MidiEvent.FromRawMessage(RawMidi(0xB2, 7, 99)));
        var parsedBend = MidiInputManager.ParseChannelEvent(
            MidiEvent.FromRawMessage(RawMidi(0xE0, 0, 64)));
        var parsedBendMax = MidiInputManager.ParseChannelEvent(
            MidiEvent.FromRawMessage(RawMidi(0xE0, 0x7F, 0x7F)));
        run.Check("MIDI note-off parsing",
            parsedOn is { Kind: MidiInputKind.Note, Number: 60, Value: 100, Channel: 0 } &&
            parsedOff is { Kind: MidiInputKind.Note, Number: 60, Value: 0, Channel: 0 } &&
            parsedZeroVelocity is { Kind: MidiInputKind.Note, Number: 60, Value: 0, Channel: 0 } &&
            parsedCc is { Kind: MidiInputKind.ControlChange, Number: 7, Value: 99, Channel: 2 } &&
            parsedBend is { Kind: MidiInputKind.PitchBend, Number: 0, Value: 8192, Channel: 0 } &&
            parsedBendMax is { Kind: MidiInputKind.PitchBend, Value: 16383 });
    
        using (var testMidi = new MidiInputManager())
        {
            int clockCount = 0;
            int noteCount = 0;
            int ccCount = 0;
            testMidi.ClockReceived += () => Interlocked.Increment(ref clockCount);
            testMidi.MessageReceived += message =>
            {
                if (message.Kind == MidiInputKind.Note && message.Value > 0)
                {
                    Interlocked.Increment(ref noteCount);
                }
                else if (message.Kind == MidiInputKind.ControlChange)
                {
                    Interlocked.Increment(ref ccCount);
                }
            };
    
            testMidi.OpenAsync(MidiInputManager.TestDeviceName).Wait(3000);
            Thread.Sleep(450);
            testMidi.CloseAsync().Wait(3000);
            run.Check("test MIDI device", clockCount > 5 && noteCount > 0 && ccCount > 0);
        }
    
        int previousPeriods = AudioEngineConfig.OutputBufferPeriods;
        using (var cushionNode = OutputNode.CreateForTest(static (_, _) => { }))
        {
            try
            {
                AudioEngineConfig.OutputBufferPeriods = 2;
                double safeCushion = cushionNode.TargetCushionMs;
                AudioEngineConfig.OutputBufferPeriods = 1;
                double lowCushion = cushionNode.TargetCushionMs;
                run.Check("output buffer periods", lowCushion < safeCushion &&
                                                    lowCushion >= 3);
            }
            finally
            {
                AudioEngineConfig.OutputBufferPeriods = previousPeriods;
            }
        }
    
        var catalogJson = JsonSerializer.Serialize(new CatalogDto
        {
            PerAppCaptureAvailable = false,
            PerAppCaptureMessage = "Use system audio",
        }, _json);
        run.Check("per-app capability contract",
            catalogJson.Contains("\"perAppCaptureAvailable\":false", StringComparison.Ordinal) &&
            SourceNode.SupportsApplicationCapture == ProcessLoopbackCapture.IsSupported);
    
        run.Check("web origin", IsTrustedUiSource("https://ui.ruse/index.html") &&
                            !IsTrustedUiSource("https://example.com/") &&
                            !IsTrustedUiSource("http://ui.ruse/index.html"));
    
        run.Check("model checksums",
            TranscriptionModels.All.All(model => model.Sha256 is { Length: 64 }) &&
            TranslationModels.All.All(model => model.Sha256 is { Length: 64 }) &&
            ModelIntegrity.NormalizeSha256(
                "W/\"921e4cf8686fdd993dcd081a5da5b6c365bfde1162e72b08d75ac75289920b1f\"") ==
            "921e4cf8686fdd993dcd081a5da5b6c365bfde1162e72b08d75ac75289920b1f" &&
            ModelIntegrity.NormalizeSha256("not-a-hash") == null);

        bool missingHashRejected = false;
        try
        {
            ModelIntegrity.Verify("abc", null, "test model");
        }
        catch (InvalidDataException)
        {
            missingHashRejected = true;
        }

        run.Check("model checksum required", missingHashRejected);
    
        var telemetryJson = JsonSerializer.Serialize(new NodeTelemetryDto { UsesGpu = false }, _json);
        run.Check("gpu telemetry contract", telemetryJson.Contains("\"usesGpu\":false", StringComparison.Ordinal));
    
        var latencyTelemetryJson = JsonSerializer.Serialize(new NodeTelemetryDto
        {
            InputLatencyMs = 1.2,
            OutputLatencyMs = 3.4,
        }, _json);
        run.Check("latency telemetry contract",
            latencyTelemetryJson.Contains("\"inputLatencyMs\":1.2", StringComparison.Ordinal) &&
            latencyTelemetryJson.Contains("\"outputLatencyMs\":3.4", StringComparison.Ordinal));
    
        var diagnosticsJson = JsonSerializer.Serialize(new DiagnosticsDto { OutputUnderruns = 2 }, _json);
        run.Check("underrun diagnostics contract", diagnosticsJson.Contains("\"outputUnderruns\":2", StringComparison.Ordinal));
    
        var formatJson = JsonSerializer.Serialize(new NodeDto { SampleRate = 44100, BitsPerSample = 16 }, _json);
        run.Check("node audio format contract",
            formatJson.Contains("\"sampleRate\":44100", StringComparison.Ordinal) &&
            formatJson.Contains("\"bitsPerSample\":16", StringComparison.Ordinal));
    
        var sendJson = JsonSerializer.Serialize(new LinkDto { Gain = 0.5f, Enabled = false }, _json);
        run.Check("send contract",
            sendJson.Contains("\"gain\":0.5", StringComparison.Ordinal) &&
            sendJson.Contains("\"enabled\":false", StringComparison.Ordinal));
    
        run.Check("send gain audio", LatencySelfTest.TestSendGain());
        run.Check("parallel send alignment", LatencySelfTest.TestParallelSendAlignment());
        run.Check("parallel send live update", LatencySelfTest.TestParallelSendLiveUpdate());
        run.Check("output mix observer", LatencySelfTest.TestOutputMixObserver());
        run.Check("native passthrough", LatencySelfTest.TestNativePassthrough());
        run.Check("native passthrough mono", LatencySelfTest.TestNativePassthroughMono());
        run.Check("native passthrough multichannel", LatencySelfTest.TestNativePassthroughMultichannel());
        run.Check("native recorder rate", LatencySelfTest.TestRecorderSampleRate());
    
        var vulkan = VulkanProbe.Query();
        run.Check("vulkan probe",
            vulkan.Available
                ? !string.IsNullOrWhiteSpace(vulkan.DeviceName)
                : !string.IsNullOrWhiteSpace(vulkan.Error));
    
        run.Check("gpu vram hints",
            TranscriptionModels.All.All(model => model.VramMb > 0) &&
            TranslationModels.All.All(model => model.VramMb > 0));
    }
}