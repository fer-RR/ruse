using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private DispatcherTimer? _routeTestToneTimer;
    private string? _routeTestToneNodeId;
    private string? _routeTestToneLinkId;
    private string? _routeTestToneOutputTitle;
    private bool _routeTestToneLinkAdded;
    private bool _routeTestToneNodeCreated;
    private Task? _routingStartTask;
    private Task? _routingStopTask;
    private IReadOnlySet<string>? _pendingFileStartIds;
    private bool _restartAfterStop;

    private void AddFromMessage(BridgeMessage message)
    {
        string kind = String(message, "kind");
        string id = String(message, "id");
        string title = String(message, "title");
        string linkId = String(message, "linkId");
        string connectTo = String(message, "connectTo");
        double x = Number(message, "x", 60);
        double y = Number(message, "y", 60);
        uint processId = (uint)Number(message, "processId");

        NodeEntry? entry;
        switch (kind)
        {
            case "app":
            {
                var app = _catalog.Apps.FirstOrDefault(item => item.Id == id) ??
                          _catalog.Apps.FirstOrDefault(item => item.ProcessId == processId) ??
                          throw new InvalidOperationException("The application audio session is no longer available. Refresh and try again.");
                entry = RegisterSource(new SourceNode(app.Name, SourceKind.Application, app.ProcessId,
                    processName: app.ProcessName), x, y);
                SetStatus($"Added source: {app.Name}");
                break;
            }
            case "system":
                entry = RegisterSource(new SourceNode("System audio", SourceKind.SystemLoopback), x, y);
                SetStatus("Added system audio.");
                break;
            case "metronome":
            {
                var metronome = new SourceNode("Metronome", SourceKind.Tone);
                metronome.SetMetronome(120f, 4);
                entry = RegisterSource(metronome, x, y);
                SetStatus("Added a metronome.");
                break;
            }
            case "tone":
            {
                var tone = new SourceNode("Test tone", SourceKind.Tone);
                tone.SetTone(1000f, ToneWaveform.Sine, -18f);
                entry = RegisterSource(tone, x, y);
                SetStatus("Added a test tone.");
                break;
            }
            case "synth":
            {
                var synth = new SourceNode("Sound generator", SourceKind.Synth);
                synth.SetSynth(SynthSettings.Default);
                entry = RegisterSource(synth, x, y);
                SetStatus("Added a sound generator. Shape it with the synth controls.");
                break;
            }
            case "tts":
            {
                var speech = new SourceNode("Text to speech", SourceKind.Tts);
                entry = RegisterSource(speech, x, y);
                entry.TtsText = "";
                entry.TtsModel = _settings.TtsModel;
                entry.TtsSpeed = _settings.TtsSpeed;
                entry.TtsLanguage = SpeechLanguage.Auto;
                entry.TtsStatus = TtsModels.IsInstalled(_settings.TtsModel) ? "Ready" : "No model installed";
                if (TtsModels.IsInstalled(_settings.TtsModel))
                {
                    _ = StreamingTtsProviders.PrewarmAsync(_settings.TtsModel, CancellationToken.None);
                }
                SetStatus("Added text to speech. Type text or choose a text source.");
                break;
            }
            case "network-in":
            {
                var network = new SourceNode("Network input", SourceKind.Network);
                network.SetNetworkPort(NetworkPcm.DefaultPort);
                entry = RegisterSource(network, x, y);
                SetStatus("Added a network input. Set the UDP port to match the sender.");
                break;
            }
            case "network-out":
                entry = RegisterOutput(OutputNode.CreateForNetwork("127.0.0.1", NetworkPcm.DefaultPort), x, y);
                SetStatus("Added a network output. Set the destination IP and port.");
                break;
            case "network":
                entry = AddNetworkLink(x, y);
                SetStatus("Added a network link. Connect voice and text separately when the other Ruse is ready.");
                break;
            case "text-note":
                entry = CreateTextNote(x, y);
                SetStatus("Added a text note. Write or paste text, then save it if needed.");
                break;
            case "input": entry = AddDeviceInput(id, x, y); break;
            case "output": entry = AddDeviceOutput(id, x, y); break;
            case "virtual": entry = AddVirtualOutput(id, x, y); break;
            case "effect": entry = AddEffect(id, x, y); break;
            case "mixer": entry = AddMixer(x, y); break;
            case "chain": entry = AddChain(id, x, y); break;
            case "vst3":
                entry = AddVst3Plugin(id, x, y);
                break;
            case "file-player":
                AddFilePlayer(x, y);
                return;
            case "sample":
                AddFilePlayer(x, y, String(message, "filePath"), String(message, "connectTo"));
                return;
            case "recorder":
                entry = RegisterOutput(OutputNode.CreateForFile(string.Empty, AudioFileFormat.Wav24), x, y);
                SetStatus("Added a file recorder. Choose a destination to arm it.");
                break;
            default: throw new InvalidOperationException($"Unknown library item '{kind}'.");
        }

        if (entry != null && !string.IsNullOrWhiteSpace(title))
        {
            ApplyRename(entry.Id, title, publish: false);
        }

        List<LinkEntry> restoredLinks = entry != null
            ? RestoreSavedAppRoutes(entry)
            : new List<LinkEntry>();

        if (entry != null &&
            string.IsNullOrEmpty(linkId) &&
            !string.IsNullOrWhiteSpace(connectTo) &&
            !string.Equals(connectTo, entry.Id, StringComparison.Ordinal) &&
            _nodes.TryGetValue(connectTo, out var connectTarget))
        {
            var autoLink = TryAutoConnect(entry, connectTarget);
            if (autoLink != null)
            {
                restoredLinks.Add(autoLink);
            }
        }

        if (entry != null && !string.IsNullOrEmpty(linkId) && InsertModifierIntoLink(entry, linkId))
        {
            PublishGraph();
            return;
        }

        if (entry != null)
        {
            PushAddNode(entry, restoredLinks);
            StartRoutingForNewSource(entry);
        }

        PublishGraph();
    }

    private void StartRoutingForNewSource(NodeEntry entry)
    {
        if (_graph.AutoRun || entry.Source is not { } source)
        {
            return;
        }

        if (source.Kind is SourceKind.Tts or SourceKind.Timeline or SourceKind.Network)
        {
            return;
        }

        if (source.Kind == SourceKind.File && !source.HasFile)
        {
            return;
        }

        if (source.Kind == SourceKind.File && !_graph.FileAutoplay)
        {
            return;
        }

        StartRouting();
    }



    /// <summary>Creates the guided first route and returns its ids.</summary>
    private void CreateFirstRoute(BridgeMessage message)
    {
        string sourceKind = String(message, "sourceKind");
        string sourceId = String(message, "sourceId");
        uint processId = (uint)Number(message, "processId");
        string outputKind = String(message, "outputKind");
        string outputId = String(message, "outputId");

        NodeEntry? source = null;
        bool sourceCreated = false;
        switch (sourceKind)
        {
            case "system":
                source = _nodes.Values.FirstOrDefault(entry =>
                    entry.Source is { Kind: SourceKind.SystemLoopback });
                if (source == null)
                {
                    source = RegisterSource(new SourceNode("System audio", SourceKind.SystemLoopback), 80, 160);
                    sourceCreated = true;
                }
                break;
            case "app":
            {
                var app = _catalog.Apps.FirstOrDefault(item => item.Id == sourceId) ??
                          _catalog.Apps.FirstOrDefault(item => item.ProcessId == processId);
                if (app == null)
                {
                    ShowError("That application audio session is no longer available. Refresh and try again.");
                    return;
                }

                source = _nodes.Values.FirstOrDefault(entry =>
                    entry.Source is { Kind: SourceKind.Application } existing &&
                    (existing.ProcessId == app.ProcessId ||
                     (!string.IsNullOrEmpty(app.ProcessName) &&
                      string.Equals(existing.ProcessName, app.ProcessName, StringComparison.OrdinalIgnoreCase))));
                if (source == null)
                {
                    source = RegisterSource(
                        new SourceNode(app.Name, SourceKind.Application, app.ProcessId,
                            processName: app.ProcessName),
                        80, 160);
                    sourceCreated = true;
                }
                break;
            }
            case "input":
                source = _nodes.Values.FirstOrDefault(entry =>
                    entry.Source is { } existing &&
                    string.Equals(existing.DeviceId, sourceId, StringComparison.OrdinalIgnoreCase));
                if (source == null)
                {
                    source = AddDeviceInput(sourceId, 80, 160);
                    sourceCreated = true;
                }
                break;
            default:
                ShowError("Choose a source for the first route.");
                return;
        }

        NodeEntry? output = FindOutputByDevice(outputId);
        bool outputCreated = false;
        try
        {
            if (output == null)
            {
                output = outputKind == "virtual"
                    ? AddVirtualOutput(outputId, 660, 160)
                    : AddDeviceOutput(outputId, 660, 160);
                outputCreated = output != null;
            }
        }
        catch
        {
            if (sourceCreated)
            {
                RemoveEntryInternal(source.Id);
                PublishGraph();
            }

            throw;
        }

        if (output == null)
        {
            if (sourceCreated)
            {
                RemoveEntryInternal(source.Id);
                PublishGraph();
            }

            ShowError("That output is not available. Refresh and try again.");
            return;
        }

        var link = _links.FirstOrDefault(item => item.From == source.Id && item.To == output.Id);
        bool linkCreated = link == null;
        if (link == null)
        {
            link = ConnectEntries(source, output, publish: false);
        }

        if (sourceCreated)
        {
            PushAddNode(source);
        }

        if (outputCreated)
        {
            PushAddNode(output);
        }

        if (linkCreated)
        {
            PushConnect(link);
        }

        _settings.OnboardingCompleted = true;
        _settings.Save();

        // Start even when the restored session was idle.
        StartRouting();

        var warning = BuildGraphWarnings()
            .FirstOrDefault(item => item.SourceId == source.Id && item.OutputId == output.Id);
        Post("first-route", new FirstRouteDto
        {
            SourceId = source.Id,
            SourceTitle = source.Title,
            OutputTitle = output.Title,
            Warning = warning?.Message,
            Severity = warning?.Severity,
        });

        SetStatus(warning == null
            ? $"First route ready: {source.Title} → {output.Title}."
            : $"First route ready, but this setup can double the audio: {source.Title} → {output.Title}.");
    }

    private void CompleteOnboarding()
    {
        if (!_settings.OnboardingCompleted)
        {
            _settings.OnboardingCompleted = true;
            _settings.Save();
        }

        SetStatus("Welcome guide complete. Reopen it any time from Settings.");
    }

    /// <summary>Inserts a modifier into a cable as one undo step.</summary>
    private bool InsertModifierIntoLink(NodeEntry modifier, string linkId)
    {
        if (modifier.Modifier == null) return false;
        var link = _links.FirstOrDefault(item => item.Id == linkId);
        if (link == null ||
            !_nodes.TryGetValue(link.From, out var from) ||
            !_nodes.TryGetValue(link.To, out var to))
        {
            return false;
        }

        bool valid = link.Kind switch
        {
            "direct" => from.Source != null && to.Output != null,
            "source-modifier" => from.Source != null && to.Modifier != null,
            "modifier-output" => from.Modifier != null && to.Output != null,
            "modifier-modifier" => from.Modifier != null && to.Modifier != null,
            _ => false,
        };
        if (!valid) return false;

        bool wasNative = link.Native;
        if (wasNative)
        {
            foreach (var processor in modifier.Modifier.Processors)
            {
                if (processor is not INativeProcessor)
                {
                    string reason = $"'{processor.DisplayName}' cannot run in native passthrough.";
                    SetStatus(reason, isError: true);
                    Post("link-reject", new { id = link.Id, reason });
                    return false;
                }
            }
        }

        var oldLink = CloneLink(link);
        RemoveLinkInternal(link, releaseNative: !wasNative);
        var left = ConnectEntries(from, modifier);
        var right = ConnectEntries(modifier, to);
        if (to.Modifier is { IsMixer: true })
        {
            right.Gain = oldLink.Gain;
            right.Pan = oldLink.Pan;
            right.DelayMs = oldLink.DelayMs;
            right.Enabled = oldLink.Enabled;
            right.Solo = oldLink.Solo;
            right.BusB = oldLink.BusB;
            right.Inverted = oldLink.Inverted;
            ApplyLinkRouting(right, publish: false);
            SyncMixerInput(right);
        }

        if (wasNative)
        {
            left.Native = true;
            right.Native = true;
            if (TryFindNativeOutput(right, out var nativeOutput) && nativeOutput != null)
            {
                RefreshNativeChain(nativeOutput);
            }
        }
        var nodeSnapshot = CaptureNode(modifier);
        var leftLink = CloneLink(left);
        var rightLink = CloneLink(right);

        PushAction("Insert effect into cable",
            undo: () =>
            {
                RemoveEntryInternal(modifier.Id);
                RestoreLink(oldLink);
                PublishGraph();
            },
            redo: () =>
            {
                RemoveLinkInternal(oldLink);
                RestoreNodeSnapshot(nodeSnapshot);
                RestoreLink(leftLink);
                RestoreLink(rightLink);
                PublishGraph();
            });

        SetStatus($"Inserted '{modifier.Title}' into the cable.");
        return true;
    }

    private NodeEntry AddDeviceInput(string id, double x, double y)
    {
        if (AsioIds.IsAsio(id))
        {
            string asioName = AsioIds.NameFromId(id);
            var existing = _nodes.Values.FirstOrDefault(entry =>
                entry.Source != null &&
                string.Equals(entry.Source.DeviceId, id, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                SetStatus(
                    $"The ASIO input '{asioName}' is already on the canvas; route that node instead.");
                return existing;
            }

            var asioEntry = RegisterSource(
                new SourceNode(asioName, SourceKind.Device, deviceId: id), x, y);
            SetStatus($"Added ASIO input: {asioName}");
            return asioEntry;
        }

        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(id);
        var entry = RegisterSource(new SourceNode(device.FriendlyName, SourceKind.Device, deviceId: id), x, y);
        SetStatus($"Added input: {device.FriendlyName}");
        return entry;
    }

    private NodeEntry? AddDeviceOutput(string id, double x, double y)
    {
        if (FindOutputByDevice(id) != null)
        {
            SetStatus("That output is already on the canvas.");
            return null;
        }

        OutputNode output;
        if (AsioIds.IsAsio(id))
        {
            string asioName = AsioIds.NameFromId(id);
            output = OutputNode.CreateForAsio(asioName, asioName);
        }
        else
        {
            using var enumerator = new MMDeviceEnumerator();
            output = new OutputNode(enumerator.GetDevice(id));
        }

        var existingConflict = _nodes.Values
            .Select(node => node.Output)
            .Where(node => node != null && !node.IsFileRecorder && !node.IsNetworkOutput)
            .FirstOrDefault(node => SamePhysicalEndpoint(output, node!));
        if (existingConflict != null)
        {
            string newTitle = output.Title;
            output.Dispose();
            SetStatus(
                $"Cannot add '{newTitle}': it shares the Realtek endpoint with " +
                $"'{existingConflict.Title}'. Use only one of them.");
            return null;
        }

        var entry = RegisterOutput(output, x, y);
        SetStatus($"Added output: {output.Title}");
        return entry;
    }

    private NodeEntry? AddVirtualOutput(string id, double x, double y)
    {
        if (FindOutputByDevice(id) != null)
        {
            SetStatus("That virtual output is already on the canvas.");
            return null;
        }

        var info = VirtualDeviceCatalog.Discover().FirstOrDefault(item =>
                       string.Equals(item.RenderDeviceId, id, StringComparison.OrdinalIgnoreCase)) ??
                   VirtualDeviceCatalog.ResolveRender(id, "Virtual output", null);
        using var enumerator = new MMDeviceEnumerator();
        var output = new OutputNode(enumerator.GetDevice(info.RenderDeviceId));
        var entry = RegisterOutput(output, x, y, info.CaptureFriendlyName);
        SetStatus($"Added {info.RenderFriendlyName}. Select {info.CaptureFriendlyName} as the microphone in other apps.");
        return entry;
    }

    private NodeEntry AddEffect(string typeId, double x, double y)
    {
        var descriptor = AudioProcessorCatalog.Find(typeId) ??
                         throw new InvalidOperationException($"Unknown effect '{typeId}'.");
        var modifier = new ModifierNode(descriptor.DisplayName);
        var processor = descriptor.Create();
        if (processor is SpectrumProcessor spectrum)
        {
            spectrum.SetTapId(SpectrumProcessor.NextTapId());
        }
        else if (processor is SpectrogramProcessor spectrogram)
        {
            spectrogram.SetTapId(SpectrogramProcessor.NextTapId());
        }
        else if (processor is WaveformProcessor waveform)
        {
            waveform.SetTapId(WaveformProcessor.NextTapId());
        }
        else if (processor is DbMeterProcessor dbMeter)
        {
            dbMeter.SetTapId(DbMeterProcessor.NextTapId());
        }
        else if (processor is LoudnessProcessor loudness)
        {
            loudness.SetTapId(LoudnessProcessor.NextTapId());
        }
        else if (processor is NoteDetectorProcessor note)
        {
            note.SetTapId(NoteDetectorProcessor.NextTapId());
        }
        else if (processor is TranscriptionProcessor transcriber)
        {
            transcriber.SetTapId(TranscriptionProcessor.NextTapId());
        }
        else if (processor is TranslatorProcessor translator)
        {
            translator.SetTapId(TranscriptionProcessor.NextTapId());
        }

        modifier.Add(processor);
        var entry = RegisterModifier(
            modifier,
            x,
            y,
            flavor: processor is TranslatorProcessor ? "translator" :
                processor is SpectrumProcessor or SpectrogramProcessor or WaveformProcessor or LoudnessProcessor ? "analysis" : "effect",
            subtitle: processor is TranslatorProcessor ? "Speech translation" :
                processor is SpectrumProcessor ? "FFT spectrum" :
                processor is SpectrogramProcessor ? "FFT history" :
                processor is WaveformProcessor ? "Time domain" :
                processor is VocoderProcessor ? "Key = modulator" :
                processor is LoudnessProcessor ? "LUFS and true peak" : null,
            transcriberModel: _settings.TranscriberModel,
            translatorTarget: processor is TranslatorProcessor ? _settings.TranslatorTarget : null,
            translatorModel: processor is TranslatorProcessor ? _settings.TranslatorModel : null);
        SetStatus($"Added effect: {descriptor.DisplayName}");
        return entry;
    }

    private NodeEntry AddMixer(double x, double y)
    {
        var modifier = new ModifierNode("Mixer") { IsMixer = true };
        modifier.Add(new GainProcessor());
        var entry = RegisterModifier(modifier, x, y, flavor: "mixer", subtitle: "Sum multiple sources");
        SetStatus("Added a Mixer. Connect two or more sources and balance them per input.");
        return entry;
    }


    private NodeEntry AddChain(string name, double x, double y)
    {
        var chain = SubgraphLibrary.Chains.FirstOrDefault(item =>
                        string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)) ??
                    throw new InvalidOperationException($"Chain '{name}' is no longer in the library.");
        var modifier = new ModifierNode(chain.Name);
        modifier.Add(chain.CreateProcessor());
        var entry = RegisterModifier(modifier, x, y, flavor: "chain", subtitle: chain.Description);
        SetStatus($"Added chain: {chain.Name}");
        return entry;
    }

    private NodeEntry? FindOutputByDevice(string id)
    {
        return _nodes.Values.FirstOrDefault(entry => entry.Output != null &&
            !entry.Output.IsFileRecorder && string.Equals(entry.Output.DeviceId, id, StringComparison.OrdinalIgnoreCase));
    }

    private NodeEntry RegisterSource(SourceNode source, double x, double y, string? id = null, string? controlId = null)
    {
        _graph.AddSource(source);
        var entry = new NodeEntry
        {
            Id = id ?? source.Id,
            Kind = "source",
            Flavor = source.Kind switch
            {
                SourceKind.Application => "app",
                SourceKind.Device => "mic",
                SourceKind.File => "file",
                SourceKind.Tone when source.IsMetronome => "metronome",
                SourceKind.Tone => "tone",
                SourceKind.Synth => "synth",
                SourceKind.Tts => "tts",
                SourceKind.Network => "network",
                SourceKind.Timeline => "timeline",
                _ => "system",
            },
            Title = source.Title,
            Subtitle = source.Kind switch
            {
                SourceKind.Application => SourceNode.SupportsApplicationCapture ? "Application" : "Capture unavailable",
                SourceKind.Device => "Input device",
                SourceKind.File => "Audio file",
                SourceKind.Tone when source.IsMetronome => "Metronome",
                SourceKind.Tone => "Test tone",
                SourceKind.Synth => "Procedural synth",
                SourceKind.Tts => "Text to speech",
                SourceKind.Network => "Network input",
                SourceKind.Timeline => "Timeline track",
                _ => "System audio",
            },
            Accent = source.Kind switch
            {
                SourceKind.Application => "#5B8DEF",
                SourceKind.SystemLoopback => "#65D6D0",
                SourceKind.File => "#F08CB8",
                SourceKind.Tone when source.IsMetronome => "#F0DC5A",
                SourceKind.Tone => "#F0DC5A",
                SourceKind.Synth => "#A78BFA",
                SourceKind.Tts => "#C7A6FF",
                SourceKind.Network => "#4FD1C5",
                SourceKind.Timeline => "#5BC0EB",
                _ => IsVirtualCapture(source.Title) ? "#7D5BD6" : "#F0DC5A",
            },
            X = x,
            Y = y,
            Source = source,
        };
        _nodes.Add(entry.Id, entry);
        if (source.IsMetronome || source.Kind is SourceKind.Tone or SourceKind.Synth)
        {
            _generatorSources[entry.Id] = source;
        }
        entry.ControlId = MakeUniqueControlId(entry, controlId);
        UpdateSourceEndpoint(entry);
        source.Faulted += (node, reason) => _window.Dispatcher.BeginInvoke(new Action(() =>
            OnNodeFault(entry.Id, $"Capture '{node.Title}' stopped: {reason}")));
        OnApplicationSourceRegistered(entry);
        return entry;
    }

    private NodeEntry RegisterOutput(OutputNode output, double x, double y, string? micHint = null, string? id = null, string? controlId = null)
    {
        ApplyPumpBufferPolicy(output);
        // A file recorder with no destination cannot carry audio yet. Keep it
        // out of the render graph until it is connected or actually recording.
        if (!output.IsFileRecorder)
        {
            _graph.AddOutputNode(output);
        }
        string flavor = output.IsFileRecorder ? "recorder" : output.IsNetworkOutput ? "network" : micHint != null ? "virtual" : "output";
        var entry = new NodeEntry
        {
            Id = id ?? output.Id,
            Kind = "output",
            Flavor = flavor,
            Title = output.Title,
            Subtitle = output.IsFileRecorder ? "File output" : output.IsNetworkOutput ? "Network output" : micHint != null ? "Virtual output" : "Output device",
            Accent = output.IsFileRecorder ? "#FF8B72" : output.IsNetworkOutput ? "#4FD1C5" : micHint != null ? "#D9A8FF" : "#43E39A",
            X = x,
            Y = y,
            MicHint = micHint,
            Output = output,
        };
        _nodes.Add(entry.Id, entry);
        if (_timelineMetronomeSource != null && !output.IsFileRecorder && !output.IsNetworkOutput)
        {
            _graph.Connect(_timelineMetronomeSource, output, 1f);
        }

        entry.ControlId = MakeUniqueControlId(entry, controlId);
        output.Faulted += (node, reason) => _window.Dispatcher.BeginInvoke(new Action(() =>
            OnNodeFault(entry.Id, $"Output '{node.Title}' stopped: {reason}")));
        return entry;
    }

    private NodeEntry CreateTextNote(
        double x, double y, string? id = null, string? controlId = null,
        string content = "", string? fileName = null)
    {
        var entry = new NodeEntry
        {
            Id = id ?? Guid.NewGuid().ToString("N"),
            Kind = "text",
            Flavor = "note",
            Title = "Text note",
            Subtitle = "Notes and scripts",
            Accent = "#8FB7FF",
            X = x,
            Y = y,
            Width = 340,
            Height = 240,
            TextContent = NormalizeTextNote(content),
            TextCommittedContent = NormalizeTextNote(content),
            TextFileName = string.IsNullOrWhiteSpace(fileName) ? null : Path.GetFileName(fileName),
        };
        _nodes.Add(entry.Id, entry);
        entry.ControlId = MakeUniqueControlId(entry, controlId);
        return entry;
    }

    private NodeEntry AddNetworkLink(double x, double y)
    {
        var source = new SourceNode("Network link", SourceKind.Network);
        source.SetNetworkPort(NetworkPcm.DefaultPort);
        source.Muted = true;
        var entry = RegisterSource(source, x, y);
        entry.Kind = "network";
        entry.Title = "Network link";
        entry.Subtitle = "Voice + text";
        entry.Flavor = "network";
        AttachNetworkOutput(
            entry,
            OutputNode.CreateForNetwork("127.0.0.1", NetworkPcm.DefaultPort),
            "127.0.0.1",
            NetworkPcm.DefaultPort,
            ChatService.DefaultPort);
        entry.Output!.Muted = true;
        return entry;
    }

    private void AttachNetworkOutput(
        NodeEntry entry, OutputNode output, string host, int voicePort, int chatPort)
    {
        int port = Math.Clamp(voicePort, 1, 65535);
        output.SetNetworkDestination(host, port);
        output.Title = entry.Title;
        _graph.AddOutputNode(output);
        entry.Output = output;
        entry.ChatPort = Math.Clamp(chatPort, 1, 65535);
        output.Faulted += (node, reason) => _window.Dispatcher.BeginInvoke(new Action(() =>
            OnNodeFault(entry.Id, $"Output '{node.Title}' stopped: {reason}")));
    }

    private NodeEntry RegisterModifier(
        ModifierNode modifier,
        double x,
        double y,
        string flavor = "effect",
        string? subtitle = null,
        string? id = null,
        string? transcriberModel = null,
        string? translatorTarget = null,
        string? translatorModel = null,
        string? controlId = null)
    {
        EnsureUniqueTapIds(modifier);
        _graph.AddModifier(modifier);
        foreach (var spectrum in modifier.Processors.OfType<SpectrumProcessor>())
        {
            spectrum.SetTapId(spectrum.TapId > 0 ? spectrum.TapId : SpectrumProcessor.NextTapId());
        }

        foreach (var spectrogram in modifier.Processors.OfType<SpectrogramProcessor>())
        {
            spectrogram.SetTapId(spectrogram.TapId > 0 ? spectrogram.TapId : SpectrogramProcessor.NextTapId());
        }

        foreach (var waveform in modifier.Processors.OfType<WaveformProcessor>())
        {
            waveform.SetTapId(waveform.TapId > 0 ? waveform.TapId : WaveformProcessor.NextTapId());
        }

        foreach (var dbMeter in modifier.Processors.OfType<DbMeterProcessor>())
        {
            dbMeter.SetTapId(dbMeter.TapId > 0 ? dbMeter.TapId : DbMeterProcessor.NextTapId());
        }

        foreach (var loudness in modifier.Processors.OfType<LoudnessProcessor>())
        {
            loudness.SetTapId(loudness.TapId > 0 ? loudness.TapId : LoudnessProcessor.NextTapId());
        }

        foreach (var note in modifier.Processors.OfType<NoteDetectorProcessor>())
        {
            note.SetTapId(note.TapId > 0 ? note.TapId : NoteDetectorProcessor.NextTapId());
        }

        bool hasTranscriber = modifier.Processors.OfType<TranscriptionProcessor>().Any();
        bool hasTranslator = modifier.Processors.OfType<TranslatorProcessor>().Any();
        string? resolvedModel = hasTranscriber
            ? TranscriptionModels.Resolve(transcriberModel ?? _settings.TranscriberModel)
            : null;
        string? resolvedTranslatorSpeechModel = hasTranslator
            ? TranscriptionModels.ResolveMultilingual(transcriberModel ?? _settings.TranscriberModel)
            : null;
        string? resolvedTarget = hasTranslator
            ? TranslationLanguages.Normalize(translatorTarget ?? _settings.TranslatorTarget)
            : null;
        string? resolvedTranslationModel = hasTranslator && TranslationLanguages.NeedsModel(resolvedTarget)
            ? TranslationModels.Resolve(translatorModel ?? _settings.TranslatorModel)
            : null;

        foreach (var transcriber in modifier.Processors.OfType<TranscriptionProcessor>())
        {
            TranscriptionProcessor.EnsureTap(transcriber.TapId);
            if (!string.IsNullOrEmpty(resolvedModel))
            {
                TranscriptionRegistry.Ensure(transcriber.TapId, resolvedModel);
            }
        }

        foreach (var translator in modifier.Processors.OfType<TranslatorProcessor>())
        {
            TranscriptionProcessor.EnsureTap(translator.TapId);
            if (!string.IsNullOrEmpty(resolvedTranslatorSpeechModel))
            {
                TranslationRegistry.Ensure(
                    translator.TapId,
                    resolvedTranslatorSpeechModel,
                    resolvedTranslationModel ?? "",
                    resolvedTarget ?? TranslationLanguages.DefaultCode,
                    _settings.TranslationProvider);
            }
        }

        var entry = new NodeEntry
        {
            Id = id ?? modifier.Id,
            Kind = "modifier",
            Flavor = flavor,
            Title = modifier.Title,
            Subtitle = subtitle ?? "Processing",
            Accent = flavor == "chain" ? "#B18CFF" : flavor == "translator" ? "#73C8E8" :
                flavor == "vst3" ? "#A3E635" : flavor == "analysis" ? "#65D6D0" : "#E5AD51",
            X = x,
            Y = y,
            TranscriberModel = hasTranslator ? resolvedTranslatorSpeechModel : resolvedModel,
            TranslatorTarget = resolvedTarget,
            TranslatorModel = resolvedTranslationModel,
            Modifier = modifier,
        };
        _nodes.Add(entry.Id, entry);
        _modifierNodes[entry.Id] = modifier;
        entry.ControlId = MakeUniqueControlId(entry, controlId);

        var vstProcessors = modifier.Processors.OfType<IVst3Processor>().ToArray();
        if (vstProcessors.Length > 0)
        {
            foreach (var vst in vstProcessors)
            {
                vst.Changed += () => _window.Dispatcher.BeginInvoke(new Action(() => OnVst3Changed(entry.Id)));
                vst.Start();
            }

            _timelineInstruments[entry.Id] = vstProcessors;
            _timelineMidiChannels[entry.Id] = entry.Vst3MidiChannel;
            RefreshTimelineInstrumentSnapshot();
        }

        return entry;
    }


    /// <summary>Gives duplicated nodes their own tap.</summary>
    private void EnsureUniqueTapIds(ModifierNode modifier)
    {
        var used = new HashSet<int>();
        foreach (var entry in _nodes.Values)
        {
            if (entry.Modifier == null)
            {
                continue;
            }

            foreach (var spectrum in entry.Modifier.Processors.OfType<SpectrumProcessor>())
            {
                used.Add(spectrum.TapId);
            }

            foreach (var spectrogram in entry.Modifier.Processors.OfType<SpectrogramProcessor>())
            {
                used.Add(spectrogram.TapId);
            }

            foreach (var waveform in entry.Modifier.Processors.OfType<WaveformProcessor>())
            {
                used.Add(waveform.TapId);
            }

            foreach (var transcriber in entry.Modifier.Processors.OfType<TranscriptionProcessor>())
            {
                used.Add(transcriber.TapId);
            }

            foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
            {
                used.Add(translator.TapId);
            }

            foreach (var dbMeter in entry.Modifier.Processors.OfType<DbMeterProcessor>())
            {
                used.Add(dbMeter.TapId);
            }

            foreach (var loudness in entry.Modifier.Processors.OfType<LoudnessProcessor>())
            {
                used.Add(loudness.TapId);
            }

            foreach (var note in entry.Modifier.Processors.OfType<NoteDetectorProcessor>())
            {
                used.Add(note.TapId);
            }
        }

        foreach (var spectrum in modifier.Processors.OfType<SpectrumProcessor>())
        {
            if (spectrum.TapId <= 0 || used.Contains(spectrum.TapId))
            {
                spectrum.SetTapId(SpectrumProcessor.NextTapId());
            }

            used.Add(spectrum.TapId);
        }

        foreach (var spectrogram in modifier.Processors.OfType<SpectrogramProcessor>())
        {
            if (spectrogram.TapId <= 0 || used.Contains(spectrogram.TapId))
            {
                spectrogram.SetTapId(SpectrogramProcessor.NextTapId());
            }

            used.Add(spectrogram.TapId);
        }

        foreach (var waveform in modifier.Processors.OfType<WaveformProcessor>())
        {
            if (waveform.TapId <= 0 || used.Contains(waveform.TapId))
            {
                waveform.SetTapId(WaveformProcessor.NextTapId());
            }

            used.Add(waveform.TapId);
        }

        foreach (var transcriber in modifier.Processors.OfType<TranscriptionProcessor>())
        {
            if (transcriber.TapId <= 0 || used.Contains(transcriber.TapId))
            {
                transcriber.SetTapId(TranscriptionProcessor.NextTapId());
            }

            used.Add(transcriber.TapId);
        }

        foreach (var translator in modifier.Processors.OfType<TranslatorProcessor>())
        {
            if (translator.TapId <= 0 || used.Contains(translator.TapId))
            {
                translator.SetTapId(TranscriptionProcessor.NextTapId());
            }

            used.Add(translator.TapId);
        }

        foreach (var dbMeter in modifier.Processors.OfType<DbMeterProcessor>())
        {
            if (dbMeter.TapId <= 0 || used.Contains(dbMeter.TapId))
            {
                dbMeter.SetTapId(DbMeterProcessor.NextTapId());
            }

            used.Add(dbMeter.TapId);
        }

        foreach (var loudness in modifier.Processors.OfType<LoudnessProcessor>())
        {
            if (loudness.TapId <= 0 || used.Contains(loudness.TapId))
            {
                loudness.SetTapId(LoudnessProcessor.NextTapId());
            }

            used.Add(loudness.TapId);
        }

        foreach (var note in modifier.Processors.OfType<NoteDetectorProcessor>())
        {
            if (note.TapId <= 0 || used.Contains(note.TapId))
            {
                note.SetTapId(NoteDetectorProcessor.NextTapId());
            }

            used.Add(note.TapId);
        }

        _graph.RefreshModifiers();
    }

    private void OnNodeFault(string id, string reason)
    {
        if (!_nodes.TryGetValue(id, out var entry) || _disposed)
        {
            return;
        }

        entry.Subtitle = entry.Kind == "source" ? "Capture stopped" : "Disconnected";
        ShowError(reason, null, "Retry routing", "retry-routing");
        if (entry.Source is { Kind: SourceKind.Application } source &&
            !string.IsNullOrWhiteSpace(source.ProcessName))
        {
            RestartApplicationProcessWatch(source.ProcessName);
        }

        PublishGraph();
        if (_running && !_graph.Outputs.Any(output => output.IsRunning))
        {
            // Recovery is not a fresh start: resume the file players that were
            // playing before the device fault even when autoplay is off.
            _recoveryFileIds = _nodes.Values
                .Where(candidate => candidate.Source is { Kind: SourceKind.File, IsRunning: true })
                .Select(candidate => candidate.Id)
                .ToHashSet(StringComparer.Ordinal);
            StopRouting();
            _routingFaultStopped = true;
        }
    }

    private NodeDto CreateNodeDto(NodeEntry entry)
    {
        var dto = new NodeDto
        {
            Id = entry.Id,
            ControlId = entry.ControlId,
            Kind = entry.Kind,
            Flavor = entry.Flavor,
            Title = entry.Title,
            Subtitle = entry.Subtitle,
            Accent = string.IsNullOrWhiteSpace(entry.Color) ? entry.Accent : entry.Color,
            Color = entry.Color,
            GroupId = entry.GroupId,
            GroupKey = entry.Source?.GroupKey ?? entry.Output?.GroupKey,
            X = entry.X,
            Y = entry.Y,
            Width = entry.Width,
            Height = entry.Height,
            MicHint = entry.MicHint,
            ChatPort = entry.ChatPort,
            TranslatorTextSourceId = entry.TranslatorTextSourceId,
            IsTextNote = entry.Kind == "text",
            TextContent = entry.TextContent,
            TextFileName = entry.TextFileName,
        };

        if (entry.Source != null)
        {
            dto.Volume = entry.Source.Gain;
            dto.Muted = entry.Source.Muted;
            dto.Solo = entry.Source.Solo;
            dto.GroupGain = MixerGroupBus.Gain(entry.Source.GroupKey);
            dto.GroupMuted = MixerGroupBus.Muted(entry.Source.GroupKey);
            dto.GroupSolo = MixerGroupBus.Solo(entry.Source.GroupKey);
            dto.DeviceId = entry.Source.DeviceId;
            dto.ProcessId = entry.Source.Kind == SourceKind.Application ? entry.Source.ProcessId : null;
            dto.ProcessName = entry.Source.ProcessName;
            dto.SampleRate = entry.Source.SampleRate > 0 ? entry.Source.SampleRate : 48000;
            dto.BitsPerSample = entry.Source.SampleRate > 0 ? entry.Source.BitsPerSample : 32;
            dto.Channels = entry.Source.Channels;
            dto.ChannelLayout = entry.Source.ChannelLayoutName;
            dto.ChannelMode = entry.Source.ChannelMode.ToString();
            dto.EffectiveChannelMode = entry.Source.EffectiveChannelMode.ToString();
            dto.ChannelPair = entry.Source.ChannelPair;
            dto.MonoChannel = entry.Source.MonoChannel;
            dto.IncludeLfe = entry.Source.IncludeLfe;
            dto.HasChannelChoice = entry.Source.HasChannelChoice;
            dto.HasSurroundLayout = entry.Source.HasSurroundLayout;
            dto.HasLfe = entry.Source.ChannelLayout.HasLfe;
            dto.IsFilePlayer = entry.Source.Kind == SourceKind.File;
            dto.CanFreezeEffects = entry.Source is { Kind: SourceKind.File, FilePath: not null } &&
                !_freezingSources.Contains(entry.Id) &&
                FindSourceChain(entry.Id) is { } freezeChain &&
                CanFreezeSourceChain(entry.Id, freezeChain);
            dto.FilePath = entry.Source.FilePath;
            dto.FileOutputId = entry.Source.SelectedOutputId;
            dto.FileLoop = entry.Source.FileLoop;
            dto.FileSpeed = entry.Source.FileSpeed;
            dto.FileRootNote = entry.Source.FileRootNote;
            dto.FileTargetNote = entry.Source.FileTargetNote;
            dto.FilePitchCents = entry.Source.FilePitchCents;
            dto.FileTapeMode = entry.Source.FileTapeMode;
            var stemModel = StemSeparationService.FindModel(_settings.StemModel);
            dto.StemModelInstalled = StemSeparationService.IsInstalled(stemModel);
            dto.StemModelName = stemModel.Name;
            dto.StemCount = stemModel.StemKeys.Count;
            dto.StemKaraoke = _settings.StemKaraoke;
            dto.StemPhase = entry.StemPhase;
            dto.StemProgress = entry.StemProgress;
            dto.StemError = entry.StemError;
            dto.IsMetronome = entry.Source.IsMetronome;
            dto.MetronomeBpm = entry.Source.MetronomeBpm;
            dto.MetronomeBeatsPerBar = entry.Source.MetronomeBeatsPerBar;
            dto.IsToneGenerator = entry.Source.Kind == SourceKind.Tone && !entry.Source.IsMetronome;
            dto.ToneFrequency = entry.Source.ToneFrequency;
            dto.ToneWaveform = entry.Source.ToneWave.ToString();
            dto.ToneLevelDb = entry.Source.ToneLevelDb;
            dto.IsSynthGenerator = entry.Source.Kind == SourceKind.Synth;
            dto.SynthFrequency = entry.Source.Synth.Frequency;
            dto.SynthWaveform = entry.Source.Synth.Waveform.ToString();
            dto.SynthLevelDb = entry.Source.Synth.LevelDb;
            dto.SynthHarmonics = entry.Source.Synth.Harmonics;
            dto.SynthDetuneCents = entry.Source.Synth.DetuneCents;
            dto.SynthNoise = entry.Source.Synth.Noise;
            dto.SynthCutoffHz = entry.Source.Synth.CutoffHz;
            dto.SynthResonance = entry.Source.Synth.Resonance;
            dto.SynthMovement = entry.Source.Synth.Movement;
            dto.SynthLfoRateHz = entry.Source.Synth.LfoRateHz;
            dto.SynthStereoWidth = entry.Source.Synth.StereoWidth;
            if (entry.Source.IsMetronome || entry.Source.Kind is SourceKind.Tone or SourceKind.Synth)
            {
                dto.Parameters = SourceParameterDtos(entry.Source);
            }

            dto.IsTts = entry.Source.Kind == SourceKind.Tts;
            dto.IsNetworkInput = entry.Source.Kind == SourceKind.Network;
            dto.NetworkLocalIp = entry.Source.Kind == SourceKind.Network ? NetworkPcm.GetLocalAddress() : null;
            dto.NetworkPort = entry.Source.NetworkPort;
            dto.NetworkError = entry.Source.NetworkError;
            dto.NetworkBufferedMs = entry.Source.NetworkBufferedMs;
            dto.TtsText = entry.TtsText;
            dto.TtsSpokenLength = entry.TtsSpokenLength;
            dto.TtsSourceNodeId = entry.TtsSourceNodeId;
            dto.TtsModel = entry.TtsModel ?? _settings.TtsModel;
            dto.TtsSpeed = entry.TtsSpeed;
            dto.TtsVoice = entry.TtsVoice;
            dto.TtsLanguage = entry.TtsLanguage ?? SpeechLanguage.Auto;
            dto.TtsReferencePath = entry.TtsReferencePath;
            dto.TtsReferenceName = entry.TtsReferenceName;
            dto.TtsLanguages = SpeechLanguage.SupportedFor(TtsModels.Find(dto.TtsModel)?.Family);
            dto.TtsUsesGpu = false;
            dto.TtsVoices = TtsModels.Find(dto.TtsModel)?.Voices.ToList() ?? new();
            dto.TtsCanClone = string.Equals(TtsModels.Find(dto.TtsModel)?.Family, "pocket", StringComparison.Ordinal);
            dto.TtsStatus = entry.TtsStatus;
            dto.TtsModelInstalled = TtsModels.IsInstalled(dto.TtsModel);
            dto.TtsSources = entry.Source.Kind == SourceKind.Tts ? BuildTtsSources(entry.Id) : new();
        }
        if (entry.Output != null)
        {
            dto.Volume = entry.Output.Volume;
            dto.Muted = entry.Output.Muted;
            dto.Solo = entry.Output.Solo;
            dto.GroupGain = MixerGroupBus.Gain(entry.Output.GroupKey);
            dto.GroupMuted = MixerGroupBus.Muted(entry.Output.GroupKey);
            dto.GroupSolo = MixerGroupBus.Solo(entry.Output.GroupKey);
            dto.DeviceId = entry.Output.DeviceId;
            dto.SampleRate = entry.Output.EndpointSampleRate;
            dto.IsRecorder = entry.Output.IsFileRecorder;
            dto.IsNetworkOutput = entry.Output.IsNetworkOutput;
            dto.NetworkLocalIp = entry.Output.IsNetworkOutput ? NetworkPcm.GetLocalAddress() : null;
            dto.NetworkHost = entry.Output.NetworkHost;
            dto.NetworkPort = entry.Output.NetworkPort;
            dto.NetworkError = entry.Output.NetworkError;
            dto.RecordingPath = entry.Output.RecordingPath;
            dto.RecordingFormat = entry.Output.RecordingFormat.ToString();
            dto.RecorderSampleRate = entry.Output.RecorderSampleRate;
            dto.RecorderMode = entry.Output.RecorderMode.ToString();
            dto.RecorderAutoSave = entry.Output.AutoSave;
            dto.RecorderSaveToSamples = entry.Output.SaveToSamples;
            dto.RecorderSilenceStopSeconds = entry.Output.RecorderSilenceStopSeconds;
            dto.RecorderStartThresholdDb = entry.Output.RecorderStartThresholdDb;
            if (entry.Source is { Kind: SourceKind.Network })
            {
                dto.NetworkError = entry.Source.NetworkError ?? entry.Output.NetworkError;
                dto.NetworkBufferedMs = entry.Source.NetworkBufferedMs;
            }
        }
        else if (entry.Modifier != null)
        {
            dto.Enabled = entry.Modifier.Enabled;
            dto.Faulted = entry.Modifier.Faulted;
            dto.FaultCount = entry.Modifier.FaultCount;
            dto.IsParallel = entry.Modifier.Parallel;
            dto.Send = entry.Modifier.Send;
            if (entry.Modifier.IsMixer)
            {
                dto.IsMixer = true;
                dto.MixerWidth = entry.Modifier.MixerWidth;
                dto.MixerAutoGain = entry.Modifier.MixerAutoGain;
                dto.MixerCrossfade = entry.Modifier.MixerCrossfade;
                dto.MixerInputs = BuildMixerInputs(entry.Id);
            }

            dto.IsSpectrum = entry.Modifier.Processors.OfType<SpectrumProcessor>().Any();
            dto.IsSpectrogram = entry.Modifier.Processors.OfType<SpectrogramProcessor>().Any();
            dto.IsWaveform = entry.Modifier.Processors.OfType<WaveformProcessor>().Any();
            dto.IsGraphicEq = entry.Modifier.Processors.Count == 1 &&
                entry.Modifier.Processors[0] is GraphicEqualizerProcessor;
            dto.IsParametricEq = entry.Modifier.Processors.OfType<ParametricEqProcessor>().Any();
            dto.IsHearingProfile = entry.Modifier.Processors.OfType<HearingProfileProcessor>().Any();
            if (dto.IsParametricEq)
            {
                dto.EqBandTypes = ParametricEqProcessor.BandTypes.ToList();
            }

            if (entry.Modifier.Processors.OfType<IImpulseResponseProcessor>().FirstOrDefault() is { } impulse)
            {
                dto.IsConvolutionReverb = true;
                dto.IrPath = impulse.ImpulseResponsePath;
                dto.IrName = impulse.ImpulseResponseName;
                dto.IrError = impulse.ImpulseResponseError;
            }

            if (entry.Modifier.Processors.OfType<INoiseProfileProcessor>().FirstOrDefault() is { } noise)
            {
                dto.IsNoiseSuppression = true;
                dto.NoiseProfilePath = noise.NoiseProfilePath;
                dto.NoiseProfileName = noise.NoiseProfileName;
                dto.NoiseProfileError = noise.NoiseProfileError;
            }

            dto.IsDeepFilterNet = entry.Modifier.Processors.OfType<DeepFilterNetProcessor>().Any();
            dto.DeepFilterNetInstalled = DeepFilterNetPaths.IsInstalled;
            dto.IsDbMeter = entry.Modifier.Processors.OfType<DbMeterProcessor>().Any();
            dto.IsLoudness = entry.Modifier.Processors.OfType<LoudnessProcessor>().Any();
            dto.IsNoteDetector = entry.Modifier.Processors.OfType<NoteDetectorProcessor>().Any();
            dto.IsTranscriber = entry.Modifier.Processors.OfType<TranscriptionProcessor>().Any();
            dto.IsTranslator = entry.Modifier.Processors.OfType<TranslatorProcessor>().Any();
            dto.SupportsSidechain = entry.Modifier.Processors.Any(SidechainRouting.Supports);
            dto.TranscriberModel = entry.TranscriberModel;
            dto.TranslatorTarget = entry.TranslatorTarget;
            dto.TranslatorModel = entry.TranslatorModel;
            dto.TranslatorProvider = _settings.TranslationProvider;
            dto.TranslatorTextSources = dto.IsTranslator ? BuildNetworkTextSources(entry.Id) : new();
            if (entry.Modifier.Processors.OfType<IVst3Processor>().FirstOrDefault() is { } vst)
            {
                dto.IsVst3 = true;
                dto.IsVst3Instrument = vst.IsInstrument;
                dto.Vst3TakeRecording = _instrumentTakeActive &&
                    string.Equals(_instrumentTakeNodeId, entry.Id, StringComparison.Ordinal);
                dto.Vst3MidiRecording = _midiRecordActive &&
                    string.Equals(_midiRecordNodeId, entry.Id, StringComparison.Ordinal);
                dto.Vst3Identifier = vst.Identifier;
                dto.Vst3Status = vst.Status;
                dto.Vst3Vendor = vst.Vendor;
                dto.Vst3Version = vst.Version;
                dto.Vst3Error = vst.Error;
                dto.Vst3HasEditor = vst.HasEditor;
                dto.Vst3EditorOpen = vst.IsEditorOpen;
                dto.Vst3LatencyMs = (int)Math.Round(vst.LatencySamples * 1000.0 / 48000.0);
                dto.Vst3MidiEnabled = entry.Vst3MidiEnabled;
                dto.Vst3MidiChannel = entry.Vst3MidiChannel;
                dto.Vst3TransportEnabled = entry.Vst3TransportEnabled;
            }
            var chain = entry.Modifier.Processors.OfType<ChainProcessor>().FirstOrDefault();
            if (chain != null)
            {
                dto.ChainName = chain.DisplayName;
                dto.ChainElements = chain.Processors.Select(processor => processor.DisplayName).ToList();
            }

            for (int processorIndex = 0; processorIndex < entry.Modifier.Processors.Count; processorIndex++)
            {
                if (entry.Modifier.Processors[processorIndex] is not IParameterizedProcessor parameterized)
                {
                    continue;
                }

                for (int parameterIndex = 0; parameterIndex < parameterized.Parameters.Count; parameterIndex++)
                {
                    var parameter = parameterized.Parameters[parameterIndex];
                    if (parameter.Name is SpectrumProcessor.TapParameterName or SpectrogramProcessor.TapParameterName or TranscriptionProcessor.TapParameterName or DbMeterProcessor.TapParameterName) continue;
                    if (parameterized is DbMeterProcessor && parameter.Name == "Orientation") continue;
                    dto.Parameters.Add(new ParameterDto
                    {
                        ProcessorIndex = processorIndex,
                        ParameterIndex = parameterIndex,
                        Name = parameter.Name,
                        Min = parameter.Min,
                        Max = parameter.Max,
                        Value = parameter.Get(),
                        Unit = parameter.Unit,
                        Logarithmic = parameter.Logarithmic,
                        IsToggle = parameter.IsToggle,
                        IsInteger = parameter.IsInteger,
                        IsChoice = parameter.IsChoice,
                        Options = parameter.Options,
                        MidiBinding = MidiBindingLabel(entry.Id, processorIndex, parameterIndex),
                        MidiLearning = IsMidiLearning(entry.Id, processorIndex, parameterIndex),
                    });
                }
            }
        }

        dto.MidiGainBinding = NodeMidiBindingLabel(entry.Id, "gain");
        dto.MidiMuteBinding = NodeMidiBindingLabel(entry.Id, "mute");
        dto.MidiGainLearning = IsNodeMidiLearning(entry.Id, "gain");
        dto.MidiMuteLearning = IsNodeMidiLearning(entry.Id, "mute");
        return dto;
    }

}
