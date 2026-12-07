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

        StartRouting();
    }


    private NodeEntry AddFilePlayer(
        double x = 80,
        double y = 120,
        string? path = null,
        string? connectTo = null,
        bool detectNote = true,
        bool recordHistory = true)
    {
        var source = new SourceNode("File player", SourceKind.File);
        var entry = RegisterSource(source, x, y);
        // Match the CSS size used for file player nodes so graph placement and
        // frame templates use the real footprint instead of a 204 px guess.
        entry.Width = 340;
        entry.Height = 343;
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                source.SetFile(path, loop: false);
                source.SetFileNote(60, 60, 0);
                entry.Title = Path.GetFileNameWithoutExtension(path);
                source.Title = entry.Title;
                if (detectNote)
                {
                    _ = DetectFileRootNoteAfterLoad(entry.Id, path);
                }

                SetStatus($"File loaded: {Path.GetFileName(path)}. Press Start to play.");
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Could not load dropped file '{path}': {ex.Message}");
                SetStatus($"Could not load '{Path.GetFileName(path)}'.", isError: true);
            }
        }

        if (recordHistory)
        {
            PushAddNode(entry);
        }

        if (!string.IsNullOrWhiteSpace(connectTo) && _nodes.TryGetValue(connectTo, out var target) && target.Output != null)
        {
            ConnectNodes(entry.Id, target.Id);
        }
        StartRoutingForNewSource(entry);
        PublishGraph();
        PublishTelemetry(force: true);
        if (string.IsNullOrWhiteSpace(path))
        {
            SetStatus("Added a file player. Choose a file to load audio.");
        }

        return entry;
    }

    private void ChooseFilePlayerFile(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose an audio file",
            Filter = "Audio files|*.wav;*.mp3;*.flac;*.aiff;*.aif;*.m4a;*.wma;*.ogg|All files|*.*",
            CheckFileExists = true,
            FileName = source.FilePath ?? "",
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Samples),
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        string? previousPath = source.FilePath;
        string path = dialog.FileName;
        source.SetFile(path, source.FileLoop);
        source.SetFileNote(60, 60, 0);
        bool stemBusyHere = string.Equals(_stemNodeId, entry.Id, StringComparison.Ordinal);
        if (stemBusyHere && !_stemIsDownload)
        {
            _stemCancel?.Cancel();
        }

        if (!stemBusyHere)
        {
            entry.StemPhase = "idle";
            entry.StemProgress = 0;
            entry.StemError = null;
        }
        ReleaseFrozenProxyPath(previousPath);
        entry.Title = Path.GetFileNameWithoutExtension(path);
        source.Title = entry.Title;
        PublishGraph();
        PublishTelemetry(force: true);
        _ = DetectFileRootNoteAfterLoad(entry.Id, path);
        SetStatus($"File loaded: {Path.GetFileName(path)}. Press Start to play.");
    }

    private void SetFilePlayerLoop(string id, bool loop)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.SetFileLoop(loop);
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetFilePlayerSpeed(string id, float speed)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }
        source.SetFileSpeed(speed);
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetFilePlayerNote(string id, int root, int target, float cents)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.SetFileNote(root, target, cents);
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetFilePlayerTapeMode(string id, bool enabled)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.SetFileTapeMode(enabled);
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private async void DetectFileRootNote(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            return;
        }

        string path = source.FilePath;
        int midi = await Task.Run(() => SampleNoteDetector.DetectRootMidi(path, out _));
        if (!_nodes.TryGetValue(id, out entry) || entry.Source is not { Kind: SourceKind.File } current ||
            !string.Equals(current.FilePath, path, StringComparison.Ordinal))
        {
            return;
        }

        if (midi <= 0)
        {
            SetStatus($"{entry.Title}: could not detect a stable note.", isError: true);
            return;
        }

        current.SetFileNote(midi, midi, 0);
        PublishGraph();
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: root note {MidiNoteName(midi)}.");
    }

    private static string MidiNoteName(int midi)
    {
        string[] names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        int note = Math.Clamp(midi, 0, 127);
        return names[note % 12] + (note / 12 - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task DetectFileRootNoteAfterLoad(string id, string path)
    {
        int midi = await Task.Run(() => SampleNoteDetector.DetectRootMidi(path, out _));
        if (midi <= 0 ||
            !_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.File } source ||
            !string.Equals(source.FilePath, path, StringComparison.Ordinal) ||
            source.FileRootNote != 60 ||
            source.FileTargetNote != 60 ||
            Math.Abs(source.FilePitchCents) > 0.01f)
        {
            return;
        }

        source.SetFileNote(midi, midi, 0);
        PublishGraph();
        PublishTelemetry(force: true);
    }
    
    private void SetSynth(BridgeMessage message)
    {
        string id = String(message, "id");
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.Synth } source)
        {
            return;
        }

        var waveform = Enum.TryParse<ToneWaveform>(
            String(message, "waveform", source.Synth.Waveform.ToString()), ignoreCase: true, out var parsed)
            ? parsed
            : source.Synth.Waveform;
        var settings = new SynthSettings(
            (float)Number(message, "frequency", source.Synth.Frequency),
            waveform,
            (float)Number(message, "level", source.Synth.LevelDb),
            (float)Number(message, "harmonics", source.Synth.Harmonics),
            (float)Number(message, "detune", source.Synth.DetuneCents),
            (float)Number(message, "noise", source.Synth.Noise),
            (float)Number(message, "cutoff", source.Synth.CutoffHz),
            (float)Number(message, "resonance", source.Synth.Resonance),
            (float)Number(message, "movement", source.Synth.Movement),
            (float)Number(message, "lfoRate", source.Synth.LfoRateHz),
            (float)Number(message, "width", source.Synth.StereoWidth));
        var previous = source.Synth;
        source.SetSynth(settings);
        PushAction("Change sound generator",
            undo: () => ApplySynth(id, previous, true),
            redo: () => ApplySynth(id, settings, true),
            coalesceKey: $"synth:{id}");
        if (Bool(message, "commit", true))
        {
            PublishGraph();
            PublishTelemetry(force: true);
        }
    }

    private void ApplySynth(string id, SynthSettings settings, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.Synth } source)
        {
            return;
        }

        source.SetSynth(settings);
        if (publish)
        {
            PublishGraph();
            PublishTelemetry(force: true);
        }
    }

    private void SetNodeMetronome(string id, float bpm, int beatsPerBar)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { IsMetronome: true } source)
        {
            return;
        }

        source.SetMetronome(bpm, beatsPerBar);
        PublishGraph();
    }

    private void SetTone(string id, float frequency, string waveform, float levelDb)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.Tone } source)
        {
            return;
        }

        ToneWaveform wave = Enum.TryParse<ToneWaveform>(waveform, ignoreCase: true, out var parsed)
            ? parsed
            : source.ToneWave;
        float oldFrequency = source.ToneFrequency;
        ToneWaveform oldWave = source.ToneWave;
        float oldLevel = source.ToneLevelDb;
        source.SetTone(frequency, wave, levelDb);
        PublishGraph();
        PushAction("Change test tone",
            undo: () => ApplyTone(id, oldFrequency, oldWave, oldLevel, publish: true),
            redo: () => ApplyTone(id, frequency, wave, levelDb, publish: true),
            coalesceKey: $"tone:{id}");
    }

    private void ApplyTone(string id, float frequency, ToneWaveform waveform, float levelDb, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.Tone } source)
        {
            return;
        }

        source.SetTone(frequency, waveform, levelDb);
        if (publish) PublishGraph();
    }

    private void ChooseImpulseResponse(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            entry.Modifier.Processors.OfType<IImpulseResponseProcessor>().FirstOrDefault() is not { } processor)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose an impulse response",
            Filter = "Impulse responses|*.wav;*.aif;*.aiff;*.flac;*.mp3|All files|*.*",
            CheckFileExists = true,
            FileName = processor.ImpulseResponsePath ?? "",
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Samples),
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        try
        {
            processor.LoadImpulseResponse(dialog.FileName);
            SetStatus($"Impulse response loaded: {processor.ImpulseResponseName}.");
        }
            catch (Exception ex)
            {
                ShowError($"Could not load the impulse response: {ex.Message}", ex);
            }

        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ClearImpulseResponse(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            entry.Modifier.Processors.OfType<IImpulseResponseProcessor>().FirstOrDefault() is not { } processor)
        {
            return;
        }

        processor.ClearImpulseResponse();
        SetStatus("Using the built-in room impulse response.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ChooseNoiseProfile(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            entry.Modifier.Processors.OfType<INoiseProfileProcessor>().FirstOrDefault() is not { } processor)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a noise floor recording",
            Filter = "Audio files|*.wav;*.aif;*.aiff;*.flac;*.mp3|All files|*.*",
            CheckFileExists = true,
            FileName = processor.NoiseProfilePath ?? "",
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Samples),
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        try
        {
            processor.LoadNoiseProfile(dialog.FileName);
            _graph.RefreshModifiers();
            SetStatus($"Noise floor loaded: {processor.NoiseProfileName}.");
        }
        catch (Exception ex)
        {
            ShowError("Could not load the noise floor: " + ex.Message, ex);
        }

        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ClearNoiseProfile(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            entry.Modifier.Processors.OfType<INoiseProfileProcessor>().FirstOrDefault() is not { } processor)
        {
            return;
        }

        processor.ClearNoiseProfile();
        _graph.RefreshModifiers();
        SetStatus("Noise floor cleared.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetFilePlayerOutput(string id, string outputId)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        var existing = _links
            .Where(link => link.Kind == "direct" && link.From == entry.Id)
            .ToList();
        foreach (var link in existing)
        {
            _links.Remove(link);
            if (_nodes.TryGetValue(link.To, out var outputEntry) && outputEntry.Output != null)
            {
                _graph.Disconnect(source, outputEntry.Output);
            }
        }

        if (existing.Count > 0)
        {
            InvalidateLinkIndex();
        }

        source.SelectedOutputId = string.IsNullOrWhiteSpace(outputId) ? null : outputId;
        if (!string.IsNullOrWhiteSpace(outputId) &&
            _nodes.TryGetValue(outputId, out var target) && target.Output != null)
        {
            ConnectEntries(entry, target, publish: false);
        }

        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void RestartFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        if (!_graph.AutoRun)
        {
            SetStatus("Start routing before restarting the file player.");
            return;
        }

        source.RestartFile();
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: restarting from the beginning.");
    }

    private void StartFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        if (!source.HasFile)
        {
            SetStatus("Choose an audio file first.", isError: true);
            return;
        }

        if (!_graph.AutoRun)
        {
            SetStatus("Start routing before playing the file.", isError: true);
            return;
        }

        try
        {
            source.Start();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{entry.Title}: playing.");
        }
        catch (Exception ex)
        {
            ShowError($"Could not play '{entry.Title}': {ex.Message}", ex);
        }
    }

    private void StopFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.Stop();
        PublishGraph();
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: stopped.");
    }

    private void PauseFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.PauseFile();
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: paused.");
    }

    private void ResumeFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.ResumeFile();
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: playing.");
    }

    private async void AnalyzeFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.File } source ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            return;
        }

        string path = source.FilePath;
        SetStatus($"{entry.Title}: analyzing {Path.GetFileName(path)}...");
        try
        {
            var analysis = await Task.Run(() => AudioFileAnalysis.Analyze(path, CancellationToken.None));
            Post("file-analysis", new { id, analysis });
            SetStatus($"{entry.Title}: analysis ready.");
        }
        catch (Exception ex)
        {
            Post("file-analysis", new { id, error = ex.Message });
            SetStatus($"{entry.Title}: could not analyze the file: {ex.Message}", isError: true);
        }
    }

    private void SeekFilePlayer(string id, double seconds)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.SeekFile(seconds);
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: jumped to {TimeSpan.FromSeconds(Math.Max(0, seconds)):mm\\:ss}.");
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

    private void SetVst3Editor(string id, bool open)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<IVst3Processor>().FirstOrDefault() is not { } vst)
        {
            return;
        }

        try
        {
            if (open)
            {
                if (!vst.OpenEditor(entry.Title))
                {
                    SetStatus("This VST3 has no editor window.", isError: true);
                }
                else
                {
                    string pluginName = vst.PluginName;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(150).ConfigureAwait(false);
                        try
                        {
                            _ = _window.Dispatcher.BeginInvoke(
                                DispatcherPriority.ApplicationIdle,
                                new Action(() =>
                                {
                                    if (!_disposed && vst.IsEditorOpen)
                                    {
                                        VstEditorWindowActivator.Activate(pluginName);
                                    }
                                }));
                        }
                        catch
                        {
                        }
                    });
                }
            }
            else
            {
                vst.CloseEditor();
            }
        }
        catch (Exception ex)
        {
            ShowError("Could not open the VST3 editor: " + ex.Message, ex);
        }

        PublishGraph();
        PublishTelemetry(force: true);
    }

    private async Task RunVst3PresetActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ShowError("VST3 preset action failed: " + ex.Message, ex);
        }
    }

    private async Task SaveVst3PresetAsync(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<IVst3Processor>().FirstOrDefault() is not { } vst ||
            !vst.IsReady)
        {
            return;
        }

        string safeName = new string(
            (string.IsNullOrWhiteSpace(vst.PluginName) ? "vst3-preset" : vst.PluginName)
                .Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)
                .ToArray()).Trim();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save VST3 preset",
            Filter = "Ruse VST3 preset (*.rusevstpreset)|*.rusevstpreset|JSON (*.json)|*.json|All files (*.*)|*.*",
            FileName = (string.IsNullOrWhiteSpace(safeName) ? "vst3-preset" : safeName) + ".rusevstpreset",
            DefaultExt = "rusevstpreset",
            AddExtension = true,
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        string? state = await Task.Run(vst.CaptureStateBase64);
        if (string.IsNullOrWhiteSpace(state))
        {
            SetStatus("Could not capture the VST3 preset state.", isError: true);
            return;
        }

        var preset = new Vst3PresetFile
        {
            PluginName = vst.PluginName,
            Identifier = vst.Identifier,
            State = state,
        };
        string json = JsonSerializer.Serialize(preset, new JsonSerializerOptions { WriteIndented = true });
        (bool saved, string error) = await Task.Run(() =>
        {
            bool ok = AtomicFile.TryWriteAllText(dialog.FileName, json, out string writeError);
            return (ok, writeError);
        });
        if (!saved)
        {
            SetStatus("Could not save the VST3 preset: " + error, isError: true);
            return;
        }

        SetStatus($"VST3 preset saved: {Path.GetFileName(dialog.FileName)}");
    }

    private async Task LoadVst3PresetAsync(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<IVst3Processor>().FirstOrDefault() is not { } vst ||
            !vst.IsReady)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load VST3 preset",
            Filter = "Ruse VST3 preset (*.rusevstpreset)|*.rusevstpreset|JSON (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        Vst3PresetFile? preset;
        try
        {
            preset = await Task.Run(() =>
                JsonSerializer.Deserialize<Vst3PresetFile>(File.ReadAllText(dialog.FileName)));
        }
        catch (Exception ex)
        {
            ShowError("Could not read the VST3 preset: " + ex.Message, ex);
            return;
        }

        if (preset == null || string.IsNullOrWhiteSpace(preset.State))
        {
            SetStatus("That file does not contain a VST3 preset.", isError: true);
            return;
        }

        if (!string.Equals(preset.Identifier, vst.Identifier, StringComparison.OrdinalIgnoreCase))
        {
            SetStatus("That preset belongs to a different VST3 plugin.", isError: true);
            return;
        }

        bool applied = await Task.Run(() => vst.ApplyStateBase64(preset.State));
        if (!applied)
        {
            SetStatus("The VST3 plugin did not accept the preset state.", isError: true);
            return;
        }

        SetStatus($"VST3 preset loaded: {Path.GetFileName(dialog.FileName)}");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private sealed class Vst3PresetFile
    {
        public int Version { get; set; } = 1;
        public string PluginName { get; set; } = "";
        public string Identifier { get; set; } = "";
        public string State { get; set; } = "";
    }

    private NodeEntry AddVst3Plugin(string identifier, double x, double y)
    {
        var descriptor = FindVst3Descriptor(identifier);
        var catalogItem = _catalog.Vst3Plugins.FirstOrDefault(item =>
            string.Equals(item.Id, identifier, StringComparison.OrdinalIgnoreCase));
        bool instrument = descriptor?.IsInstrument == true || catalogItem?.IsVst3Instrument == true;
        string name = string.IsNullOrWhiteSpace(descriptor?.Name) ? "VST3 plugin" : descriptor!.Name;
        var processor = Vst3ProcessorFactory.Create(
            identifier,
            start: false,
            allowInstrument: true);
        var modifier = new ModifierNode(name);
        modifier.Add(processor);
        var entry = RegisterModifier(
            modifier,
            x,
            y,
            flavor: "vst3",
            subtitle: instrument ? "VST3 instrument" : "VST3 effect");
        entry.Title = name;
        entry.Vst3MidiEnabled = instrument;
        SetStatus($"Added VST3 {(instrument ? "instrument" : "effect")}: {name}.");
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

    private void OnVst3Changed(string id)
    {
        if (_disposed || !_nodes.TryGetValue(id, out var entry) || entry.Modifier == null)
        {
            return;
        }

        var vst = entry.Modifier.Processors.OfType<IVst3Processor>().FirstOrDefault();
        if (vst == null)
        {
            return;
        }

        if (entry.Title == "VST3 plugin" && !string.IsNullOrWhiteSpace(vst.PluginName))
        {
            entry.Title = vst.PluginName;
        }

        if (entry.Flavor == "vst3")
        {
            string kind = vst.IsInstrument ? "VST3 instrument" : "VST3 effect";
            entry.Subtitle = string.IsNullOrWhiteSpace(vst.Vendor)
                ? kind
                : $"{vst.Vendor} · {kind}";
        }

        if (vst.IsReady && vst.IsInstrument)
        {
            MarkVst3Instrument(vst.Identifier);
            if (!entry.Vst3MidiConfigured && !entry.Vst3MidiEnabled)
            {
                entry.Vst3MidiEnabled = true;
                RefreshVst3MidiTargets();
            }
        }

        if (!string.IsNullOrWhiteSpace(vst.Error))
        {
            SetStatus($"{entry.Title}: {vst.Error}", isError: true);
        }

        // The plugin may have loaded after the chain was built; its latency is
        // only known now. Polling fires while it loads, so rebuild only when the
        // reported latency actually changes instead of on every status tick.
        int latency = vst.LatencySamples;
        bool latencyChanged = latency != entry.Vst3Latency;
        entry.Vst3Latency = latency;
        entry.Vst3Ready = vst.IsReady;
        if (latencyChanged)
        {
            foreach (var output in _graph.Outputs)
            {
                _graph.RebuildRouteProcessors(output);
            }
        }

        PublishGraph();
        PublishTelemetry(force: true);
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

    private void MoveNode(string id, double x, double y)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        double oldX = entry.X;
        double oldY = entry.Y;
        entry.X = x;
        entry.Y = y;
        double newX = entry.X;
        double newY = entry.Y;
        PushAction("Move node",
            undo: () => SetNodePosition(id, oldX, oldY, publish: true),
            redo: () => SetNodePosition(id, newX, newY, publish: true),
            coalesceKey: $"move:{id}");
        PublishGraph();
    }

    private void SetNodePosition(string id, double x, double y, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        entry.X = x;
        entry.Y = y;
        if (publish) PublishGraph();
    }

    private void SetNodeGain(string id, float value)
    {
        value = Math.Clamp(value, 0, 1.5f);
        if (!_nodes.TryGetValue(id, out var entry)) return;
        float old = entry.Source?.Gain ?? entry.Output?.Volume ?? 1;
        if (entry.Source != null) entry.Source.Gain = value;
        if (entry.Output != null) entry.Output.Volume = value;
        PushAction("Change volume",
            undo: () => ApplyNodeGain(id, old, publish: true),
            redo: () => ApplyNodeGain(id, value, publish: true),
            coalesceKey: $"gain:{id}",
            structural: false);
        PublishNodeState(id);
    }

    private void ApplyNodeGain(string id, float value, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        if (entry.Source != null) entry.Source.Gain = value;
        if (entry.Output != null) entry.Output.Volume = value;
        if (publish) PublishNodeState(id);
    }

    private void SetNodeMute(string id, bool muted)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        bool old = entry.Source?.Muted ?? entry.Output?.Muted ?? false;
        ApplyNodeMute(id, muted, publish: true);
        PushAction("Mute node",
            undo: () => ApplyNodeMute(id, old, publish: true),
            redo: () => ApplyNodeMute(id, muted, publish: true),
            structural: false);
    }

    private void ApplyNodeMute(string id, bool muted, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        bool current = entry.Source?.Muted ?? entry.Output?.Muted ?? false;
        if (current == muted)
        {
            if (publish) PublishNodeState(id);
            return;
        }

        if (entry.Source != null)
        {
            entry.Source.Muted = muted;
            if (entry.Source.Kind == SourceKind.Network)
            {
                try
                {
                    if (muted) entry.Source.Stop();
                    else entry.Source.Start();
                }
                catch (Exception ex)
                {
                    SetStatus($"Could not start network input: {ex.Message}", isError: true);
                }
            }
        }

        if (entry.Output != null)
        {
            entry.Output.Muted = muted;
            if (entry.Output.IsNetworkOutput)
            {
                try
                {
                    if (muted) entry.Output.Stop();
                    else entry.Output.Start();
                }
                catch (Exception ex)
                {
                    SetStatus($"Could not start network output: {ex.Message}", isError: true);
                }
            }
        }

        if (publish) PublishNodeState(id);
    }

    private void RetargetApplication(string id, uint processId, string processName)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.Application } source)
        {
            ShowError("That application source is no longer on the canvas.");
            return;
        }

        source.RetargetApplication(processId, processName);
        _graph.EnsureRunning(source);
        SetStatus($"{entry.Title}: following {processName} ({processId}).");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetNodeSolo(string id, bool solo)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        if (entry.Source != null) entry.Source.Solo = solo;
        if (entry.Output != null) entry.Output.Solo = solo;
        PublishNodeState(id);
    }

    private void SetGroupGain(string key, float value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var before = MixerGroupBus.Snapshot(key);
        var after = new MixerGroupSettings
        {
            Gain = Math.Clamp(value, 0f, 2f),
            Muted = before.Muted,
            Solo = before.Solo,
        };
        ApplyGroupState(key, after, publish: true);
        PushAction("Change group volume",
            undo: () => ApplyGroupState(key, before, publish: true),
            redo: () => ApplyGroupState(key, after, publish: true),
            coalesceKey: $"group-gain:{key}");
    }

    private void SetGroupMuted(string key, bool muted)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var before = MixerGroupBus.Snapshot(key);
        var after = new MixerGroupSettings { Gain = before.Gain, Muted = muted, Solo = before.Solo };
        ApplyGroupState(key, after, publish: true);
        PushAction(muted ? "Mute group" : "Unmute group",
            undo: () => ApplyGroupState(key, before, publish: true),
            redo: () => ApplyGroupState(key, after, publish: true));
    }

    private void SetGroupSolo(string key, bool solo)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var before = MixerGroupBus.Snapshot(key);
        var after = new MixerGroupSettings { Gain = before.Gain, Muted = before.Muted, Solo = solo };
        ApplyGroupState(key, after, publish: true);
        PushAction(solo ? "Solo group" : "Unsolo group",
            undo: () => ApplyGroupState(key, before, publish: true),
            redo: () => ApplyGroupState(key, after, publish: true));
    }

    private void ApplyGroupState(string key, MixerGroupSettings state, bool publish)
    {
        MixerGroupBus.SetGain(key, state.Gain);
        MixerGroupBus.SetMuted(key, state.Muted);
        MixerGroupBus.SetSolo(key, state.Solo);
        _settings.MixerGroups ??= new Dictionary<string, MixerGroupSettings>(
            StringComparer.OrdinalIgnoreCase);
        _settings.MixerGroups[key] = state;
        if (publish)
        {
            PublishGroupState(key);
        }
    }

    private void PublishGroupState(string key)
    {
        foreach (var entry in _nodes.Values)
        {
            string? groupKey = entry.Source?.GroupKey ?? entry.Output?.GroupKey;
            if (string.Equals(groupKey, key, StringComparison.OrdinalIgnoreCase))
            {
                PublishNodeState(entry.Id);
            }
        }
    }

    private void SetNodeColor(string id, string color)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        string? normalized = NormalizeNodeColor(color);
        if (string.IsNullOrWhiteSpace(color))
        {
            entry.Color = null;
        }
        else if (normalized == null)
        {
            return;
        }
        else
        {
            entry.Color = normalized;
        }

        SyncEntryGroup(entry);
        PublishGraph();
    }

    private static string? GroupKeyFor(string kind, string? color) =>
        string.IsNullOrWhiteSpace(color) ? null : $"{kind}:{color.Trim().ToUpperInvariant()}";

    private static void SyncEntryGroup(NodeEntry entry)
    {
        if (entry.Source != null)
        {
            entry.Source.GroupKey = entry.GroupId is { Length: > 0 } group
                ? $"source:g:{group}"
                : GroupKeyFor("source", entry.Color);
        }

        if (entry.Output != null)
        {
            entry.Output.GroupKey = entry.GroupId is { Length: > 0 } group
                ? $"output:g:{group}"
                : GroupKeyFor("output", entry.Color);
        }
    }

    private void GroupMixerNodes(string fromId, string toId)
    {
        if (!_nodes.TryGetValue(fromId, out var from) ||
            !_nodes.TryGetValue(toId, out var to) ||
            fromId == toId)
        {
            return;
        }

        bool bothSources = from.Source != null && to.Source != null;
        bool bothOutputs = from.Output != null && to.Output != null;
        if (!bothSources && !bothOutputs)
        {
            SetStatus("Mixer groups can only combine sources with sources or outputs with outputs.", isError: true);
            return;
        }

        string groupId = to.GroupId ?? $"{from.Kind}-{Guid.NewGuid():N}";
        if (from.GroupId == groupId) return;

        string? fromBefore = from.GroupId;
        string? toBefore = to.GroupId;
        void Apply(string? fromGroup, string? toGroup)
        {
            from.GroupId = fromGroup;
            to.GroupId = toGroup;
            SyncEntryGroup(from);
            SyncEntryGroup(to);
            PublishGraph();
        }

        Apply(groupId, groupId);
        PushAction("Group mixer channels",
            undo: () => Apply(fromBefore, toBefore),
            redo: () => Apply(groupId, groupId));
        SetStatus($"Grouped {from.Title} with {to.Title}.");
    }

    private void UngroupMixerGroup(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return;
        var members = _nodes.Values.Where(entry =>
            string.Equals(entry.GroupId, groupId, StringComparison.Ordinal)).ToList();
        if (members.Count == 0) return;

        var before = members.Select(entry => (Entry: entry, Group: entry.GroupId)).ToList();
        void Apply(string? group)
        {
            foreach (var item in before)
            {
                item.Entry.GroupId = group;
                SyncEntryGroup(item.Entry);
            }
            PublishGraph();
        }

        Apply(null);
        PushAction("Ungroup mixer channels",
            undo: () => Apply(groupId),
            redo: () => Apply(null));
        SetStatus("Mixer group dissolved.");
    }

    private static string? NormalizeNodeColor(string? color) =>
        !string.IsNullOrWhiteSpace(color) && color.Length == 7 && color[0] == '#' &&
        color.Skip(1).All(Uri.IsHexDigit)
            ? color.ToUpperInvariant()
            : null;

    private void SetParameter(BridgeMessage message)
    {
        string id = String(message, "id");
        int processorIndex = (int)Number(message, "processor");
        int parameterIndex = (int)Number(message, "parameter");
        float value = (float)Number(message, "value");
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            processorIndex < 0 || processorIndex >= entry.Modifier.Processors.Count ||
            entry.Modifier.Processors[processorIndex] is not IParameterizedProcessor parameterized ||
            parameterIndex < 0 || parameterIndex >= parameterized.Parameters.Count)
        {
            return;
        }

        if (!float.IsFinite(value))
        {
            return;
        }

        var parameter = parameterized.Parameters[parameterIndex];
        value = Math.Clamp(value, parameter.Min, parameter.Max);
        if (parameter.IsInteger) value = MathF.Round(value);
        float old = parameter.Get();
        int latencyBefore = parameterized is IAudioProcessor audioBefore ? audioBefore.LatencySamples : 0;
        parameter.Set(value);
        if (parameterized is IAudioProcessor audioAfter && audioAfter.LatencySamples != latencyBefore)
        {
            _graph.RefreshModifiers();
        }
        string key = $"param:{id}:{processorIndex}:{parameterIndex}";
        PushAction($"Change {parameter.Name}",
            undo: () => ApplyParameter(id, processorIndex, parameterIndex, old, publish: true),
            redo: () => ApplyParameter(id, processorIndex, parameterIndex, value, publish: true),
            coalesceKey: key);
        PublishParameterChange(id, processorIndex, parameterIndex);
    }

    private void PublishParameterChange(string id, int processorIndex, int parameterIndex)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            processorIndex < 0 || processorIndex >= entry.Modifier.Processors.Count ||
            entry.Modifier.Processors[processorIndex] is not IParameterizedProcessor parameterized ||
            parameterIndex < 0 || parameterIndex >= parameterized.Parameters.Count)
        {
            return;
        }

        Post("param", new
        {
            id,
            processor = processorIndex,
            parameter = parameterIndex,
            value = parameterized.Parameters[parameterIndex].Get(),
        });
    }

    private void ApplyParameter(string id, int processorIndex, int parameterIndex, float value, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            processorIndex < 0 || processorIndex >= entry.Modifier.Processors.Count ||
            entry.Modifier.Processors[processorIndex] is not IParameterizedProcessor parameterized ||
            parameterIndex < 0 || parameterIndex >= parameterized.Parameters.Count)
        {
            return;
        }

        if (!float.IsFinite(value))
        {
            return;
        }

        var parameter = parameterized.Parameters[parameterIndex];
        value = Math.Clamp(value, parameter.Min, parameter.Max);
        if (parameter.IsInteger) value = MathF.Round(value);
        int latencyBefore = parameterized is IAudioProcessor audioBefore ? audioBefore.LatencySamples : 0;
        parameter.Set(value);
        if (parameterized is IAudioProcessor audioAfter && audioAfter.LatencySamples != latencyBefore)
        {
            _graph.RefreshModifiers();
        }
        if (publish) PublishGraph();
    }

    private void SetEffectEnabled(string id, bool enabled)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        bool old = entry.Modifier.Enabled;
        ApplyEffectEnabled(id, enabled, publish: true);
        PushAction(enabled ? "Enable effect" : "Bypass effect",
            undo: () => ApplyEffectEnabled(id, old, publish: true),
            redo: () => ApplyEffectEnabled(id, enabled, publish: true),
            structural: false);
        SetStatus($"{entry.Title}: {(enabled ? "enabled" : "bypassed")}.");
    }

    private void RetryEffectChain(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        entry.Modifier.ClearChainFault();
        _graph.RefreshModifiers();
        PublishGraph();
        SetStatus($"{entry.Title}: effect chain retried.");
    }

    private void ApplyEffectEnabled(string id, bool enabled, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        entry.Modifier.Enabled = enabled;
        foreach (var output in _graph.Outputs)
        {
            // The graph renderer reads Modifier.Enabled every block and
            // crossfades wet/dry in place. Recompiling would reset that fade
            // and make the bypass click. Only non-graph outputs need their
            // cloned chains rebuilt.
            if (!output.UsesGraphEngine)
            {
                _graph.RebuildRouteProcessors(output);
            }
        }

        if (publish) PublishNodeState(id);
    }

    private void SetModifierParallel(string id, bool parallel)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        bool old = entry.Modifier.Parallel;
        ApplyModifierParallel(id, parallel, publish: true);
        PushAction(parallel ? "Enable parallel send" : "Disable parallel send",
            undo: () => ApplyModifierParallel(id, old, publish: true),
            redo: () => ApplyModifierParallel(id, parallel, publish: true),
            structural: false);
    }

    private void ApplyModifierParallel(string id, bool parallel, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        _graph.WithEngineLock(() =>
        {
            entry.Modifier.Parallel = parallel;
            _graph.RefreshModifiers();
        });
        if (publish) PublishNodeState(id);
    }

    private void SetModifierSend(string id, float value)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        float old = entry.Modifier.Send;
        float send = Math.Clamp(value, 0f, 1f);
        ApplyModifierSend(id, send, publish: true);
        PushAction("Change send amount",
            undo: () => ApplyModifierSend(id, old, publish: true),
            redo: () => ApplyModifierSend(id, send, publish: true),
            coalesceKey: $"send:{id}",
            structural: false);
    }

    private void ApplyModifierSend(string id, float value, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        _graph.UpdateModifierSend(entry.Modifier, value);
        if (publish) PublishNodeState(id);
    }

    private void ResetLoudness(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        foreach (var loudness in entry.Modifier.Processors.OfType<LoudnessProcessor>())
        {
            LoudnessProcessor.ResetTap(loudness.TapId);
        }

        PublishTelemetry(force: true);
    }

    private void SetDbMeterOrientation(string id, bool vertical)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null)
        {
            return;
        }

        var meter = entry.Modifier.Processors.OfType<DbMeterProcessor>().FirstOrDefault();
        if (meter == null)
        {
            return;
        }

        meter.IsVertical = vertical;
        SetStatus($"{entry.Title}: {(vertical ? "vertical" : "horizontal")} meter.");
        PublishTelemetry(force: true);
    }

    private void RenameNode(string id, string title)
    {
        if (!_nodes.TryGetValue(id, out var entry) || string.IsNullOrWhiteSpace(title)) return;
        string old = entry.Title;
        title = title.Trim();
        title = title.Length > 80 ? title[..80] : title;
        if (FindTimelineTrackForNode(id) is { } timelineTrack)
        {
            RenameTimelineTrack(timelineTrack.Id, title);
            return;
        }

        ApplyRename(id, title, publish: true);
        PushAction("Rename node",
            undo: () => ApplyRename(id, old, publish: true),
            redo: () => ApplyRename(id, title, publish: true));
        SetStatus($"Renamed node to {title}.");
    }

    private void ApplyRename(string id, string title, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        entry.Title = title;
        if (entry.Source != null) entry.Source.Title = title;
        if (entry.Output != null) entry.Output.Title = title;
        if (entry.Modifier != null) entry.Modifier.Title = title;
        if (publish) PublishGraph();
    }

    /// <summary>
    /// Connects two nodes with a default audio cable when their roles allow it.
    /// Mirrors <see cref="ConnectNodes"/> validation so an overlap drop never
    /// opens an error dialog. Returns the new link, or null when no safe
    /// connection exists.
    /// </summary>
    private LinkEntry? TryAutoConnect(NodeEntry a, NodeEntry b)
    {
        if (a.Id == b.Id)
        {
            return null;
        }

        NodeEntry from;
        NodeEntry to;
        if (CanProvideAudio(a) && CanReceiveAudio(b))
        {
            from = a;
            to = b;
        }
        else if (CanProvideAudio(b) && CanReceiveAudio(a))
        {
            from = b;
            to = a;
        }
        else
        {
            return null;
        }

        if (WouldCreateCycle(from.Id, to.Id) ||
            _links.Any(link => link.From == from.Id && link.To == to.Id &&
                               link.Kind != "sidechain" && link.Kind != "barge-key"))
        {
            return null;
        }

        try
        {
            var link = ConnectEntries(from, to, publish: false);
            link.Enabled = true;
            ApplyLinkRouting(link, publish: false);
            SetStatus($"Connected {from.Title} to {to.Title}.");
            return link;
        }
        catch (Exception ex)
        {
            AppLog.Warning($"Could not auto-connect '{from.Title}' to '{to.Title}': {ex.Message}");
            return null;
        }
    }

    private static bool CanProvideAudio(NodeEntry entry) =>
        entry.Source != null || entry.Modifier != null;

    private static bool CanReceiveAudio(NodeEntry entry) =>
        entry.Output != null || entry.Modifier != null;

    private void ConnectNodes(string fromId, string toId, string kind = "", float gain = 1, bool enabled = true)
    {
        if (!_nodes.TryGetValue(fromId, out var from) || !_nodes.TryGetValue(toId, out var to) || fromId == toId)
        {
            SetStatus("Choose a source or modifier OUT and a modifier or output IN.", isError: true);
            return;
        }

        bool sidechain = string.Equals(kind, "sidechain", StringComparison.OrdinalIgnoreCase);
        bool barge = string.Equals(kind, "barge-key", StringComparison.OrdinalIgnoreCase);
        if (!sidechain && !barge && WouldCreateCycle(fromId, toId))
        {
            SetStatus("That cable would create an audio loop.", isError: true);
            return;
        }

        if (sidechain &&
            ((from.Source == null && from.Modifier == null) || to.Modifier == null ||
             !to.Modifier.Processors.Any(SidechainRouting.Supports)))
        {
            SetStatus("Connect a source or effect output to a modifier that supports sidechain input.", isError: true);
            return;
        }

        if (barge && (from.Modifier == null ||
                      !from.Modifier.Processors.Any(processor => processor is TranscriptionProcessor or TranslatorProcessor) ||
                      to.Source?.Kind != SourceKind.Tts))
        {
            SetStatus("Connect a transcriber or translator output to a TTS key input.", isError: true);
            return;
        }

        if (barge && string.Equals(to.TtsSourceNodeId, from.Id, StringComparison.Ordinal))
        {
            SetStatus("A TTS node cannot use its own text source as a barge-in key.", isError: true);
            return;
        }

        if (_links.Any(link => link.From == fromId && link.To == toId &&
                               (barge
                                   ? link.Kind == "barge-key"
                                   : sidechain
                                       ? link.Kind == "sidechain"
                                       : link.Kind != "sidechain" && link.Kind != "barge-key")))
        {
            SetStatus("Those nodes are already connected.", isError: true);
            return;
        }

        var link = ConnectEntries(from, to, gain: gain, publish: false,
            kind: barge ? "barge-key" : sidechain ? "sidechain" : null);
        link.Enabled = enabled;
        ApplyLinkRouting(link, publish: false);
        PushConnect(link);
        SetStatus(barge
            ? $"Connected {from.Title} as a TTS barge-in key."
            : sidechain
                ? $"Connected {from.Title} as a sidechain key."
                : $"Connected {from.Title} to {to.Title}.");
        PublishGraph();
    }

    private bool WouldCreateCycle(string fromId, string toId)
    {
        var pending = new Stack<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        pending.Push(toId);
        while (pending.Count > 0)
        {
            string id = pending.Pop();
            if (string.Equals(id, fromId, StringComparison.Ordinal))
            {
                return true;
            }

            if (!seen.Add(id))
            {
                continue;
            }

            foreach (var link in _links)
            {
                if (link.From == id && link.Kind is not ("sidechain" or "barge-key"))
                {
                    pending.Push(link.To);
                }
            }
        }

        return false;
    }

    private LinkEntry ConnectEntries(NodeEntry from, NodeEntry to, float gain = 1, bool publish = false, string? linkId = null, string? kind = null)
    {
        if (to.Output != null)
        {
            // Inactive file recorders join the graph lazily, on first route.
            _graph.AddOutputNode(to.Output);
        }

        if (kind == "barge-key")
        {
            // Control-only cable: speech activity from the producer stops the
            // connected TTS; nothing is routed through the audio graph.
        }
        else if (kind == "sidechain")
        {
            if (to.Modifier == null ||
                !to.Modifier.Processors.Any(SidechainRouting.Supports))
            {
                throw new InvalidOperationException($"Cannot use {from.Title} as a sidechain key for {to.Title}.");
            }

            if (from.Source != null)
            {
                _graph.ConnectSourceToModifierSidechain(from.Source, to.Modifier);
            }
            else if (from.Modifier != null)
            {
                _graph.ConnectModifierToModifierSidechain(from.Modifier, to.Modifier);
            }
            else
            {
                throw new InvalidOperationException($"Cannot use {from.Title} as a sidechain key for {to.Title}.");
            }

            SetNoteKey(from, to, true);
        }
        else if (from.Source != null && to.Output != null)
        {
            kind = "direct";
            _graph.Connect(from.Source, to.Output, gain);
        }
        else if (from.Source != null && to.Modifier != null)
        {
            kind = "source-modifier";
            _graph.ConnectSourceToModifier(from.Source, to.Modifier);
        }
        else if (from.Modifier != null && to.Output != null)
        {
            kind = "modifier-output";
            _graph.ConnectModifierToOutput(from.Modifier, to.Output, gain);
        }
        else if (from.Modifier != null && to.Modifier != null)
        {
            kind = "modifier-modifier";
            _graph.ConnectModifierToModifier(from.Modifier, to.Modifier);
        }
        else
        {
            throw new InvalidOperationException($"Cannot connect {from.Title} to {to.Title}.");
        }

        var link = new LinkEntry
        {
            Id = linkId ?? Guid.NewGuid().ToString("N"),
            From = from.Id,
            To = to.Id,
            Kind = kind!,
            Gain = gain,
        };
        _links.Add(link);
        InvalidateLinkIndex();
        SyncMixerInput(link);
        if (to.Output != null)
        {
            DisableNativeOnSharedOutput(to.Output);
        }

        if (_running) AutoEnableNativeRoutes();
        if (publish) PublishGraph();
        return link;
    }

    private void DisconnectLink(string id)
    {
        var link = _links.FirstOrDefault(item => item.Id == id);
        if (link == null) return;
        var captured = CloneLink(link);
        RemoveLinkInternal(link);
        PushDisconnect(captured);
        SetStatus("Cable disconnected.");
        PublishGraph();
    }

    private void RemoveLinkInternal(LinkEntry link, bool releaseNative = true)
    {
        var current = _links.FirstOrDefault(item => item.Id == link.Id);
        if (current == null)
        {
            return;
        }

        RemoveMixerInput(current);
        if (releaseNative && current.Native)
        {
            DisableNativeChainForLink(current);
        }

        if (_nodes.TryGetValue(current.From, out var from) && _nodes.TryGetValue(current.To, out var to))
        {

            switch (current.Kind)
            {
                case "direct" when from.Source != null && to.Output != null:
                    _graph.Disconnect(from.Source, to.Output);
                    break;
                case "sidechain" when from.Source != null && to.Modifier != null:
                    _graph.DisconnectSourceFromModifierSidechain(from.Source, to.Modifier);
                    break;
                case "sidechain" when from.Modifier != null && to.Modifier != null:
                    _graph.DisconnectModifierFromModifierSidechain(from.Modifier, to.Modifier);
                    break;
                case "source-modifier" when from.Source != null && to.Modifier != null:
                    _graph.DisconnectSourceFromModifier(from.Source, to.Modifier);
                    break;
                case "modifier-output" when from.Modifier != null && to.Output != null:
                    _graph.DisconnectModifierFromOutput(from.Modifier, to.Output);
                    break;
                case "modifier-modifier" when from.Modifier != null && to.Modifier != null:
                    _graph.DisconnectModifierFromModifier(from.Modifier, to.Modifier);
                    break;
            }

            if (current.Kind == "sidechain")
            {
                SetNoteKey(from, to, false);
            }
        }

        _links.Remove(current);
        InvalidateLinkIndex();
        if (_nodes.TryGetValue(current.To, out var removedTarget) && removedTarget.Output != null)
        {
            TryRestoreNativeFallback(removedTarget.Output);
        }
    }

    private void DisconnectNode(string id)
    {
        var links = _links.Where(link => link.From == id || link.To == id).Select(CloneLink).ToList();
        if (links.Count == 0) return;

        foreach (var link in _links.Where(link => link.From == id || link.To == id).ToList())
        {
            RemoveLinkInternal(link);
        }

        PushAction("Disconnect routes",
            undo: () =>
            {
                RestoreLinks(links);
                PublishGraph();
            },
            redo: () =>
            {
                foreach (var link in links) RemoveLinkInternal(link);
                PublishGraph();
            });

        SetStatus("Node routes disconnected.");
        PublishGraph();
    }

    private void AddRouteCheckTestTone()
    {
        var output = _nodes.Values.FirstOrDefault(entry =>
            entry.Output != null && !entry.Output.IsFileRecorder && !entry.Output.IsNetworkOutput);
        if (output == null)
        {
            ShowError("Add an output before testing the route.");
            return;
        }

        ClearRouteCheckTestTone(announce: false);

        var existing = _nodes.Values.FirstOrDefault(entry =>
            entry.Source is { Kind: SourceKind.Tone } source &&
            string.Equals(source.Title, "Route test tone", StringComparison.Ordinal));
        NodeEntry toneEntry;
        bool createdNode = false;
        if (existing?.Source is { } toneSource)
        {
            toneEntry = existing;
            toneSource.SetTone(1000f, ToneWaveform.Sine, -30f);
        }
        else
        {
            var tone = new SourceNode("Route test tone", SourceKind.Tone);
            tone.SetTone(1000f, ToneWaveform.Sine, -30f);
            toneEntry = RegisterSource(tone, 80, 520);
            createdNode = true;
        }

        bool addedLink = false;
        LinkEntry? link = _links.FirstOrDefault(item =>
            item.From == toneEntry.Id && item.To == output.Id && item.Enabled);
        if (link == null)
        {
            link = ConnectEntries(toneEntry, output);
            addedLink = true;
        }

        if (!_running)
        {
            StartRouting();
        }

        _routeTestToneNodeId = toneEntry.Id;
        _routeTestToneLinkId = link?.Id;
        _routeTestToneOutputTitle = output.Title;
        _routeTestToneLinkAdded = addedLink;
        _routeTestToneNodeCreated = createdNode;
        _routeTestToneTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _routeTestToneTimer.Tick += OnRouteTestToneExpired;
        _routeTestToneTimer.Start();

        PublishGraph();
        SetStatus($"Test tone connected to {output.Title} for 10 seconds.");
    }

    private void OnRouteTestToneExpired(object? sender, EventArgs e)
    {
        if (sender is DispatcherTimer timer)
        {
            timer.Stop();
            timer.Tick -= OnRouteTestToneExpired;
        }

        if (ReferenceEquals(_routeTestToneTimer, sender))
        {
            _routeTestToneTimer = null;
        }

        ClearRouteCheckTestTone();
    }

    private void ClearRouteCheckTestTone(bool announce = true)
    {
        _routeTestToneTimer?.Stop();
        if (_routeTestToneTimer != null)
        {
            _routeTestToneTimer.Tick -= OnRouteTestToneExpired;
            _routeTestToneTimer = null;
        }

        string? nodeId = _routeTestToneNodeId;
        string? linkId = _routeTestToneLinkId;
        string? outputTitle = _routeTestToneOutputTitle;
        bool addedLink = _routeTestToneLinkAdded;
        bool createdNode = _routeTestToneNodeCreated;
        _routeTestToneNodeId = null;
        _routeTestToneLinkId = null;
        _routeTestToneOutputTitle = null;
        _routeTestToneLinkAdded = false;
        _routeTestToneNodeCreated = false;

        bool changed = false;
        if (addedLink && linkId != null)
        {
            var link = _links.FirstOrDefault(item => item.Id == linkId);
            if (link != null)
            {
                RemoveLinkInternal(link);
                changed = true;
            }
        }

        if (createdNode && nodeId != null && _nodes.TryGetValue(nodeId, out _) &&
            !_links.Any(link => link.From == nodeId || link.To == nodeId))
        {
            RemoveEntryInternal(nodeId);
            changed = true;
        }

        if (changed)
        {
            PublishGraph();
            if (announce)
            {
                SetStatus(outputTitle == null
                    ? "Test tone removed."
                    : $"Test tone disconnected from {outputTitle}.");
            }
        }
    }

    private void RememberAppRoutes(NodeEntry entry)
    {
        if (entry.Source is not { Kind: SourceKind.Application } source ||
            string.IsNullOrWhiteSpace(source.ProcessName))
        {
            return;
        }

        var routes = new List<AppRouteMemory.SavedRoute>();
        foreach (var link in _links.Where(link => link.From == entry.Id))
        {
            if (!_nodes.TryGetValue(link.To, out var target) || target.Id == entry.Id)
            {
                continue;
            }

            routes.Add(new AppRouteMemory.SavedRoute
            {
                TargetControlId = target.ControlId,
                TargetTitle = target.Title,
                Kind = link.Kind,
                Gain = link.Gain,
                Native = link.Native,
            });
        }

        AppRouteMemory.Remember(source.ProcessName, routes);
    }

    private List<LinkEntry> RestoreSavedAppRoutes(NodeEntry entry)
    {
        var restoredLinks = new List<LinkEntry>();
        if (!_settings.RestoreAppRoutes ||
            entry.Source is not { Kind: SourceKind.Application } source)
        {
            return restoredLinks;
        }

        int restored = 0;
        foreach (var saved in AppRouteMemory.Load(source.ProcessName))
        {
            NodeEntry? target = _nodes.Values.FirstOrDefault(candidate =>
                candidate.Id != entry.Id &&
                !string.IsNullOrWhiteSpace(saved.TargetControlId) &&
                string.Equals(candidate.ControlId, saved.TargetControlId, StringComparison.Ordinal));
            target ??= _nodes.Values.FirstOrDefault(candidate =>
                candidate.Id != entry.Id &&
                !string.IsNullOrWhiteSpace(saved.TargetTitle) &&
                string.Equals(candidate.Title, saved.TargetTitle, StringComparison.Ordinal));
            if (target == null || _links.Any(link => link.From == entry.Id && link.To == target.Id))
            {
                continue;
            }

            try
            {
                var link = ConnectEntries(entry, target, saved.Gain, kind: saved.Kind);
                link.Native = saved.Native;
                if (saved.Native)
                {
                    ApplyLinkRouting(link, publish: false);
                }

                restoredLinks.Add(link);
                restored++;
            }
            catch
            {
                // A target that no longer accepts this route is left alone.
            }
        }

        if (restored > 0)
        {
            SetStatus($"Restored {restored} saved route{(restored == 1 ? "" : "s")} for {source.ProcessName}.");
        }

        return restoredLinks;
    }

    private void RemoveNode(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        RememberAppRoutes(entry);
        var snapshot = CaptureNode(entry);
        var links = _links.Where(link => link.From == id || link.To == id).Select(CloneLink).ToList();
        var upstream = entry.Modifier == null
            ? new List<LinkEntry>()
            : links.Where(link => link.To == id && link.Kind != "sidechain").ToList();
        var downstream = entry.Modifier == null
            ? new List<LinkEntry>()
            : links.Where(link => link.From == id && link.Kind != "sidechain").ToList();
        var bridges = new List<LinkEntry>();

        RemoveEntryInternal(id);
        CreateBridges(upstream, downstream, bridges);

        PushAction("Remove node",
            undo: () =>
            {
                foreach (var bridge in bridges) RemoveLinkInternal(bridge);
                bridges.Clear();
                RestoreNodeSnapshot(snapshot);
                RestoreLinks(links);
                PublishGraph();
            },
            redo: () =>
            {
                RemoveEntryInternal(entry.Id);
                CreateBridges(upstream, downstream, bridges);
                PublishGraph();
            });

        SetStatus($"Removed {entry.Title}.");
        PublishGraph();
    }

    /// <summary>
    /// Keeps a chain intact when its middle node is removed: every upstream
    /// node is joined to every downstream node that the removed node fed.
    /// </summary>
    private void CreateBridges(List<LinkEntry> upstream, List<LinkEntry> downstream, List<LinkEntry> bridges)
    {
        bridges.Clear();
        foreach (var incoming in upstream)
        {
            if (!_nodes.TryGetValue(incoming.From, out var from)) continue;

            foreach (var outgoing in downstream)
            {
                if (!_nodes.TryGetValue(outgoing.To, out var to) || from.Id == to.Id) continue;
                if (_links.Any(link => link.From == from.Id && link.To == to.Id && link.Kind != "sidechain")) continue;

                try
                {
                    var bridge = ConnectEntries(from, to, incoming.Gain);
                    if (to.Modifier is { IsMixer: true })
                    {
                        bridge.Gain = outgoing.Gain;
                        bridge.Pan = outgoing.Pan;
                        bridge.DelayMs = outgoing.DelayMs;
                        bridge.Enabled = outgoing.Enabled;
                        bridge.Solo = outgoing.Solo;
                        bridge.BusB = outgoing.BusB;
                        bridge.Inverted = outgoing.Inverted;
                        ApplyLinkRouting(bridge, publish: false);
                        SyncMixerInput(bridge);
                    }

                    bridges.Add(bridge);
                }
                catch
                {
                    // A stale endpoint should not prevent removing the node.
                }
            }
        }
    }

    private void RemoveEntryInternal(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        if (string.Equals(_chat.Snapshot().OwnerNodeId, id, StringComparison.Ordinal))
        {
            _chat.Stop();
        }

        entry.TranslatorText?.Dispose();
        entry.TranslatorText = null;
        _networkIncomingText.Remove(id);
        foreach (var candidate in _nodes.Values)
        {
            if (string.Equals(candidate.TtsSourceNodeId, id, StringComparison.Ordinal))
            {
                candidate.TtsSourceNodeId = null;
                candidate.TtsSpokenLength = 0;
            }

            if (!string.Equals(candidate.TranslatorTextSourceId, id, StringComparison.Ordinal))
            {
                continue;
            }

            candidate.TranslatorTextSourceId = null;
            candidate.TranslatorText?.Dispose();
            candidate.TranslatorText = null;
        }

        bool linked = _links.Any(link => link.From == id || link.To == id);
        bool hasTap = entry.Modifier?.Processors.Any(processor => processor is ITapProcessor) == true;
        bool affectsEngine = linked || hasTap;
        foreach (var link in _links.Where(link => link.From == id || link.To == id).ToList())
        {
            RemoveLinkInternal(link);
        }

        if (entry.Source != null) _graph.RemoveSource(entry.Source, affectsEngine);
        if (entry.Output != null) _graph.RemoveOutput(entry.Output, affectsEngine || entry.Output.IsRunning);
        if (entry.Modifier != null)
        {
            foreach (var processor in entry.Modifier.Processors)
            {
                CleanupTapProcessor(processor);
            }

            _graph.RemoveModifier(entry.Modifier, affectsEngine);
        }

        _nodes.Remove(id);
        RemoveApplicationProcessMonitor(id);
        _generatorSources.TryRemove(id, out _);
        _modifierNodes.TryRemove(id, out _);
        _timelineInstruments.TryRemove(id, out _);
        RefreshTimelineInstrumentSnapshot();
        _timelineMidiChannels.TryRemove(id, out _);
        if (string.Equals(_instrumentTakeNodeId, id, StringComparison.Ordinal))
        {
            AbortInstrumentTake();
        }
        if (string.Equals(_midiRecordNodeId, id, StringComparison.Ordinal))
        {
            AbortMidiRecord();
        }
        ReleaseFrozenProxyPath(entry.Source?.FilePath);
        _nodeClipHoldUntil.Remove(id);
        _spectrogramCursors.Remove(id);
        _telemetryText.Remove(id);
        _midiBindings.RemoveAll(binding => binding.NodeId == id);
        if (_midiLearnTarget?.NodeId == id)
        {
            _midiLearnTarget = null;
        }
    }

    private static void CleanupTapProcessor(IAudioProcessor processor)
    {
        switch (processor)
        {
            case TranscriptionProcessor transcriber:
            {
                int tapId = transcriber.TapId;
                TranscriptionProcessor.RemoveTap(tapId);
                ThreadPool.QueueUserWorkItem(_ => TranscriptionRegistry.Stop(tapId));
                break;
            }
            case TranslatorProcessor translator:
            {
                int tapId = translator.TapId;
                TranscriptionProcessor.RemoveTap(tapId);
                ThreadPool.QueueUserWorkItem(_ => TranslationRegistry.Stop(tapId));
                break;
            }
            case SpectrumProcessor spectrum:
                SpectrumProcessor.RemoveTap(spectrum.TapId);
                break;
            case SpectrogramProcessor spectrogram:
                SpectrogramProcessor.RemoveTap(spectrogram.TapId);
                break;
            case WaveformProcessor waveform:
                WaveformProcessor.RemoveTap(waveform.TapId);
                break;
            case DbMeterProcessor dbMeter:
                DbMeterProcessor.RemoveTap(dbMeter.TapId);
                break;
            case LoudnessProcessor loudness:
                LoudnessProcessor.RemoveTap(loudness.TapId);
                break;
            case NoteDetectorProcessor note:
                NoteDetectorProcessor.RemoveTap(note.TapId);
                break;
            case ChainProcessor chain:
                foreach (var inner in chain.Processors)
                {
                    CleanupTapProcessor(inner);
                }
                break;
            case ParallelChainProcessor parallel:
                foreach (var inner in parallel.Processors)
                {
                    CleanupTapProcessor(inner);
                }
                break;
        }
    }

    private void ClearGraph()
    {
        CancelTimelineCountIn();
        AbortTimelineRecording();
        AbortInstrumentTake();
        AbortMidiRecord();
        _timeline?.Dispose();
        _timeline = null;
        _graph.AutoRun = false;
        foreach (var entry in _nodes.Values)
        {
            if (entry.Modifier == null)
            {
                continue;
            }

            foreach (var processor in entry.Modifier.Processors)
            {
                CleanupTapProcessor(processor);
            }
        }

        TranscriptionRegistry.StopAll();
        TranslationRegistry.StopAll();
        DisposeInactiveOutputs();
        _graph.Dispose();
        _graph = new AudioGraph { AutoRun = false };
        _nodes.Clear();
        ClearApplicationProcessTracking();
        _generatorSources.Clear();
        _modifierNodes.Clear();
        _timelineInstruments.Clear();
        RefreshTimelineInstrumentSnapshot();
        _timelineMidiChannels.Clear();
        _links.Clear();
        InvalidateLinkIndex();
        _frames.Clear();
        _spectrogramCursors.Clear();
        _nativeFallbackSources.Clear();
        ClearMidiBindings();
        _running = false;
        PublishTelemetry();
    }

    /// <summary>Disposes recorders that are not in the render graph yet.</summary>
    private void DisposeInactiveOutputs()
    {
        foreach (var entry in _nodes.Values)
        {
            if (entry.Output is { } output && !_graph.Outputs.Contains(output))
            {
                output.Dispose();
            }
        }
    }

    private void StartRouting()
    {
        EnsureAppCatalogForRouting();
        if (_routingStopTask is { IsCompleted: false })
        {
            _restartAfterStop = true;
            SetStatus("Stopping routing; start is queued.");
            return;
        }

        if (_routingStartTask is { IsCompleted: false })
        {
            return;
        }

        _routingStartTask = StartRoutingAsync();
    }

    private async Task StartRoutingAsync()
    {
        try
        {
            if (_disposed)
            {
                return;
            }

            _routingFaultStopped = false;
            string? endpointConflict = FindOutputEndpointConflict();
            if (endpointConflict != null)
            {
                ShowError(endpointConflict);
                return;
            }

            ApplyAsioEngineTiming();
            _graph.AutoRun = true;
            _graph.StartEngine();
            int started = 0;
            int recordings = 0;
            int armed = 0;
            int unarmed = 0;
            int playersWithoutFile = 0;
            var outputsToStart = new List<(string Title, OutputNode Output)>();
            var sourcesToStart = new List<(string Title, SourceNode Source)>();

            // Recorder setup touches files and controller state, so keep it on
            // the UI thread. Ordinary endpoints are initialized below.
            foreach (var entry in _nodes.Values)
            {
                if (entry.Output is not { IsRunning: false } output)
                {
                    continue;
                }

                try
                {
                    if (output.IsNetworkOutput && output.Muted)
                    {
                        continue;
                    }

                    if (output.IsFileRecorder)
                    {
                        if (!output.AutoStart)
                        {
                            continue;
                        }

                        if (output.RecorderMode == RecorderMode.On)
                        {
                            if (StartRecorder(entry, output, autoStarted: true)) recordings++;
                            else if (!output.AutoSave && !output.HasRecordingPath) unarmed++;
                        }
                        else if (output.RecorderMode == RecorderMode.Armed)
                        {
                            armed++;
                            if (!output.AutoSave && !output.HasRecordingPath) unarmed++;
                        }
                        else if (!output.AutoSave && !output.HasRecordingPath)
                        {
                            unarmed++;
                        }

                        continue;
                    }

                    outputsToStart.Add((entry.Title, output));
                }
                catch (Exception ex)
                {
                    ShowError($"Could not start '{entry.Title}': {ex.Message}", ex,
                        "Retry routing", "retry-routing");
                }
            }

            foreach (var entry in _nodes.Values)
            {
                if (entry.Source is not { IsRunning: false } source)
                {
                    continue;
                }

                if (source.Kind == SourceKind.Tts)
                {
                    continue;
                }
                if (source.Kind == SourceKind.File && !source.HasFile)
                {
                    playersWithoutFile++;
                    continue;
                }

                if (source.Kind == SourceKind.Network && source.Muted)
                {
                    continue;
                }

                sourcesToStart.Add((entry.Title, source));
            }

            SetStatus("Starting routing...");
            PublishGraph();
            PublishTelemetry(force: true);

            var errors = new List<string>();
            await Task.Run(() =>
            {
                foreach (var item in outputsToStart)
                {
                    try
                    {
                        item.Output.Start();
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"Could not start '{item.Title}': {ex.Message}");
                    }
                }

                foreach (var item in sourcesToStart)
                {
                    try
                    {
                        item.Source.Start();
                        started++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"Could not start '{item.Title}': {ex.Message}");
                    }
                }
            }).ConfigureAwait(true);

            if (_disposed)
            {
                return;
            }

            foreach (string error in errors)
            {
                ShowError(error, null, "Retry routing", "retry-routing");
            }

            AutoEnableNativeRoutes();
            ActivateNativeRoutes();
            _graph.StartEngine();
            RefreshApplicationProcessMonitors();
            EnsureApplicationProcessWatch();
            _running = _graph.AutoRun;
            SetAudioPriorityBoost(_running);
            int outputCount = _graph.Outputs.Count;
            string recordingNote = recordings > 0 ? $", {recordings} recording(s)" : string.Empty;
            string armedNote = armed > 0 ? $", {armed} armed" : string.Empty;
            string unarmedNote = unarmed > 0 ? $"; {unarmed} recorder(s) need a file" : string.Empty;
            string playerNote = playersWithoutFile > 0
                ? $"; {playersWithoutFile} file player(s) need a file"
                : string.Empty;
            SetStatus($"Routing started \u2014 {started} source(s), {outputCount} output(s){recordingNote}{unarmedNote}{playerNote}.");
            PublishGraph();
            PublishTelemetry(force: true);
            WarnIfWindows10LowLatencySampleRate();
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                ShowError("Routing could not start: " + ex.Message, ex,
                    "Retry routing", "retry-routing");
            }
        }
        finally
        {
            _routingStartTask = null;
        }
    }
    private void StopRouting() => _ = StopRoutingAsync();

    /// <summary>
    /// Realtek ASIO is a WASAPI shim over the Realtek HD Audio endpoint. A
    /// WASAPI output on that same endpoint (or the endpoint properties dialog)
    /// reopens the device under the ASIO driver and has crashed
    /// <c>rthdasio64.dll</c>. Keep one path per physical endpoint.
    /// </summary>
    private static bool SamePhysicalEndpoint(OutputNode a, OutputNode b)
    {
        if (ReferenceEquals(a, b) ||
            a.IsFileRecorder || b.IsFileRecorder ||
            a.IsNetworkOutput || b.IsNetworkOutput ||
            a.IsAsioOutput == b.IsAsioOutput)
        {
            return false;
        }

        OutputNode asio = a.IsAsioOutput ? a : b;
        OutputNode wasapi = a.IsAsioOutput ? b : a;
        string driver = AsioIds.NameFromId(asio.DeviceId);
        return driver.Contains("Realtek", StringComparison.OrdinalIgnoreCase) &&
               wasapi.Title.Contains("Realtek", StringComparison.OrdinalIgnoreCase);
    }

    private string? FindOutputEndpointConflict()
    {
        var outputs = _nodes.Values
            .Select(entry => entry.Output)
            .Where(output => output != null && !output.IsFileRecorder && !output.IsNetworkOutput)
            .Cast<OutputNode>()
            .ToList();
        for (int i = 0; i < outputs.Count; i++)
        {
            for (int j = i + 1; j < outputs.Count; j++)
            {
                if (!SamePhysicalEndpoint(outputs[i], outputs[j]))
                {
                    continue;
                }

                return $"'{outputs[i].Title}' and '{outputs[j].Title}' use the same physical Realtek endpoint. " +
                       "Keep only one: Realtek ASIO takes the endpoint exclusively and the Realtek driver crashes " +
                       "when a WASAPI output reopens it. Delete one of the two output nodes, then start routing again.";
            }
        }

        return null;
    }

    private bool HasRunningAsioConflict(OutputNode output)
    {
        foreach (var entry in _nodes.Values)
        {
            var other = entry.Output;
            if (other != null && other.IsAsioOutput && other.IsRunning &&
                SamePhysicalEndpoint(other, output))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Aligns the graph block with the ASIO device buffer before the renderer
    /// compiles. When the device buffer is a whole number of blocks the ring
    /// settles at one block instead of overshooting to two, which is the
    /// difference between ~5 ms and ~9 ms output latency.
    /// </summary>
    private void ApplyAsioEngineTiming()
    {
        OutputNode? asio = _graph.Outputs.FirstOrDefault(output =>
            output.IsAsioOutput && output.AutoStart);
        if (asio == null)
        {
            return;
        }

        AsioDriverDescriptor? descriptor =
            AsioCatalog.Find(AsioIds.NameFromId(asio.DeviceId), refreshUnavailable: true);
        if (descriptor == null)
        {
            return;
        }

        int buffer = AsioBufferPolicy.Choose(
            descriptor, AsioBufferPolicy.DefaultRequestedFrames);
        if (buffer < AudioEngineConfig.MinBlockFrames ||
            buffer > AudioEngineConfig.MaxBlockFrames)
        {
            return;
        }

        // Only override the low-latency profile. A manual 5/7.5/10 ms choice is
        // the user's explicit trade-off and stays in charge.
        if (AudioEngineConfig.BlockFrames <= 120 && buffer >= 96)
        {
            AudioEngineConfig.Configure(
                buffer,
                buffer,
                AudioEngineConfig.OutputBufferPeriods,
                AudioEngineConfig.OutputBufferManualMs);
            asio.AsioAlignedBlockFrames = buffer;
            AppLog.Info(
                $"ASIO '{descriptor.Name}': engine block aligned to {buffer} frames " +
                $"({buffer * 1000.0 / 48000:0.00} ms).");
        }
    }

    private void WarnIfWindows10LowLatencySampleRate()
    {
        if (!_settings.LowLatencyWasapi ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) ||
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            _lastWindows10SampleRateWarning = "";
            return;
        }

        var mismatches = _graph.Outputs
            .Where(output => output.IsRunning &&
                !output.IsExclusiveActive &&
                output.EndpointMixSampleRate > 0 &&
                output.EndpointMixSampleRate != AudioEngineConfig.SampleRate)
            .GroupBy(output => output.DeviceId, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        if (mismatches.Count == 0)
        {
            _lastWindows10SampleRateWarning = "";
            return;
        }

        string devices = string.Join(", ", mismatches.Select(output =>
            $"'{output.Title}' ({output.EndpointMixSampleRate} Hz)"));
        string message =
            "Windows 10 low-latency WASAPI needs a 48 kHz playback endpoint. " +
            $"Not 48 kHz: {devices}. Ruse is using standard shared mode. " +
            "Fix it in Windows: Settings > System > Sound > device properties > " +
            "Advanced > Default Format > 48,000 Hz (Studio Quality), then restart routing.";
        if (string.Equals(message, _lastWindows10SampleRateWarning, StringComparison.Ordinal))
        {
            return;
        }

        _lastWindows10SampleRateWarning = message;
        AppLog.Warning(message);
        ShowToast(message);
    }

    private async Task StopRoutingAsync()
    {
        if (_routingStartTask is { IsCompleted: false } starting)
        {
            SetStatus("Waiting for routing to start before stopping...");
            await starting.ConfigureAwait(true);
        }

        if (_routingStopTask is { IsCompleted: false } stopping)
        {
            await stopping.ConfigureAwait(true);
            return;
        }

        if (_disposed)
        {
            return;
        }

        _routingFaultStopped = false;
        var recorders = _nodes.Values.Select(entry => entry.Output)
            .Where(output => output?.IsRecording == true).Cast<OutputNode>().ToList();
        var sources = _graph.Sources.ToArray();
        var outputs = _graph.Outputs.ToArray();
        _graph.AutoRun = false;
        _running = false;
        SetAudioPriorityBoost(false);
        SetStatus("Stopping routing...");
        PublishGraph();
        PublishTelemetry(force: true);

        var stopTask = Task.Run(() =>
        {
            _graph.StopEngine();
            foreach (var source in sources)
            {
                try { source.Stop(); }
                catch (Exception ex)
                {
                    AppLog.Warning($"Could not stop source '{source.Title}': {ex.Message}");
                }
            }

            foreach (var output in outputs)
            {
                try { output.Stop(); }
                catch (Exception ex)
                {
                    AppLog.Warning($"Could not stop output '{output.Title}': {ex.Message}");
                }
            }
        });

        _routingStopTask = stopTask;
        try
        {
            await stopTask.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warning("Routing stop failed: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_routingStopTask, stopTask))
            {
                _routingStopTask = null;
            }
        }

        if (_disposed)
        {
            return;
        }

        int saved = recorders.Count(output => string.IsNullOrEmpty(output.RecordingError));
        int failed = recorders.Count - saved;
        SetStatus(recorders.Count == 0
            ? "Routing stopped."
            : $"Routing stopped · {saved} recording(s) saved{(failed > 0 ? $", {failed} failed" : string.Empty)}.");
        PublishGraph();
        PublishTelemetry(force: true);

        if (_restartAfterStop && !_disposed)
        {
            _restartAfterStop = false;
            StartRouting();
        }
    }

    private void SetMicrophoneMute(bool muted)
    {
        _micMuted = muted;
        int affected = 0;
        foreach (var source in _graph.Sources.Where(source => source.Kind == SourceKind.Device))
        {
            source.Muted = muted;
            affected++;
        }

        SetStatus(muted ? $"Microphones muted · {affected} input(s)." : "Microphones live again.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ChooseRecorderFile(string id, string formatName)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Output is not { IsFileRecorder: true } output) return;
        var format = AudioFileFormats.Get(AudioFileFormats.Parse(formatName));
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Choose recording destination",
            Filter = format.Filter,
            FileName = output.HasRecordingPath ? output.RecordingPath : $"ruse-recording.{format.Extension}",
            DefaultExt = format.Extension,
            AddExtension = true,
            InitialDirectory = output.SaveToSamples ? SampleDirectory() : RecordingDirectory(),
        };
        if (dialog.ShowDialog(_window) != true) return;

        output.SetRecordingDestination(dialog.FileName, format.Format);
        entry.Title = output.Title;
        if (_graph.AutoRun && output.RecorderMode == RecorderMode.On)
        {
            StartRecorder(entry, output);
        }

        SetStatus($"Recorder destination set: {Path.GetFileName(dialog.FileName)}");
        PublishGraph();
    }

    private void StopRecorder(string id)
    {
        SetRecorderMode(id, RecorderMode.Off.ToString());
    }

    private void SetRecorderFormat(string id, string formatName)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Output is not { IsFileRecorder: true } output) return;
        var format = AudioFileFormats.Get(AudioFileFormats.Parse(formatName));
        string path = output.HasRecordingPath
            ? Path.ChangeExtension(output.RecordingPath, format.Extension)
            : string.Empty;
        output.SetRecordingDestination(path, format.Format);
        if (!AudioFileFormats.SupportsSampleRate(format.Format, output.RecorderSampleRate))
        {
            output.SetRecorderSampleRate(48000);
        }

        entry.Title = string.IsNullOrEmpty(path) ? "File recorder" : output.Title;
        output.Title = entry.Title;
        PublishGraph();
    }

    private void SetRecorderSampleRate(string id, int sampleRate)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Output is not { IsFileRecorder: true } output)
        {
            return;
        }

        if (output.IsRecording)
        {
            SetStatus("Stop recording before changing the sample rate.", isError: true);
            return;
        }

        if (!AudioFileFormats.SupportsSampleRate(output.RecordingFormat, sampleRate))
        {
            SetStatus(
                $"{AudioFileFormats.Get(output.RecordingFormat).DisplayName} does not support {sampleRate} Hz recording.",
                isError: true);
            return;
        }

        output.SetRecorderSampleRate(sampleRate);
        PublishGraph();
    }

    private void DuplicateNode(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        if (entry.Output != null)
        {
            SetStatus("Outputs and recorders cannot be duplicated.", isError: true);
            return;
        }

        var copy = CaptureNode(entry) with
        {
            Id = Guid.NewGuid().ToString("N"),
            X = entry.X + 40,
            Y = entry.Y + 40,
            Title = entry.Title,
        };
        var restored = RestoreNodeSnapshot(copy);
        if (restored == null) return;
        var redoSnapshot = CaptureNode(restored);
        PushAction("Duplicate node",
            undo: () =>
            {
                RemoveEntryInternal(restored.Id);
                PublishGraph();
            },
            redo: () =>
            {
                RestoreNodeSnapshot(redoSnapshot);
                PublishGraph();
            });
        SetStatus($"Duplicated '{entry.Title}'.");
        PublishGraph();
    }

    private void MoveNodes(BridgeMessage message)
    {
        if (!message.Payload.TryGetProperty("positions", out var positions) ||
            positions.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var changes = new List<(string Id, double OldX, double OldY, double NewX, double NewY)>();
        foreach (var item in positions.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idValue) ||
                !item.TryGetProperty("x", out var xValue) ||
                !item.TryGetProperty("y", out var yValue) ||
                idValue.GetString() is not { } nodeId ||
                !_nodes.TryGetValue(nodeId, out var entry))
            {
                continue;
            }

            double x = xValue.GetDouble();
            double y = yValue.GetDouble();
            changes.Add((nodeId, entry.X, entry.Y, x, y));
            entry.X = x;
            entry.Y = y;
        }

        if (changes.Count == 0) return;
        PushAction("Tidy graph",
            undo: () =>
            {
                foreach (var change in changes) SetNodePosition(change.Id, change.OldX, change.OldY, publish: false);
                PublishGraph();
            },
            redo: () =>
            {
                foreach (var change in changes) SetNodePosition(change.Id, change.NewX, change.NewY, publish: false);
                PublishGraph();
            });
        PublishGraph();
    }

    private void BuildLiveGraph(uint processId)
    {
        _graph.AutoRun = false;
        var source = RegisterSource(new SourceNode("Live audio", SourceKind.Application, processId), 40, 140);
        var modifier = AddEffect(HighPassProcessor.Id, 400, 140);
        var output = _catalog.Outputs.FirstOrDefault() is { } first
            ? AddDeviceOutput(first.Id, 740, 140)
            : null;
        ConnectEntries(source, modifier);
        if (output != null)
        {
            ConnectEntries(modifier, output);
        }

        SetStatus("Live graph · carrying real audio.");
        StartRouting();
    }

    private void BuildDemoGraph()
    {
        _graph.AutoRun = false;
        var discord = RegisterSource(new SourceNode("Discord", SourceKind.Application, 1234), 40, 40);
        var game = RegisterSource(new SourceNode("Game (Counter-Strike)", SourceKind.Application, 5678), 40, 280);
        var mic = RegisterSource(new SourceNode("Microphone", SourceKind.Device, deviceId: _catalog.Inputs.FirstOrDefault()?.Id), 40, 560);
        var spotify = RegisterSource(new SourceNode("Spotify", SourceKind.Application, 91011), 40, 800);
        var highPass = AddEffect(HighPassProcessor.Id, 390, 250);
        var compressor = AddEffect("compressor", 680, 500);

        var headphones = _catalog.Outputs.FirstOrDefault() is { } first ? AddDeviceOutput(first.Id, 900, 70) : null;
        var virtualOutput = _catalog.Virtuals.FirstOrDefault() is { } virtualItem ? AddVirtualOutput(virtualItem.Id, 930, 560) : null;
        var recorder = RegisterOutput(OutputNode.CreateForFile(string.Empty, AudioFileFormat.Wav24), 930, 850);

        if (headphones != null)
        {
            ConnectEntries(discord, headphones);
            ConnectEntries(game, headphones);
            ConnectEntries(spotify, headphones);
        }

        ConnectEntries(mic, highPass);
        ConnectEntries(highPass, compressor);
        if (virtualOutput != null)
        {
            ConnectEntries(compressor, virtualOutput);
            ConnectEntries(discord, virtualOutput);
        }

        ConnectEntries(compressor, recorder);
        StartRouting();
    }
}
