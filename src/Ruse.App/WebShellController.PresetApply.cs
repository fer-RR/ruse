using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private bool ApplyPreset(Preset preset, bool autoRun, bool insert = false, double offsetX = 0, double offsetY = 0, bool trustRecorderPaths = false)
    {
        var validation = PresetValidator.Validate(preset);
        foreach (string warning in validation.Warnings)
        {
            AppLog.Warning("Preset: " + warning);
        }

        if (!validation.Ok)
        {
            SetStatus("Could not load the preset: " + string.Join(" ", validation.Errors), isError: true);
            return false;
        }

        preset = validation.Preset;
        if (!insert && preset.Timeline != null)
        {
            long audioBudget = TimelineAudioBudgetBytes();
            long audioEstimate = EstimateTimelineAudioBytes(preset.Timeline);
            if (audioBudget > 0 && audioEstimate > audioBudget)
            {
                ShowError(
                    $"This project needs about {TranscriptionModels.FormatSize(audioEstimate)} " +
                    $"of decoded audio, but only {TranscriptionModels.FormatSize(audioBudget)} " +
                    "is safe to use right now. Close other applications or load a smaller project.");
                return false;
            }
        }

        int previousRate = AudioEngineConfig.SampleRate;
        if (!insert && !ApplyPresetGraphSampleRate(preset))
        {
            return false;
        }

        if (insert)
        {
            bool collision = preset.Sources.Any(item => _nodes.ContainsKey(item.Id)) ||
                preset.TextNotes.Any(item => _nodes.ContainsKey(item.Id)) ||
                preset.Frames.Any(item => _frames.Any(frame => string.Equals(frame.Id, item.Id, StringComparison.Ordinal)));
            if (collision)
            {
                SetStatus("Could not insert the template: it reuses a node id already on the canvas.", isError: true);
                return false;
            }
        }

        TimelineService? stagedTimeline = null;
        if (!insert && preset.Timeline != null)
        {
            // Decode and validate the timeline before clearing the current
            // graph. A late memory/disk failure must not leave an empty canvas.
            stagedTimeline = CreateTimeline();
            try
            {
                stagedTimeline.LoadProject(preset.Timeline);
            }
            catch (InvalidOperationException ex) when (
                ex.Message.Contains("decoded audio memory", StringComparison.Ordinal))
            {
                stagedTimeline.Dispose();
                AudioEngineConfig.SetSampleRate(previousRate);
                ShowError(ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                stagedTimeline.Dispose();
                AudioEngineConfig.SetSampleRate(previousRate);
                ShowError("Could not load the timeline: " + ex.Message);
                return false;
            }
        }

        if (!insert)
        {
            ClearGraph();
            _graph.AutoRun = autoRun;
            if (stagedTimeline != null)
            {
                AttachTimeline(stagedTimeline);
            }
        }

        if (!insert)
        _frames.AddRange(preset.Frames.Select(frame => new FrameDto
        {
            Id = string.IsNullOrWhiteSpace(frame.Id) ? Guid.NewGuid().ToString("N") : frame.Id,
            Name = string.IsNullOrWhiteSpace(frame.Name) ? "Group" : frame.Name,
            X = frame.X,
            Y = frame.Y,
            Width = Math.Clamp(frame.Width, 60, 20000),
            Height = Math.Clamp(frame.Height, 40, 20000),
        }));
        var sources = new List<NodeEntry?>();
        var outputs = new List<NodeEntry?>();
        var modifiers = new List<NodeEntry?>();
        var restoredModifierIds = new Dictionary<string, string>(StringComparer.Ordinal);
        int disarmedRecorders = 0;

        foreach (var saved in preset.Sources)
        {
            try
            {
                var kind = Enum.TryParse<SourceKind>(saved.Kind, out var parsed)
                    ? parsed
                    : string.Equals(saved.Kind, "Asio", StringComparison.OrdinalIgnoreCase)
                        ? SourceKind.Device
                        : SourceKind.Application;
                if (kind == SourceKind.Device && string.IsNullOrWhiteSpace(saved.DeviceId))
                {
                    sources.Add(null);
                    AppLog.Warning($"Skipped device source '{saved.Title}': no device id.");
                    continue;
                }
                uint? processId = saved.ProcessId;
                if (kind == SourceKind.Application)
                {
                    processId = ResolveApplicationProcess(processId, saved.ProcessName);
                    if (processId == null)
                    {
                        sources.Add(null);
                        AppLog.Warning(
                            $"Skipped application source '{saved.Title}': '{saved.ProcessName}' is not running.");
                        continue;
                    }
                }

                string? sourcePath = saved.FilePath;
                if (!string.IsNullOrWhiteSpace(sourcePath) && !TrustedPath.IsLocalFile(sourcePath))
                {
                    AppLog.Warning($"Skipped untrusted file path for source '{saved.Title}'.");
                    sourcePath = null;
                }

                RestoreFrozenProxyPath(sourcePath);
                string? sourceDeviceId = saved.DeviceId;
                if (string.Equals(saved.Kind, "Asio", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(sourceDeviceId) &&
                    !AsioIds.IsAsio(sourceDeviceId))
                {
                    // Old presets stored the driver name without the prefix.
                    sourceDeviceId = AsioIds.For(sourceDeviceId);
                }

                var source = new SourceNode(saved.Title, kind, processId, sourceDeviceId,
                    processName: saved.ProcessName, filePath: sourcePath, fileLoop: saved.FileLoop,
                    id: saved.Id);
                if (saved.IsMetronome)
                {
                    source.SetMetronome(saved.MetronomeBpm, saved.MetronomeBeatsPerBar);
                }

                if (kind == SourceKind.Tone)
                {
                    var wave = Enum.TryParse<ToneWaveform>(saved.ToneWaveform, ignoreCase: true, out var toneWave)
                        ? toneWave
                        : ToneWaveform.Sine;
                    source.SetTone(saved.ToneFrequency, wave, saved.ToneLevelDb);
                }
                else if (kind == SourceKind.Synth)
                {
                    var wave = Enum.TryParse<ToneWaveform>(saved.SynthWaveform, ignoreCase: true, out var synthWave)
                        ? synthWave
                        : ToneWaveform.Saw;
                    source.SetSynth(new SynthSettings(
                        saved.SynthFrequency, wave, saved.SynthLevelDb, saved.SynthHarmonics,
                        saved.SynthDetuneCents, saved.SynthNoise, saved.SynthCutoffHz,
                        saved.SynthResonance, saved.SynthMovement, saved.SynthLfoRateHz,
                        saved.SynthStereoWidth));
                }
                else if (kind == SourceKind.Network)
                {
                    source.SetNetworkPort(saved.NetworkPort);
                }

                source.SetFileSpeed(saved.FileSpeed);
                source.SetFileNote(saved.FileRootNote, saved.FileTargetNote, saved.FilePitchCents);
                source.SetFileTapeMode(saved.FileTapeMode);
                if (Enum.TryParse<SourceChannelMode>(saved.ChannelMode, true, out var channelMode))
                {
                    source.SetChannelMode(
                        channelMode,
                        saved.ChannelPair,
                        saved.MonoChannel,
                        saved.IncludeLfe);
                }
                source.Gain = float.IsFinite(saved.Volume) ? Math.Clamp(saved.Volume, 0f, 4f) : 1f;
                source.Muted = saved.Muted;
                source.Solo = saved.Solo;
                source.SelectedOutputId = saved.OutputId;
                var sourceEntry = RegisterSource(source, saved.X + offsetX, saved.Y + offsetY,
                    id: string.IsNullOrWhiteSpace(saved.Id) ? null : saved.Id,
                    controlId: saved.ControlId);
                if (kind == SourceKind.Tts)
                {
                    sourceEntry.TtsText = saved.TtsText ?? "";
                    sourceEntry.TtsSourceNodeId = saved.TtsSourceNodeId;
                    sourceEntry.TtsModel = saved.TtsModel ?? _settings.TtsModel;
                    sourceEntry.TtsSpeed = Math.Clamp(saved.TtsSpeed <= 0 ? 1f : saved.TtsSpeed, 0.5f, 2f);
                    sourceEntry.TtsVoice = Math.Max(0, saved.TtsVoice);
                    sourceEntry.TtsLanguage = string.IsNullOrWhiteSpace(saved.TtsLanguage)
                        ? SpeechLanguage.Auto
                        : SpeechLanguage.Normalize(saved.TtsLanguage);
                    sourceEntry.TtsReferencePath = saved.TtsReferencePath;
                    sourceEntry.TtsReferenceName = saved.TtsReferenceName;
                    sourceEntry.TtsStatus = TtsModels.IsInstalled(sourceEntry.TtsModel) ? "Ready" : "No model installed";
                }
                sourceEntry.Width = saved.Width;
                sourceEntry.Height = saved.Height;
                if (saved.IsCombinedNetwork)
                {
                    sourceEntry.ChatPort = Math.Clamp(saved.ChatPort, 1, 65535);
                    sourceEntry.Kind = "network";
                    sourceEntry.Subtitle = "Voice + text";
                }

                sourceEntry.Color = NormalizeNodeColor(saved.Color);
                sourceEntry.GroupId = string.IsNullOrWhiteSpace(saved.GroupId) ? null : saved.GroupId;
                SyncEntryGroup(sourceEntry);
                sources.Add(sourceEntry);
            }
            catch (Exception ex)
            {
                sources.Add(null);
                AppLog.Warning($"Skipped source '{saved.Title}': {ex.Message}");
            }
        }

        foreach (var saved in preset.Outputs)
        {
            try
            {
                if (saved.IsCombinedNetwork)
                {
                    if (!trustRecorderPaths)
                    {
                        outputs.Add(null);
                        AppLog.Warning($"Skipped network link '{saved.Title}' from an imported preset.");
                        continue;
                    }

                    if (!_nodes.TryGetValue(saved.Id, out var combinedEntry) ||
                        combinedEntry.Source is not { Kind: SourceKind.Network })
                    {
                        outputs.Add(null);
                        AppLog.Warning($"Could not attach network link '{saved.Title}'.");
                        continue;
                    }

                    var combinedOutput = OutputNode.CreateForNetwork(
                        saved.NetworkHost ?? "127.0.0.1", saved.NetworkPort);
                    combinedOutput.Volume = float.IsFinite(saved.Volume)
                        ? Math.Clamp(saved.Volume, 0f, 2f)
                        : 1f;
                    combinedOutput.Muted = saved.Muted;
                    AttachNetworkOutput(
                        combinedEntry, combinedOutput,
                        saved.NetworkHost ?? "127.0.0.1", saved.NetworkPort,
                        combinedEntry.ChatPort);
                    combinedEntry.Width = saved.Width;
                    combinedEntry.Height = saved.Height;
                    combinedEntry.Color = NormalizeNodeColor(saved.Color);
                    combinedEntry.GroupId = string.IsNullOrWhiteSpace(saved.GroupId) ? null : saved.GroupId;
                    SyncEntryGroup(combinedEntry);
                    outputs.Add(combinedEntry);
                    continue;
                }

                OutputNode output;
                string? micHint = null;
                if (saved.IsNetwork)
                {
                    if (!trustRecorderPaths)
                    {
                        // A preset is an untrusted document; do not silently
                        // send audio to a network address it chose.
                        outputs.Add(null);
                        AppLog.Warning($"Skipped network output '{saved.Title}' from an imported preset.");
                        continue;
                    }

                    output = OutputNode.CreateForNetwork(saved.NetworkHost ?? "127.0.0.1", saved.NetworkPort);
                }
                else if (saved.IsFile)
                {
                    // Recorder paths in imported presets are untrusted. Session and
                    // template libraries are local and keep their chosen destination.
                    string recorderPath = trustRecorderPaths ? saved.FilePath ?? string.Empty : string.Empty;
                    output = OutputNode.CreateForFile(recorderPath, AudioFileFormats.Parse(saved.FileFormat));
                    output.AutoStart = trustRecorderPaths;
                    if (!trustRecorderPaths)
                    {
                        disarmedRecorders++;
                    }
                }
                else if (saved.IsVirtual)
                {
                    var info = VirtualDeviceCatalog.ResolveRender(saved.DeviceId, saved.Title, saved.MicHint);
                    micHint = info.CaptureFriendlyName;
                    using var enumerator = new MMDeviceEnumerator();
                    output = new OutputNode(enumerator.GetDevice(info.RenderDeviceId));
                }
                else if (AsioIds.IsAsio(saved.DeviceId))
                {
                    output = OutputNode.CreateForAsio(
                        AsioIds.NameFromId(saved.DeviceId!), saved.Title);
                }
                else
                {
                    using var enumerator = new MMDeviceEnumerator();
                    output = new OutputNode(ResolveRenderDevice(enumerator, saved.DeviceId, saved.Title));
                }

                output.Volume = float.IsFinite(saved.Volume) ? Math.Clamp(saved.Volume, 0f, 2f) : 1f;
                output.Muted = saved.Muted;
                output.Solo = saved.Solo;
                output.RecorderMode = Enum.TryParse<RecorderMode>(saved.RecordingMode, true, out var mode)
                    ? mode
                    : RecorderMode.Off;
                output.AutoSave = saved.AutoSave;
                output.SaveToSamples = saved.SaveToSamples;
                output.RecorderSilenceStopSeconds = double.IsFinite(saved.RecorderSilenceStopSeconds)
                    ? Math.Clamp(saved.RecorderSilenceStopSeconds, 0, 3600)
                    : 0;
                output.RecorderStartThresholdDb = double.IsFinite(saved.RecorderStartThresholdDb)
                    ? Math.Clamp(saved.RecorderStartThresholdDb, -80, 0)
                    : -40;
                if (!trustRecorderPaths && saved.IsFile)
                {
                    output.RecorderMode = RecorderMode.Off;
                    output.AutoSave = false;
                }
                var outputEntry = RegisterOutput(output, saved.X + offsetX, saved.Y + offsetY, micHint,
                    controlId: saved.ControlId);
                outputEntry.Width = saved.Width;
                outputEntry.Height = saved.Height;
                outputEntry.Color = NormalizeNodeColor(saved.Color);
                outputEntry.GroupId = string.IsNullOrWhiteSpace(saved.GroupId) ? null : saved.GroupId;
                SyncEntryGroup(outputEntry);
                outputs.Add(outputEntry);
            }
            catch (Exception ex)
            {
                outputs.Add(null);
                AppLog.Warning($"Skipped output '{saved.Title}': {ex.Message}");
            }
        }

        foreach (var saved in preset.TextNotes)
        {
            var note = CreateTextNote(
                saved.X + offsetX, saved.Y + offsetY,
                string.IsNullOrWhiteSpace(saved.Id) ? null : saved.Id,
                saved.ControlId, saved.Content ?? "", saved.FileName);
            note.Title = string.IsNullOrWhiteSpace(saved.Title) ? "Text note" : saved.Title;
            note.Width = saved.Width.HasValue ? Math.Clamp(saved.Width.Value, 240, 900) : 340;
            note.Height = saved.Height.HasValue ? Math.Clamp(saved.Height.Value, 160, 1000) : 240;
            note.Color = NormalizeNodeColor(saved.Color);
        }

        foreach (var saved in preset.Modifiers)
        {
            var modifier = new ModifierNode(saved.Title);
            foreach (var processor in saved.Processors)
            {
                var created = PresetSerializer.CreateProcessor(processor);
                if (created != null) modifier.Add(created);
            }

            if (modifier.Count == 0 && AudioProcessorCatalog.Create(GainProcessor.Id) is { } fallback)
            {
                modifier.Add(fallback);
            }

            modifier.Enabled = saved.Enabled;
            modifier.Parallel = saved.Parallel;
            modifier.Send = float.IsFinite(saved.Send) ? Math.Clamp(saved.Send, 0f, 1f) : 0.5f;
            modifier.IsMixer = saved.IsMixer;
            modifier.MixerWidth = float.IsFinite(saved.MixerWidth) ? Math.Clamp(saved.MixerWidth, 0f, 2f) : 1f;
            modifier.MixerAutoGain = saved.MixerAutoGain;
            modifier.MixerCrossfade = float.IsFinite(saved.MixerCrossfade) ? Math.Clamp(saved.MixerCrossfade, 0f, 1f) : 0f;
            bool isChain = modifier.Processors.Any(processor => processor is ChainProcessor);
            var modifierEntry = RegisterModifier(modifier, saved.X + offsetX, saved.Y + offsetY,
                flavor: saved.IsMixer ? "mixer" : isChain ? "chain" : "effect",
                subtitle: saved.IsMixer ? "Mixer" : isChain ? "Saved chain" : "Processing",
                transcriberModel: saved.TranscriberModel,
                translatorTarget: saved.TranslatorTarget,
                translatorModel: saved.TranslatorModel,
                controlId: saved.ControlId);
            modifierEntry.Width = saved.Width;
            modifierEntry.Height = saved.Height;
            modifierEntry.Color = NormalizeNodeColor(saved.Color);
            modifierEntry.Vst3MidiEnabled = saved.Vst3MidiEnabled;
            modifierEntry.Vst3MidiConfigured = saved.Vst3MidiConfigured;
            modifierEntry.Vst3MidiChannel = Math.Clamp(saved.Vst3MidiChannel, -1, 15);
            _timelineMidiChannels[modifierEntry.Id] = modifierEntry.Vst3MidiChannel;
            modifierEntry.Vst3TransportEnabled = saved.Vst3TransportEnabled;
            if (modifierEntry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true)
            {
                modifierEntry.TranslatorTextSourceId =
                    string.IsNullOrWhiteSpace(saved.TranslatorTextSourceId)
                        ? null
                        : saved.TranslatorTextSourceId;
                RestartTranslatorText(modifierEntry);
            }

            SyncEntryGroup(modifierEntry);
            modifiers.Add(modifierEntry);
            if (!string.IsNullOrWhiteSpace(saved.Id))
            {
                restoredModifierIds[saved.Id] = modifierEntry.Id;
            }
        }

        for (int index = 0; index < preset.Sources.Count; index++)
        {
            var saved = preset.Sources[index];
            if (saved.TtsSourceModifierIndex < 0 ||
                Resolve(sources, index) is not { Source.Kind: SourceKind.Tts } tts ||
                Resolve(modifiers, saved.TtsSourceModifierIndex) is not { } producer)
            {
                continue;
            }

            tts.TtsSourceNodeId = producer.Id;
        }

        foreach (var route in preset.Routes)
        {
            if (Resolve(sources, route.SourceIndex) is { } source && Resolve(outputs, route.OutputIndex) is { } output)
            {
                var link = ConnectEntries(source, output, route.Gain, publish: false);
                link.Enabled = route.Enabled;
                link.Native = route.Native;
                link.NativePreference = route.NativePreference;
                link.Pan = float.IsFinite(route.Pan) ? Math.Clamp(route.Pan, -1f, 1f) : 0f;
                link.DelayMs = float.IsFinite(route.DelayMs)
                    ? Math.Clamp(route.DelayMs, 0f, ModifierNode.MixerMaxDelayMs)
                    : 0f;
                link.Solo = route.Solo;
                link.BusB = route.BusB;
                link.Inverted = route.Inverted;
                ApplyLinkRouting(link, publish: false);
            }
        }

        foreach (var link in preset.Sidechains)
        {
            if (Resolve(modifiers, link.ModifierIndex) is not { } modifier)
            {
                continue;
            }

            LinkEntry? keyLink = null;
            if (link.SourceModifierIndex is int keyModifierIndex &&
                Resolve(modifiers, keyModifierIndex) is { } keyModifier)
            {
                keyLink = ConnectEntries(keyModifier, modifier, kind: "sidechain");
            }
            else if (Resolve(sources, link.SourceIndex) is { } source)
            {
                keyLink = ConnectEntries(source, modifier, kind: "sidechain");
            }

            if (keyLink != null)
            {
                keyLink.Gain = float.IsFinite(link.Gain) ? Math.Clamp(link.Gain, 0f, 1.5f) : 1f;
                keyLink.Inverted = link.Inverted;
                keyLink.Enabled = link.Enabled;
                ApplyLinkRouting(keyLink, publish: false);
            }
        }

        foreach (var link in preset.BargeKeys)
        {
            if (Resolve(modifiers, link.ModifierIndex) is { } modifier &&
                Resolve(sources, link.SourceIndex) is { } tts &&
                !string.Equals(tts.TtsSourceNodeId, modifier.Id, StringComparison.Ordinal))
            {
                ConnectEntries(modifier, tts, kind: "barge-key");
            }
        }

        foreach (var link in preset.SourceModifiers)
        {
            if (Resolve(sources, link.SourceIndex) is { } source && Resolve(modifiers, link.ModifierIndex) is { } modifier)
            {
                ConnectEntries(source, modifier);
            }
        }

        foreach (var link in preset.ModifierLinks)
        {
            if (Resolve(modifiers, link.FromModifierIndex) is { } from && Resolve(modifiers, link.ToModifierIndex) is { } to)
            {
                ConnectEntries(from, to);
            }
        }

        foreach (var link in preset.ModifierOutputs)
        {
            if (Resolve(modifiers, link.ModifierIndex) is { } modifier && Resolve(outputs, link.OutputIndex) is { } output)
            {
                var created = ConnectEntries(modifier, output, link.Gain, publish: false);
                created.Enabled = link.Enabled;
                ApplyLinkRouting(created, publish: false);
            }
        }

        foreach (var saved in preset.MixerInputs)
        {
            if (Resolve(modifiers, saved.ModifierIndex) is not { } mixer)
            {
                continue;
            }

            NodeEntry? from = saved.SourceIndex >= 0
                ? Resolve(sources, saved.SourceIndex)
                : saved.InputModifierIndex >= 0
                    ? Resolve(modifiers, saved.InputModifierIndex)
                    : null;
            if (from == null)
            {
                continue;
            }

            var link = _links.FirstOrDefault(item =>
                item.From == from.Id && item.To == mixer.Id && item.Kind != "sidechain");
            if (link == null)
            {
                continue;
            }

            link.Gain = float.IsFinite(saved.Gain) ? Math.Clamp(saved.Gain, 0f, 1.5f) : 1f;
            link.Pan = float.IsFinite(saved.Pan) ? Math.Clamp(saved.Pan, -1f, 1f) : 0f;
            link.DelayMs = float.IsFinite(saved.DelayMs)
                ? Math.Clamp(saved.DelayMs, 0f, ModifierNode.MixerMaxDelayMs)
                : 0f;
            link.Enabled = saved.Enabled;
            link.Solo = saved.Solo;
            link.BusB = saved.BusB;
            link.Inverted = saved.Inverted;
            ApplyLinkRouting(link, publish: false);
            SyncMixerInput(link);
        }

        if (preset.MixerInputs.Any(input => input.DelayMs > 0))
        {
            _graph.RefreshEngine();
        }

        if (!insert)
        {
            RestoreMidiBindings(preset, modifiers, sources, outputs);
        }

        if (!insert && preset.Timeline != null)
        {
            if (_timeline == null)
            {
                EnsureTimeline();
            }

            var timeline = _timeline;
            if (timeline == null)
            {
                ShowError("The timeline service could not be created.");
                return false;
            }

            if (stagedTimeline != null)
            {
                RemapPresetTimelineNodeIds(stagedTimeline.Project, restoredModifierIds);
            }

            PruneGeneratedTimelineFiles();
            var claimedSources = new HashSet<string>(StringComparer.Ordinal);
            foreach (var track in timeline.Project.Tracks)
            {
                NodeEntry? match = null;
                if (string.IsNullOrWhiteSpace(track.GeneratorNodeId) &&
                    !string.IsNullOrWhiteSpace(track.SourceNodeId) &&
                    _nodes.TryGetValue(track.SourceNodeId, out var exact) &&
                    !claimedSources.Contains(exact.Id) &&
                    exact.Source is { Kind: SourceKind.Timeline })
                {
                    match = exact;
                }

                if (string.IsNullOrWhiteSpace(track.GeneratorNodeId))
                {
                    match ??= _nodes.Values.FirstOrDefault(entry =>
                        entry.Source is { Kind: SourceKind.Timeline } &&
                        !claimedSources.Contains(entry.Id) &&
                        string.Equals(entry.Title, track.Name, StringComparison.Ordinal));
                }

                if (match?.Source is not { Kind: SourceKind.Timeline } sourceNode)
                {
                    continue;
                }

                bool repaired = !string.Equals(track.SourceNodeId, match.Id, StringComparison.Ordinal);
                timeline.AttachSource(track.Id, sourceNode);
                track.SourceNodeId = match.Id;
                claimedSources.Add(match.Id);
                if (repaired)
                {
                    AppLog.Info($"Timeline track '{track.Name}' reattached to source '{match.Title}'.");
                }
            }

            SyncTimelineTrackNames();
            PublishTimeline();
        }

        RestoreNativePassthrough(outputs);

        if (disarmedRecorders > 0)
        {
            AppLog.Warning($"Disarmed {disarmedRecorders} recorder(s) imported from a preset.");
        }

        CleanupUnreferencedFrozenProxies();

        if (insert)
        {
            PublishGraph();
        }
        else if (autoRun)
        {
            StartRouting();
        }
        else
        {
            _running = false;
            PublishGraph();
        }

        return true;
    }

    private static uint? ResolveApplicationProcess(uint? savedPid, string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return savedPid;
        }

        if (savedPid is uint pid)
        {
            try
            {
                using var process = Process.GetProcessById((int)pid);
                if (string.Equals(process.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                {
                    return pid;
                }
            }
            catch
            {
            }
        }

        try
        {
            var session = AudioSessionEnumerator.GetRenderSessions()
                .FirstOrDefault(item => string.Equals(
                    item.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
            if (session != null)
            {
                return session.ProcessId;
            }
        }
        catch
        {
        }

        try
        {
            var matches = Process.GetProcessesByName(processName);
            try
            {
                var windowed = matches
                    .Where(process =>
                    {
                        try
                        {
                            return !string.IsNullOrWhiteSpace(process.MainWindowTitle);
                        }
                        catch
                        {
                            return false;
                        }
                    })
                    .ToList();
                if (windowed.Count == 1)
                {
                    return (uint)windowed[0].Id;
                }

                if (matches.Length == 1)
                {
                    return (uint)matches[0].Id;
                }
            }
            finally
            {
                foreach (var process in matches)
                {
                    process.Dispose();
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private void RestoreNativePassthrough(IEnumerable<NodeEntry?> outputs)
    {
        foreach (var entry in outputs.OfType<NodeEntry>())
        {
            if (entry.Output == null)
            {
                continue;
            }

            var links = _links.Where(link => link.To == entry.Id).ToList();
            if (!links.Any(link => link.Native))
            {
                continue;
            }

            if (links.Count == 1 && RefreshNativeChain(entry.Output))
            {
                continue;
            }

            foreach (var link in links)
            {
                link.Native = false;
            }
        }
    }

    private static NodeEntry? Resolve(List<NodeEntry?> entries, int index) =>
        index >= 0 && index < entries.Count ? entries[index] : null;

}
