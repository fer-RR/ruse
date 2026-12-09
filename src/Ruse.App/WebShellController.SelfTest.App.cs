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
    private void RunAppSelfTests(SelfTestContext run)
    {
        string sampleSource = Path.Combine(Path.GetTempPath(), "ruse-sample-selftest-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using (var writer = new WaveFileWriter(sampleSource, new WaveFormat(48000, 16, 2)))
            {
                var samples = new float[480 * 2];
                for (int frame = 0; frame < 480; frame++)
                {
                    float value = 0.1f * MathF.Sin(2f * MathF.PI * 440f * frame / 48000f);
                    samples[frame * 2] = value;
                    samples[frame * 2 + 1] = value;
                }
    
                writer.WriteSamples(samples, 0, samples.Length);
            }
    
            ImportSamples(new[] { sampleSource });
            RefreshSamples();
            string importedSample = Path.Combine(SampleDirectory(), Path.GetFileName(sampleSource));
            run.Check("samples import", File.Exists(importedSample));
            run.Check("samples catalog", _catalog.Samples.Any(item =>
                string.Equals(item.FilePath, importedSample, StringComparison.OrdinalIgnoreCase)));
            run.Check("recording default path", NextRecordingPath(AudioFileFormat.Wav24)
                .StartsWith(RecordingDirectory(), StringComparison.OrdinalIgnoreCase));
            run.Check("recording samples path", NextRecordingPath(AudioFileFormat.Wav24, true)
                .StartsWith(SampleDirectory(), StringComparison.OrdinalIgnoreCase));
            RuseFolders.EnsureAll();
            run.Check("user content folders", new[]
            {
                RuseFolders.Presets,
                RuseFolders.Recordings,
                RuseFolders.Samples,
                RuseFolders.Stems,
                RuseFolders.Exports,
                RuseFolders.Notes,
            }.All(Directory.Exists));
            try { File.Delete(importedSample); } catch { }
            RefreshSamples();
        }
        finally
        {
            try { File.Delete(sampleSource); } catch { }
        }
    
        var synthSettings = new SynthSettings(
            Frequency: 99999f,
            LevelDb: 10f,
            Harmonics: 2f,
            CutoffHz: 1f,
            Resonance: 2f,
            StereoWidth: -1f).Clamped();
        run.Check("synth parameter limits",
            synthSettings.Frequency == 4000f && synthSettings.LevelDb == 0f &&
            synthSettings.Harmonics == 1f && synthSettings.CutoffHz == 60f &&
            synthSettings.Resonance == 1f && synthSettings.StereoWidth == 0f);
    
        var synthCapture = new SynthGeneratorCapture(new SynthSettings(
            Frequency: 220f, LevelDb: -18f, Harmonics: 0.2f, CutoffHz: 3000f));
        int synthBytes = 0;
        float synthPeak = 0f;
        var synthEvent = new ManualResetEventSlim(false);
        synthCapture.DataAvailable += (_, packet) =>
        {
            Interlocked.Add(ref synthBytes, packet.BytesRecorded);
            for (int offset = 0; offset + 3 < packet.BytesRecorded; offset += 4)
            {
                float value = Math.Abs(BitConverter.ToSingle(packet.Buffer, offset));
                if (value > synthPeak) synthPeak = value;
            }
    
            if (synthBytes >= 4800) synthEvent.Set();
        };
        synthCapture.Start();
        bool synthAudio = synthEvent.Wait(2000);
        synthCapture.Stop();
        synthCapture.Dispose();
        synthEvent.Dispose();
        run.Check("synth audio", synthAudio && synthPeak > 0.001f && float.IsFinite(synthPeak));
    
        var source = RegisterSource(
            new SourceNode("Web test source", SourceKind.Application, 12345), 40, 40);
        PushAddNode(source);
        run.Check("add", _nodes.Count == 1);
        Undo();
        run.Check("undo add", _nodes.Count == 0);
        Redo();
        run.Check("redo add", _nodes.Count == 1);
    
        var output = RegisterOutput(
            OutputNode.CreateForTest(static (_, _) => { }), 320, 40);
        PushAddNode(output);
        var link = ConnectEntries(source, output, publish: false);
        PushConnect(link);
        run.Check("connect", _links.Count == 1);
        Undo();
        run.Check("undo connect", _links.Count == 0 && _nodes.Count == 2);
        Redo();
        run.Check("redo connect", _links.Count == 1);
    
        var autoModifierNode = new ModifierNode("Auto connect effect");
        autoModifierNode.Add(new GainProcessor());
        var autoModifier = RegisterModifier(autoModifierNode, 600, 40);
        var autoLink = TryAutoConnect(autoModifier, output);
        bool autoLinked = autoLink != null &&
            _links.Any(item => item.From == autoModifier.Id && item.To == output.Id);
        bool autoDuplicateBlocked =
            TryAutoConnect(autoModifier, output) == null &&
            TryAutoConnect(source, output) == null;
        RemoveEntryInternal(autoModifier.Id);
        bool autoCleaned = _links.Count == 1 && _nodes.Count == 2 &&
            _links.All(item => item.From != autoModifier.Id && item.To != autoModifier.Id);
        run.Check("auto connect", autoLinked && autoDuplicateBlocked && autoCleaned);
    
        var insertedNode = new ModifierNode("Inserted effect");
        insertedNode.Add(new GainProcessor());
        var inserted = RegisterModifier(insertedNode, 600, 40);
        bool insertedOk = InsertModifierIntoLink(inserted, _links[0].Id);
        run.Check("insert into cable", insertedOk && _nodes.Count == 3 && _links.Count == 2);
        var outputNode = output.Output!;
        _graph.RebuildRouteProcessors(outputNode);
        run.Check("effect active", outputNode.Inputs.FirstOrDefault()?.Processors.Length == 1);
        insertedNode.Enabled = false;
        _graph.RebuildRouteProcessors(outputNode);
        run.Check("effect bypassed", outputNode.Inputs.FirstOrDefault()?.Processors.Length == 0);
        insertedNode.Enabled = true;
        _graph.RebuildRouteProcessors(outputNode);
        Undo();
        run.Check("undo insert into cable", _nodes.Count == 2 && _links.Count == 1);
        Redo();
        run.Check("redo insert into cable", _nodes.Count == 3 && _links.Count == 2);
        Undo();
    
        MoveNode(source.Id, 120, 160);
        run.Check("move", Math.Abs(_nodes[source.Id].X - 120) < 0.5);
        Undo();
        run.Check("undo move", Math.Abs(_nodes[source.Id].X - 40) < 0.5);
        Redo();
        run.Check("redo move", Math.Abs(_nodes[source.Id].X - 120) < 0.5);
    
        DuplicateNode(source.Id);
        run.Check("duplicate", _nodes.Count == 3);
        Undo();
        run.Check("undo duplicate", _nodes.Count == 2);
        Redo();
        run.Check("redo duplicate", _nodes.Count == 3);
    
        var chain = new ChainSaveDto
        {
            Name = "Web parity chain",
            Elements =
            {
                new ChainElementDto { TypeId = HighPassProcessor.Id },
                new ChainElementDto { TypeId = GainProcessor.Id },
            },
        };
        SaveChainFromTest(chain);
        run.Check("chain save", SubgraphLibrary.Chains.Any(item => item.Name == chain.Name));
        DeleteChain(chain.Name);
        run.Check("chain delete", SubgraphLibrary.Chains.All(item => item.Name != chain.Name));
    
        var included = new HashSet<string>(_nodes.Keys);
        var content = BuildPreset(included, 100, 200);
        var template = new FrameTemplate
        {
            Name = "Web parity frame",
            Width = 480,
            Height = 320,
            Content = content,
        };
        FrameTemplateLibrary.Store(template);
        FrameTemplateLibrary.Load();
        var loadedTemplate = FrameTemplateLibrary.Find(template.Name);
        run.Check("frame template save",
            loadedTemplate != null &&
            loadedTemplate.NodeCount == _nodes.Count &&
            loadedTemplate.Content.Sources.Count == content.Sources.Count &&
            loadedTemplate.Content.Sources.All(source => source.X >= 100 && source.Y >= 200));
        if (loadedTemplate != null)
        {
            DeleteFrameTemplate(loadedTemplate.Name);
        }
    
        run.Check("frame template delete", FrameTemplateLibrary.Find(template.Name) == null);
    
        var savedFrame = new FrameDto
        {
            Id = "self-test-frame",
            Name = "Web parity frame group",
            X = 0,
            Y = 0,
            Width = 800,
            Height = 800,
        };
        _frames.Add(savedFrame);
        SaveFrameTemplate(new FrameRefPayload { Id = savedFrame.Id });
        var savedTemplate = FrameTemplateLibrary.Find(savedFrame.Name);
        run.Check("frame template capture",
            savedTemplate != null &&
            savedTemplate.NodeCount == _nodes.Count &&
            savedTemplate.Content.Sources.All(source => source.X < savedFrame.Width));
        if (savedTemplate != null)
        {
            FrameTemplateLibrary.Remove(savedTemplate);
        }

        var membershipFrame = new FrameDto { X = 0, Y = 0, Width = 100, Height = 100 };
        var centeredNode = new NodeEntry
        {
            Id = "frame-membership-center",
            Kind = "source",
            Flavor = "",
            Title = "",
            Subtitle = "",
            Accent = "",
            X = 40,
            Y = 40,
            Width = 20,
            Height = 20,
        };
        var edgeNode = new NodeEntry
        {
            Id = "frame-membership-edge",
            Kind = "source",
            Flavor = "",
            Title = "",
            Subtitle = "",
            Accent = "",
            X = 90,
            Y = 40,
            Width = 20,
            Height = 20,
        };
        var outsideNode = new NodeEntry
        {
            Id = "frame-membership-outside",
            Kind = "source",
            Flavor = "",
            Title = "",
            Subtitle = "",
            Accent = "",
            X = 91,
            Y = 40,
            Width = 20,
            Height = 20,
        };
        run.Check("frame membership edges",
            IsInsideFrame(centeredNode, membershipFrame) &&
            IsInsideFrame(edgeNode, membershipFrame) &&
            !IsInsideFrame(outsideNode, membershipFrame));

        run.Check("score engine", TestScoreEngine());
        run.Check("score reference analysis", TestScoreReference());

        var insertTemplate = new FrameTemplate
        {
            Name = "Web parity insert",
            Width = 300,
            Height = 200,
            Content = new Preset
            {
                Modifiers =
                {
                    new PresetModifier
                    {
                        Title = "Template gain",
                        Processors = { new PresetProcessor { TypeId = GainProcessor.Id } },
                    },
                },
            },
        };
        FrameTemplateLibrary.Store(insertTemplate);
        int nodesBeforeInsert = _nodes.Count;
        InsertFrameTemplate(new TemplateInsertPayload { Id = insertTemplate.Name, X = 1200, Y = 1200 });
        run.Check("frame template insert",
            _nodes.Count == nodesBeforeInsert + 1 &&
            _frames.Any(frame => frame.Name == insertTemplate.Name &&
                                 Math.Abs(frame.X - 1200) < 0.5 &&
                                 Math.Abs(frame.Y - 1200) < 0.5));
        FrameTemplateLibrary.Remove(insertTemplate);
    
        var legacyTimelinePreset = new Preset
        {
            Sources =
            {
                new PresetSource
                {
                    Id = "preset-timeline-source",
                    Title = "Preset timeline",
                    Kind = "Timeline",
                },
            },
            Timeline = new TimelineProject
            {
                Tracks =
                {
                    new TimelineTrack
                    {
                        Name = "Preset timeline",
                        SourceNodeId = "stale-timeline-source",
                    },
                },
            },
        };
        ApplyPreset(legacyTimelinePreset, autoRun: false);
        var restoredTimelineTrack = _timeline?.Project.Tracks
            .FirstOrDefault(track => track.Name == "Preset timeline");
        run.Check("timeline preset reattaches orphaned source",
            restoredTimelineTrack?.SourceNodeId == "preset-timeline-source" &&
            _nodes.TryGetValue("preset-timeline-source", out var presetTimelineEntry) &&
            presetTimelineEntry.Source is { Kind: SourceKind.Timeline } presetSource &&
            presetSource.Id == "preset-timeline-source");
    
        RenameTimelineTrack(restoredTimelineTrack!.Id, "Preset renamed");
        run.Check("timeline rename syncs node",
            _timeline?.Project.Tracks.FirstOrDefault()?.Name == "Preset renamed" &&
            _nodes["preset-timeline-source"].Title == "Preset renamed");
        TimelineUndo();
        run.Check("timeline rename undo syncs node",
            _timeline?.Project.Tracks.FirstOrDefault()?.Name == "Preset timeline" &&
            _nodes["preset-timeline-source"].Title == "Preset timeline");
    
        var guardSource = RegisterSource(new SourceNode("Preset validation guard", SourceKind.Tone), 0, 0);
        int nodeCountBeforeInvalid = _nodes.Count;
        bool invalidApplied = ApplyPreset(null!, autoRun: false);
        run.Check("invalid preset does not clear graph",
            !invalidApplied && _nodes.Count == nodeCountBeforeInvalid &&
            _nodes.ContainsKey(guardSource.Id));
    
        var midiGeneratorPreset = new Preset
        {
            Modifiers =
            {
                new PresetModifier
                {
                    Id = "preset-midi-generator",
                    Title = "Preset instrument",
                    Processors = { new PresetProcessor { TypeId = GainProcessor.Id } },
                },
            },
            Timeline = new TimelineProject
            {
                Tracks =
                {
                    new TimelineTrack
                    {
                        Name = "Preset MIDI",
                        GeneratorNodeId = "preset-midi-generator",
                        Clips =
                        {
                            new TimelineClip
                            {
                                Name = "MIDI clip",
                                IsMidi = true,
                                LengthSamples = 4800,
                                MidiNotes =
                                {
                                    new TimelineMidiNote
                                    {
                                        StartSample = 0,
                                        LengthSamples = 240,
                                        Note = 60,
                                        Velocity = 100,
                                    },
                                },
                            },
                        },
                        Automation =
                        {
                            new TimelineAutomationLane
                            {
                                TargetNodeId = "preset-midi-generator",
                                ProcessorIndex = 0,
                                ParameterIndex = 0,
                                Points = { new TimelineAutomationPoint { Sample = 0, Value = 0.5f } },
                            },
                        },
                    },
                },
            },
        };
        ApplyPreset(midiGeneratorPreset, autoRun: false);
        var presetMidiTrack = _timeline?.Project.Tracks
            .FirstOrDefault(track => track.Name == "Preset MIDI");
        bool presetMidiRemap = presetMidiTrack != null &&
            !string.Equals(presetMidiTrack.GeneratorNodeId, "preset-midi-generator",
                StringComparison.Ordinal) &&
            _nodes.TryGetValue(presetMidiTrack.GeneratorNodeId ?? "", out var presetInstrument) &&
            presetInstrument.Modifier != null &&
            presetMidiTrack.Clips.Count == 1 && presetMidiTrack.Clips[0].IsMidi &&
            presetMidiTrack.Clips[0].MidiNotes.Count == 1 &&
            presetMidiTrack.Automation.Count == 1 &&
            string.Equals(presetMidiTrack.Automation[0].TargetNodeId,
                presetMidiTrack.GeneratorNodeId, StringComparison.Ordinal);
        run.Check("preset remaps MIDI generator track", presetMidiRemap);
    
        using (var badNetwork = OutputNode.CreateForNetwork("invalid.invalid", 4040))
        {
            try
            {
                badNetwork.Start();
            }
            catch
            {
            }
    
            run.Check("network start failure does not mark running", !badNetwork.IsRunning);
        }
    
        using (var ttsCapture = new TtsStreamCapture())
        {
            var oneSecond = new float[48000 * 2];
            for (int i = 0; i < 30; i++)
            {
                ttsCapture.Enqueue(oneSecond);
            }
    
            using var blocked = new CancellationTokenSource(100);
            bool backpressure = false;
            try
            {
                ttsCapture.Enqueue(oneSecond, blocked.Token);
            }
            catch (OperationCanceledException)
            {
                backpressure = true;
            }
    
            run.Check("tts capture queue is bounded", backpressure);
        }
    
        var unsafePreset = new Preset
        {
            Outputs =
            {
                new PresetOutput
                {
                    IsFile = true,
                    FilePath = Path.Combine(Path.GetTempPath(), "ruse-untrusted-recorder.wav"),
                    RecordingMode = "On",
                    AutoSave = true,
                },
            },
        };
        ApplyPreset(unsafePreset, autoRun: false);
        var importedRecorder = _nodes.Values
            .Select(entry => entry.Output)
            .FirstOrDefault(output => output?.IsFileRecorder == true);
        run.Check("imported recorder disarmed",
            importedRecorder != null &&
            string.IsNullOrEmpty(importedRecorder.RecordingPath) &&
            importedRecorder.RecorderMode == RecorderMode.Off &&
            !importedRecorder.AutoSave &&
            !importedRecorder.AutoStart);
    
        var networkPreset = new Preset
        {
            Outputs =
            {
                new PresetOutput
                {
                    IsNetwork = true,
                    Title = "Remote target",
                    NetworkHost = "example.com",
                    NetworkPort = 4040,
                },
            },
        };
        ApplyPreset(networkPreset, autoRun: false);
        run.Check("imported network output skipped",
            !_nodes.Values.Any(entry => entry.Output?.IsNetworkOutput == true));
    
        var oversizedHeader = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(oversizedHeader, Vst3HostProtocol.CommandProcess);
        BinaryPrimitives.WriteInt32LittleEndian(oversizedHeader.AsSpan(4), int.MaxValue);
        BinaryPrimitives.WriteInt32LittleEndian(oversizedHeader.AsSpan(8), int.MaxValue);
        bool oversizedRejected = false;
        try
        {
            using var oversizedStream = new MemoryStream(oversizedHeader);
            Vst3HostProtocol.ReadAudio(oversizedStream, new float[8], out _, out _, out _);
        }
        catch (InvalidDataException)
        {
            oversizedRejected = true;
        }
    
        run.Check("vst3 block bounds", oversizedRejected);
    
        string vst3FilterRoot = Path.Combine(
            Path.GetTempPath(), "ruse-vst3-filter-" + Guid.NewGuid().ToString("N") + ".vst3");
        string vst3Single = Path.Combine(
            Path.GetTempPath(), "ruse-vst3-single-" + Guid.NewGuid().ToString("N") + ".vst3");
        bool vst3FilterOk = false;
        try
        {
            Directory.CreateDirectory(vst3FilterRoot);
            bool invalidRejected = !IsRunnableVst3Bundle(vst3FilterRoot);
    
            string vst3Contents = Path.Combine(vst3FilterRoot, "Contents", "x86_64-win");
            Directory.CreateDirectory(vst3Contents);
            File.WriteAllBytes(Path.Combine(vst3Contents, "plugin.vst3"), new byte[] { 0 });
            bool bundleAccepted = IsRunnableVst3Bundle(vst3FilterRoot);
    
            File.WriteAllBytes(vst3Single, new byte[] { 0 });
            bool singleAccepted = IsRunnableVst3Bundle(vst3Single);
            vst3FilterOk = invalidRejected && bundleAccepted && singleAccepted;
        }
        finally
        {
            try
            {
                Directory.Delete(vst3FilterRoot, recursive: true);
                File.Delete(vst3Single);
            }
            catch
            {
            }
        }
    
        run.Check("vst3 bundle filtering", vst3FilterOk);
    
        var eqNode = new ModifierNode("EQ test");
        eqNode.Add(new GraphicEqualizerProcessor());
        var eqEntry = RegisterModifier(eqNode, 1400, 1400);
        var eqDto = CreateNodeDto(eqEntry);
        run.Check("graphic eq flag", eqDto.IsGraphicEq && eqDto.Parameters.Count == 10);
    
        bool bridgeAutoRun = _graph.AutoRun;
        _graph.AutoRun = false;
        try
        {
            var bridgeSource = RegisterSource(
                new SourceNode("Bridge test source", SourceKind.Application, 12345), 40, 1400);
            var bridgeModifierNode = new ModifierNode("Bridge test effect");
            bridgeModifierNode.Add(new GainProcessor());
            var bridgeModifier = RegisterModifier(bridgeModifierNode, 240, 1400);
            var bridgeOutput = RegisterOutput(
                OutputNode.CreateForTest(static (_, _) => { }), 440, 1400);
            ConnectEntries(bridgeSource, bridgeModifier);
            ConnectEntries(bridgeModifier, bridgeOutput);
    
            RemoveNode(bridgeModifier.Id);
            run.Check("remove effect bridges chain",
                !_nodes.ContainsKey(bridgeModifier.Id) &&
                _links.Any(link => link.From == bridgeSource.Id && link.To == bridgeOutput.Id));
    
            Undo();
            run.Check("undo remove effect",
                _nodes.ContainsKey(bridgeModifier.Id) &&
                _links.Any(link => link.From == bridgeSource.Id && link.To == bridgeModifier.Id) &&
                _links.Any(link => link.From == bridgeModifier.Id && link.To == bridgeOutput.Id) &&
                !_links.Any(link => link.From == bridgeSource.Id && link.To == bridgeOutput.Id));
    
            Redo();
            run.Check("redo remove effect",
                !_nodes.ContainsKey(bridgeModifier.Id) &&
                _links.Any(link => link.From == bridgeSource.Id && link.To == bridgeOutput.Id));
            Undo();
    
            var sendLink = _links.First(link => link.Kind == "modifier-output");
            SetLinkGain(sendLink.Id, 0.5f);
            run.Check("send gain applied",
                _nodes[bridgeModifier.Id].Modifier!.OutputGains.TryGetValue(bridgeOutput.Output!, out float sendGain) &&
                Math.Abs(sendGain - 0.5f) < 1e-6);
    
            SetLinkEnabled(sendLink.Id, false);
            run.Check("send disabled",
                Math.Abs(_nodes[bridgeModifier.Id].Modifier!.OutputGains[bridgeOutput.Output!]) < 1e-6);
            Undo();
            Undo();
        }
        finally
        {
            _graph.AutoRun = bridgeAutoRun;
        }
    
        var seriesSource = RegisterSource(
            new SourceNode("Barge-in series", SourceKind.SystemLoopback), 40, 1800);
        var seriesModifierNode = new ModifierNode("Barge-in transcript");
        var seriesTranscriber = new TranscriptionProcessor();
        seriesTranscriber.SetTapId(TranscriptionProcessor.NextTapId());
        seriesModifierNode.Add(seriesTranscriber);
        var seriesModifier = RegisterModifier(seriesModifierNode, 400, 1800);
        ConnectEntries(seriesSource, seriesModifier, publish: false);
    
        var ttsSource = RegisterSource(
            new SourceNode("Barge-in TTS", SourceKind.Tts), 800, 1800);
        run.Check("barge-in requires key", !IsBargeKeyLinked(ttsSource, seriesTranscriber.TapId));
        ttsSource.TtsSourceNodeId = seriesModifier.Id;
        run.Check("barge-in ignores own source", !IsBargeKeyLinked(ttsSource, seriesTranscriber.TapId));
        ttsSource.TtsSourceNodeId = null;
        ConnectEntries(seriesModifier, ttsSource, kind: "barge-key", publish: false);
        run.Check("barge-in key link", IsBargeKeyLinked(ttsSource, seriesTranscriber.TapId));
        TranscriptionProcessor.RemoveTap(seriesTranscriber.TapId);
    
        var ttsPreset = new Preset { Name = "TTS preset link test" };
        ttsPreset.Sources.Add(new PresetSource
        {
            Id = "tts-preset-voice",
            Title = "Preset voice",
            Kind = SourceKind.Tts.ToString(),
            TtsModel = "kokoro-streaming",
            TtsSourceModifierIndex = 0,
            X = 40,
            Y = 2200,
        });
        ttsPreset.Sources.Add(new PresetSource
        {
            Id = "tts-preset-input",
            Title = "Preset input",
            Kind = SourceKind.SystemLoopback.ToString(),
            X = 40,
            Y = 2400,
        });
        ttsPreset.Modifiers.Add(new PresetModifier
        {
            Title = "Preset translator",
            Enabled = true,
            X = 400,
            Y = 2200,
            Processors = { new PresetProcessor { TypeId = TranslatorProcessor.Id } },
        });
        ApplyPreset(ttsPreset, autoRun: false);
        var presetTts = _nodes.Values.FirstOrDefault(entry => entry.Id == "tts-preset-voice");
        var presetProducer = _nodes.Values.FirstOrDefault(entry => entry.Modifier != null);
        run.Check("tts preset source link", presetTts?.TtsSourceNodeId == presetProducer?.Id);
    
        var groupA = RegisterSource(new SourceNode("Group A", SourceKind.Tone), 40, 2600);
        var groupB = RegisterSource(new SourceNode("Group B", SourceKind.Tone), 40, 2800);
        GroupMixerNodes(groupA.Id, groupB.Id);
        run.Check("mixer drag group",
            groupA.GroupId is { Length: > 0 } &&
            groupA.GroupId == groupB.GroupId &&
            groupA.Source?.GroupKey?.StartsWith("source:g:", StringComparison.Ordinal) == true);
        UngroupMixerGroup(groupA.GroupId!);
        run.Check("mixer ungroup", groupA.GroupId == null && groupB.GroupId == null);
    
        var networkLink = AddNetworkLink(40, 3000);
        NodeDto networkDto = CreateNodeDto(networkLink);
        run.Check("combined network node",
            networkLink.Source is { Kind: SourceKind.Network } &&
            networkLink.Output is { IsNetworkOutput: true } &&
            networkLink.ChatPort == ChatService.DefaultPort);
        run.Check("combined network dto",
            networkDto.Kind == "network" &&
            networkDto.IsNetworkInput &&
            networkDto.IsNetworkOutput &&
            networkDto.NetworkPort == NetworkPcm.DefaultPort &&
            networkDto.ChatPort == ChatService.DefaultPort);
        ReceiveNetworkText(networkLink.Id, "incoming network text");
        run.Check("network text feeds TTS source",
            TextFromSource(networkLink.Id)?.Text == "incoming network text");
        run.Check("network text is listed for TTS",
            BuildTtsSources(null).Any(source => source.Id == networkLink.Id && source.Kind == "network"));
        run.Check("network text is listed for translator",
            BuildNetworkTextSources(null).Any(source => source.Id == networkLink.Id));
        SetNetworkOutputHost(networkLink.Id, "192.168.1.50");
        SetNetworkVoicePort(networkLink.Id, 7901);
        SetNetworkChatPort(networkLink.Id, 7902);
        Preset combinedPreset = Preset.FromJson(
            BuildPreset(new HashSet<string> { networkLink.Id }).ToJson());
        ClearGraph();
        run.Check("combined network preset restore",
            ApplyPreset(combinedPreset, autoRun: false, trustRecorderPaths: true) &&
            _nodes.Values.FirstOrDefault(entry => entry.Kind == "network") is
            {
                Source: { Kind: SourceKind.Network, NetworkPort: 7901 },
                Output: { IsNetworkOutput: true, NetworkPort: 7901, NetworkHost: "192.168.1.50" },
                ChatPort: 7902,
            });
        RemoveEntryInternal(networkLink.Id);
    
        var textNote = CreateTextNote(40, 3200, content: "Note line one\nNote line two");
        run.Check("text note dto",
            CreateNodeDto(textNote) is { IsTextNote: true, TextContent: "Note line one\nNote line two" } &&
            TextFromSource(textNote.Id)?.Text == "Note line one\nNote line two" &&
            BuildTtsSources(null).Any(source => source.Id == textNote.Id && source.Kind == "note") &&
            BuildNetworkTextSources(null).Any(source => source.Id == textNote.Id && source.Kind == "note"));
        Preset notePreset = Preset.FromJson(
            BuildPreset(new HashSet<string> { textNote.Id }).ToJson());
        ClearGraph();
        run.Check("text note preset restore",
            ApplyPreset(notePreset, autoRun: false) &&
            _nodes.Values.FirstOrDefault(entry => entry.Kind == "text") is
            {
                TextContent: "Note line one\nNote line two",
            });
    
        ClearGraph();
        ClearHistory();
    }
    private static bool TestScoreEngine()
    {
        var reference = new ScoreReference
        {
            DurationMs = 2000,
            Notes =
            [
                new ScoreNote { StartMs = 0, EndMs = 1000, Midi = 60 },
                new ScoreNote { StartMs = 1000, EndMs = 2000, Midi = 64 },
            ],
        };

        var engine = new ScoreEngine(reference, toleranceSemitones: 1, latencyMs: 0);
        for (int index = 0; index < 50; index++)
        {
            engine.AddFrame(new ScorePitchFrame(true, 60.5f, 50, 277, 0.9f, 0.2f, index), index * 0.02);
        }

        for (int index = 0; index < 50; index++)
        {
            // One octave above the second note; octave folding should accept it.
            engine.AddFrame(new ScorePitchFrame(true, 76.4f, 40, 554, 0.9f, 0.2f, index), 1.0 + index * 0.02);
        }

        ScoreSnapshot folded = engine.Snapshot();

        var strict = new ScoreEngine(reference, toleranceSemitones: 0.5, latencyMs: 0);
        for (int index = 0; index < 50; index++)
        {
            strict.AddFrame(new ScorePitchFrame(true, 61.0f, 100, 277, 0.9f, 0.2f, index), index * 0.02);
        }

        ScoreSnapshot missed = strict.Snapshot();

        var lowerOctave = new ScoreEngine(reference, toleranceSemitones: 1, latencyMs: 0);
        for (int index = 0; index < 50; index++)
        {
            lowerOctave.AddFrame(new ScorePitchFrame(true, 48.4f, 40, 138, 0.9f, 0.2f, index), index * 0.02);
        }

        ScoreSnapshot lowerScore = lowerOctave.Snapshot();

        var late = new ScoreEngine(reference, toleranceSemitones: 1, latencyMs: 0);
        for (int index = 10; index < 50; index++)
        {
            late.AddFrame(new ScorePitchFrame(true, 60.5f, 50, 277, 0.9f, 0.2f, index), index * 0.02);
        }

        ScoreSnapshot lateScore = late.Snapshot();

        var varying = new ScoreEngine(reference, toleranceSemitones: 1, latencyMs: 0);
        for (int index = 0; index < 50; index++)
        {
            float level = index % 2 == 0 ? 0.05f : 0.3f;
            varying.AddFrame(new ScorePitchFrame(true, 60.5f, 50, 277, 0.9f, level, index), index * 0.02);
        }

        ScoreSnapshot varyingScore = varying.Snapshot();
        return Math.Abs(folded.PitchScore - 100.0) < 0.1 &&
               Math.Abs(folded.RhythmScore - 100.0) < 0.1 &&
               folded.Total > 85.0 && folded.NotesHit == 2 && missed.PitchScore < 0.1 &&
               Math.Abs(lowerScore.PitchScore - 100.0) < 0.1 &&
               lateScore.RhythmScore > 10 && lateScore.RhythmScore < 60 &&
               varyingScore.ExpressionScore > folded.ExpressionScore + 10;
    }

    private static bool TestScoreReference()
    {
        string path = Path.Combine(
            Path.GetTempPath(), "ruse-score-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            const int rate = 48000;
            const double seconds = 1.8;
            int samples = (int)(rate * seconds);
            var pcm = new short[samples];
            for (int index = 0; index < samples; index++)
            {
                double time = index / (double)rate;
                double frequency = time < 0.6 ? 220 : time < 1.2 ? 330 : 440;
                double envelope = time < 0.1 || time > 1.7
                    ? 0
                    : 0.55 * Math.Sin(Math.PI * 2 * frequency * time);
                pcm[index] = (short)(Math.Clamp(envelope, -1, 1) * short.MaxValue);
            }

            using (var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, 1)))
            {
                var bytes = new byte[pcm.Length * 2];
                Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
                writer.Write(bytes, 0, bytes.Length);
            }

            ScoreReference reference = ScoreReferenceAnalyzer.Analyze(path);
            return reference.Notes.Count >= 2 &&
                   reference.Notes.Any(note => Math.Abs(note.Midi - 57) <= 1) &&
                   reference.Notes.Any(note => Math.Abs(note.Midi - 64) <= 1) &&
                   reference.Notes.Any(note => Math.Abs(note.Midi - 69) <= 1);
        }
        catch
        {
            return false;
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}