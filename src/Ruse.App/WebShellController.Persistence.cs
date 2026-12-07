using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private Preset BuildPreset(
        HashSet<string>? included = null,
        double offsetX = 0,
        double offsetY = 0,
        List<string>? skipped = null)
    {
        var preset = new Preset { Name = "Ruse routing" };
        var sourceIndex = new Dictionary<string, int>();
        var outputIndex = new Dictionary<string, int>();
        var modifierIndex = new Dictionary<string, int>();
        var activeEndpoints = ReadActiveEndpointIds();

        foreach (var entry in _nodes.Values)
        {
            if (included != null && !included.Contains(entry.Id))
            {
                continue;
            }

            if (TryGetNodeInvalidReason(entry, activeEndpoints, out string invalidReason, includeFiles: false))
            {
                AppLog.Warning($"Skipped unavailable device node '{entry.Title}' while saving: {invalidReason}");
                skipped?.Add(entry.Title);
                continue;
            }

            if (entry.Source is { Kind: SourceKind.File } file &&
                !string.IsNullOrWhiteSpace(file.FilePath) &&
                !File.Exists(file.FilePath))
            {
                AppLog.Warning($"Saved file node '{entry.Title}' with missing file '{file.FilePath}'.");
            }

            if (entry.Kind == "text")
            {
                preset.TextNotes.Add(new PresetTextNote
                {
                    Id = entry.Id,
                    Title = entry.Title,
                    ControlId = entry.ControlId,
                    Content = entry.TextContent,
                    FileName = entry.TextFileName,
                    Color = entry.Color,
                    X = entry.X + offsetX,
                    Y = entry.Y + offsetY,
                    Width = entry.Width,
                    Height = entry.Height,
                });
                continue;
            }

            if (entry.Source is { Kind: SourceKind.Network } combinedSource &&
                entry.Output is { IsNetworkOutput: true } combinedOutput)
            {
                sourceIndex[entry.Id] = preset.Sources.Count;
                preset.Sources.Add(new PresetSource
                {
                    Id = entry.Id,
                    Title = entry.Title,
                    ControlId = entry.ControlId,
                    Kind = SourceKind.Network.ToString(),
                    IsCombinedNetwork = true,
                    NetworkPort = combinedSource.NetworkPort,
                    NetworkHost = combinedOutput.NetworkHost,
                    ChatPort = entry.ChatPort,
                    Color = entry.Color,
                    GroupId = entry.GroupId,
                    Solo = combinedSource.Solo,
                    X = entry.X + offsetX,
                    Y = entry.Y + offsetY,
                    Width = entry.Width,
                    Height = entry.Height,
                    Volume = Finite(combinedSource.Gain, 1f),
                    Muted = combinedSource.Muted,
                });
                outputIndex[entry.Id] = preset.Outputs.Count;
                preset.Outputs.Add(new PresetOutput
                {
                    Id = entry.Id,
                    DeviceId = combinedOutput.DeviceId,
                    Title = entry.Title,
                    ControlId = entry.ControlId,
                    IsNetwork = true,
                    IsCombinedNetwork = true,
                    NetworkHost = combinedOutput.NetworkHost,
                    NetworkPort = combinedOutput.NetworkPort,
                    Color = entry.Color,
                    GroupId = entry.GroupId,
                    Solo = combinedOutput.Solo,
                    X = entry.X + offsetX,
                    Y = entry.Y + offsetY,
                    Width = entry.Width,
                    Height = entry.Height,
                    Volume = Finite(combinedOutput.Volume, 1f),
                    Muted = combinedOutput.Muted,
                });
                continue;
            }

            if (entry.Source != null)
            {
                if (included != null && entry.Source.Kind == SourceKind.Timeline)
                {
                    continue;
                }

                sourceIndex[entry.Id] = preset.Sources.Count;
                preset.Sources.Add(new PresetSource
                {
                    Id = entry.Id,
                    Title = entry.Title,
                    ControlId = entry.ControlId,
                    Kind = entry.Source.Kind.ToString(),
                    ProcessId = entry.Source.ProcessId,
                    ProcessName = entry.Source.ProcessName,
                    DeviceId = entry.Source.DeviceId,
                    FilePath = entry.Source.Kind == SourceKind.Tts ? null : entry.Source.FilePath,
                    OutputId = entry.Source.SelectedOutputId,
                    Color = entry.Color,
                    GroupId = entry.GroupId,
                    Solo = entry.Source.Solo,
                    FileLoop = entry.Source.FileLoop,
                    FileSpeed = entry.Source.FileSpeed,
                    FileRootNote = entry.Source.FileRootNote,
                    FileTargetNote = entry.Source.FileTargetNote,
                    FilePitchCents = entry.Source.FilePitchCents,
                    FileTapeMode = entry.Source.FileTapeMode,
                    ToneFrequency = entry.Source.ToneFrequency,
                    ToneWaveform = entry.Source.ToneWave.ToString(),
                    ToneLevelDb = entry.Source.ToneLevelDb,
                    IsMetronome = entry.Source.IsMetronome,
                    MetronomeBpm = entry.Source.MetronomeBpm,
                    MetronomeBeatsPerBar = entry.Source.MetronomeBeatsPerBar,
                    SynthFrequency = entry.Source.Synth.Frequency,
                    SynthWaveform = entry.Source.Synth.Waveform.ToString(),
                    SynthLevelDb = entry.Source.Synth.LevelDb,
                    SynthHarmonics = entry.Source.Synth.Harmonics,
                    SynthDetuneCents = entry.Source.Synth.DetuneCents,
                    SynthNoise = entry.Source.Synth.Noise,
                    SynthCutoffHz = entry.Source.Synth.CutoffHz,
                    SynthResonance = entry.Source.Synth.Resonance,
                    SynthMovement = entry.Source.Synth.Movement,
                    SynthLfoRateHz = entry.Source.Synth.LfoRateHz,
                    SynthStereoWidth = entry.Source.Synth.StereoWidth,
                    TtsText = entry.TtsText,
                    TtsSourceNodeId = entry.TtsSourceNodeId,
                    TtsModel = entry.TtsModel,
                    TtsSpeed = entry.TtsSpeed,
                    TtsVoice = entry.TtsVoice,
                    TtsLanguage = entry.TtsLanguage,
                    TtsReferencePath = entry.TtsReferencePath,
                    TtsReferenceName = entry.TtsReferenceName,
                    NetworkPort = entry.Source.NetworkPort,
                    X = entry.X + offsetX,
                    Y = entry.Y + offsetY,
                    Width = entry.Width,
                    Height = entry.Height,
                    Volume = Finite(entry.Source.Gain, 1f),
                    Muted = entry.Source.Muted,
                });
            }
            else if (entry.Output != null)
            {
                outputIndex[entry.Id] = preset.Outputs.Count;
                preset.Outputs.Add(new PresetOutput
                {
                    DeviceId = entry.Output.DeviceId,
                    Title = entry.Title,
                    ControlId = entry.ControlId,
                    IsVirtual = entry.MicHint != null,
                    MicHint = entry.MicHint,
                    IsFile = entry.Output.IsFileRecorder,
                    IsNetwork = entry.Output.IsNetworkOutput,
                    NetworkHost = entry.Output.NetworkHost,
                    NetworkPort = entry.Output.NetworkPort,
                    FilePath = entry.Output.IsFileRecorder ? entry.Output.RecordingPath : null,
                    FileFormat = entry.Output.IsFileRecorder ? entry.Output.RecordingFormat.ToString() : null,
                    RecordingMode = entry.Output.RecorderMode.ToString(),
                    AutoSave = entry.Output.AutoSave,
                    SaveToSamples = entry.Output.SaveToSamples,
                    RecorderSilenceStopSeconds = entry.Output.RecorderSilenceStopSeconds,
                    RecorderStartThresholdDb = entry.Output.RecorderStartThresholdDb,
                    Color = entry.Color,
                    GroupId = entry.GroupId,
                    Solo = entry.Output.Solo,
                    X = entry.X + offsetX,
                    Y = entry.Y + offsetY,
                    Width = entry.Width,
                    Height = entry.Height,
                    Volume = Finite(entry.Output.Volume, 1f),
                    Muted = entry.Output.Muted,
                });
            }
            else if (entry.Modifier != null)
            {
                modifierIndex[entry.Id] = preset.Modifiers.Count;
                preset.Modifiers.Add(new PresetModifier
                {
                    Id = entry.Id,
                    Title = entry.Title,
                    ControlId = entry.ControlId,
                    Enabled = entry.Modifier.Enabled,
                    Parallel = entry.Modifier.Parallel,
                    Send = Finite(entry.Modifier.Send, 0.5f),
                    IsMixer = entry.Modifier.IsMixer,
                    MixerWidth = Finite(entry.Modifier.MixerWidth, 1f),
                    MixerAutoGain = entry.Modifier.MixerAutoGain,
                    MixerCrossfade = Finite(entry.Modifier.MixerCrossfade, 0f),
                    Color = entry.Color,
                    TranscriberModel = entry.TranscriberModel,
                    TranslatorTarget = entry.TranslatorTarget,
                    TranslatorModel = entry.TranslatorModel,
                    TranslatorTextSourceId = entry.TranslatorTextSourceId,
                    Vst3MidiEnabled = entry.Vst3MidiEnabled,
                    Vst3MidiConfigured = entry.Vst3MidiConfigured,
                    Vst3MidiChannel = entry.Vst3MidiChannel,
                    Vst3TransportEnabled = entry.Vst3TransportEnabled,
                    X = entry.X + offsetX,
                    Y = entry.Y + offsetY,
                    Width = entry.Width,
                    Height = entry.Height,
                    Processors = entry.Modifier.Processors.Select(PresetSerializer.SerializeProcessor).ToList(),
                });
            }
        }

        foreach (var saved in preset.Sources)
        {
            if (saved.Kind != SourceKind.Tts.ToString() ||
                string.IsNullOrWhiteSpace(saved.TtsSourceNodeId) ||
                !_nodes.TryGetValue(saved.TtsSourceNodeId, out var producer) ||
                !modifierIndex.TryGetValue(producer.Id, out int sourceModifier))
            {
                continue;
            }

            saved.TtsSourceModifierIndex = sourceModifier;
        }

        foreach (var link in _links)
        {
            if (link.Kind == "direct" &&
                sourceIndex.TryGetValue(link.From, out int directSource) &&
                outputIndex.TryGetValue(link.To, out int directOutput))
            {
                preset.Routes.Add(new PresetRoute
                {
                    SourceIndex = directSource,
                    OutputIndex = directOutput,
                    Gain = Finite(link.Gain, 1f),
                    Pan = Finite(link.Pan),
                    DelayMs = Finite(link.DelayMs),
                    Enabled = link.Enabled,
                    Solo = link.Solo,
                    BusB = link.BusB,
                    Inverted = link.Inverted,
                    Native = link.Native,
                    NativePreference = link.NativePreference,
                });
            }
            else if (link.Kind == "sidechain" &&
                     modifierIndex.TryGetValue(link.To, out int keyModifier))
            {
                if (sourceIndex.TryGetValue(link.From, out int keySource))
                {
                    preset.Sidechains.Add(new PresetSidechainLink
                    {
                        SourceIndex = keySource,
                        ModifierIndex = keyModifier,
                        Gain = link.Gain,
                        Inverted = link.Inverted,
                        Enabled = link.Enabled,
                    });
                }
                else if (modifierIndex.TryGetValue(link.From, out int keyModifierSource))
                {
                    preset.Sidechains.Add(new PresetSidechainLink
                    {
                        SourceModifierIndex = keyModifierSource,
                        ModifierIndex = keyModifier,
                        Gain = link.Gain,
                        Inverted = link.Inverted,
                        Enabled = link.Enabled,
                    });
                }
            }
            else if (link.Kind == "barge-key" &&
                     modifierIndex.TryGetValue(link.From, out int bargeModifier) &&
                     sourceIndex.TryGetValue(link.To, out int bargeSource))
            {
                preset.BargeKeys.Add(new PresetBargeKeyLink
                {
                    ModifierIndex = bargeModifier,
                    SourceIndex = bargeSource,
                });
            }
            else if (link.Kind == "source-modifier" &&
                     sourceIndex.TryGetValue(link.From, out int linkedSource) &&
                     modifierIndex.TryGetValue(link.To, out int linkedModifier))
            {
                preset.SourceModifiers.Add(new PresetSourceModifierLink
                {
                    SourceIndex = linkedSource,
                    ModifierIndex = linkedModifier,
                });
            }
            else if (link.Kind == "modifier-output" &&
                     modifierIndex.TryGetValue(link.From, out int outputModifier) &&
                     outputIndex.TryGetValue(link.To, out int linkedOutput))
            {
                preset.ModifierOutputs.Add(new PresetModifierOutputLink
                {
                    ModifierIndex = outputModifier,
                    OutputIndex = linkedOutput,
                    Gain = link.Gain,
                    Enabled = link.Enabled,
                });
            }
            else if (link.Kind == "modifier-modifier" &&
                     modifierIndex.TryGetValue(link.From, out int fromModifier) &&
                     modifierIndex.TryGetValue(link.To, out int toModifier))
            {
                preset.ModifierLinks.Add(new PresetModifierLink
                {
                    FromModifierIndex = fromModifier,
                    ToModifierIndex = toModifier,
                });
            }
        }

        foreach (var entry in _nodes.Values)
        {
            if (entry.Modifier is not { IsMixer: true } || !modifierIndex.TryGetValue(entry.Id, out int mixerIndex))
            {
                continue;
            }

            foreach (var link in _links.Where(link => link.To == entry.Id && link.Kind != "sidechain"))
            {
                var saved = new PresetMixerInput
                {
                    ModifierIndex = mixerIndex,
                    Gain = Finite(link.Gain, 1f),
                    Pan = Finite(link.Pan),
                    DelayMs = Finite(link.DelayMs),
                    Enabled = link.Enabled,
                    Solo = link.Solo,
                    BusB = link.BusB,
                    Inverted = link.Inverted,
                };

                if (sourceIndex.TryGetValue(link.From, out int inputSource))
                {
                    saved.SourceIndex = inputSource;
                }
                else if (modifierIndex.TryGetValue(link.From, out int inputModifier))
                {
                    saved.InputModifierIndex = inputModifier;
                }
                else
                {
                    continue;
                }

                preset.MixerInputs.Add(saved);
            }
        }

        if (included == null)
        SaveMidiBindings(preset, modifierIndex, sourceIndex, outputIndex);

        if (included == null)
        foreach (var frame in _frames)
        {
            preset.Frames.Add(new PresetFrame
            {
                Id = frame.Id,
                Name = frame.Name,
                X = frame.X,
                Y = frame.Y,
                Width = frame.Width,
                Height = frame.Height,
            });
        }

        if (included == null)
        {
            preset.Timeline = _timeline?.SnapshotProject(includePeaks: false);
        }

        return preset;
    }

    private static string DescribeSkippedNodes(IReadOnlyList<string> names) =>
        names.Count <= 3
            ? string.Join(", ", names)
            : $"{string.Join(", ", names.Take(3))} +{names.Count - 3} more";

    private static MMDevice ResolveRenderDevice(MMDeviceEnumerator enumerator, string? deviceId, string? title)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                var device = enumerator.GetDevice(deviceId);
                if (device.State == DeviceState.Active)
                {
                    return device;
                }

                device.Dispose();
            }
            catch
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                if (string.Equals(device.FriendlyName, title, StringComparison.OrdinalIgnoreCase))
                {
                    return device;
                }

                device.Dispose();
            }
        }

        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(title)
                ? "The saved output device is not available."
                : $"The saved output device '{title}' is not available.");
    }

    private static void RemapPresetTimelineNodeIds(
        TimelineProject project, IReadOnlyDictionary<string, string> modifierIds)
    {
        if (modifierIds.Count == 0 || project.Tracks == null)
        {
            return;
        }

        foreach (var track in project.Tracks)
        {
            if (track == null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(track.GeneratorNodeId) &&
                modifierIds.TryGetValue(track.GeneratorNodeId, out var generator))
            {
                track.GeneratorNodeId = generator;
            }

            if (track.Automation == null)
            {
                continue;
            }

            foreach (var lane in track.Automation)
            {
                if (lane != null &&
                    !string.IsNullOrWhiteSpace(lane.TargetNodeId) &&
                    modifierIds.TryGetValue(lane.TargetNodeId, out var target))
                {
                    lane.TargetNodeId = target;
                }
            }
        }
    }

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
                ShowError(ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                stagedTimeline.Dispose();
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

    private void SaveSession()
    {
        if (App.DemoMode || App.LiveDemoMode || (_nodes.Count == 0 && _frames.Count == 0))
        {
            return;
        }

        var skipped = new List<string>();
        if (!AtomicFile.TryWriteAllText(AppSettings.SessionPath, BuildPreset(skipped: skipped).ToJson(), out string error))
        {
            AppLog.Warning("Could not save the session: " + error);
            SetStatus("Could not save the session: " + error, isError: true);
            return;
        }

        MarkGeneratedTimelineFilesSaved();
        if (skipped.Count > 0)
        {
            ShowToast($"Session saved without {skipped.Count} unavailable device node(s): {DescribeSkippedNodes(skipped)}.");
        }
    }

    private void TryLoadSession()
    {
        try
        {
            string path = AppSettings.SessionPath;
            string backup = path + ".bak";
            if (!File.Exists(path) && !File.Exists(backup))
            {
                PublishGraph();
                return;
            }

            Preset preset;
            try
            {
                preset = Preset.FromJson(File.ReadAllText(File.Exists(path) ? path : backup));
            }
            catch (Exception primary) when (File.Exists(backup))
            {
                AppLog.Warning($"Could not read the last session, trying the backup: {primary.Message}");
                preset = Preset.FromJson(File.ReadAllText(backup));
            }

            if (!ApplyPreset(preset, autoRun: false, trustRecorderPaths: true))
            {
                PublishGraph();
                return;
            }

            SetStatus("Restored last session — routing is idle.");
        }
        catch (Exception ex)
        {
            PublishGraph();
            ShowError("Could not restore the last session: " + ex.Message, ex);
        }
    }

    private void DeleteSession()
    {
        if (App.DemoMode)
        {
            return;
        }

        try
        {
            if (File.Exists(AppSettings.SessionPath))
            {
                File.Delete(AppSettings.SessionPath);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not clear the saved session: " + ex.Message);
        }
    }

    private void SavePresetDialog()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save routing preset",
            Filter = "Ruse preset (*.ruse.json)|*.ruse.json|JSON (*.json)|*.json|All files (*.*)|*.*",
            FileName = "routing.ruse.json",
            DefaultExt = "json",
            AddExtension = true,
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Presets),
        };
        if (dialog.ShowDialog(_window) != true) return;

        var skipped = new List<string>();
        if (!AtomicFile.TryWriteAllText(dialog.FileName, BuildPreset(skipped: skipped).ToJson(), out string saveError))
        {
            SetStatus("Could not save the preset: " + saveError, isError: true);
            return;
        }

        MarkGeneratedTimelineFilesSaved();
        SetStatus(skipped.Count == 0
            ? $"Preset saved: {Path.GetFileName(dialog.FileName)}"
            : $"Preset saved without {skipped.Count} unavailable device node(s).");
        if (skipped.Count > 0)
        {
            ShowToast($"Preset saved without {skipped.Count} unavailable device node(s): {DescribeSkippedNodes(skipped)}.");
        }
    }

    private void LoadPresetDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load routing preset",
            Filter = "Ruse preset (*.ruse.json)|*.ruse.json|JSON (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Presets),
        };
        if (dialog.ShowDialog(_window) != true) return;

        Preset preset;
        try
        {
            preset = Preset.FromJson(File.ReadAllText(dialog.FileName));
        }
        catch (Exception ex)
        {
            ShowError("Could not read the preset: " + ex.Message, ex);
            return;
        }

        if (!ApplyPreset(preset, autoRun: false))
        {
            return;
        }

        ClearHistory();
        SetStatus($"Preset loaded: {Path.GetFileName(dialog.FileName)}. Press Start routing to run it.");
    }

    private void ApplySettings(SettingsDto settings)
    {
        string oldModel = _settings.TranscriberModel;
        string oldResolvedModel = TranscriptionModels.Resolve(oldModel);
        string oldTranslatorModel = _settings.TranslatorModel;
        string oldTranslatorTarget = _settings.TranslatorTarget;
        string oldTranslationProvider = _settings.TranslationProvider;
        string oldTtsModel = _settings.TtsModel;
        string oldStemModel = _settings.StemModel;
        bool oldStemKaraoke = _settings.StemKaraoke;
        _settings.AutoLoadSession = settings.AutoLoadSession;
        _settings.FollowPlayingApps = settings.FollowPlayingApps;
        _settings.RestoreAppRoutes = settings.RestoreAppRoutes;
        _settings.TimelineBounceOutputId = settings.TimelineBounceOutputId ?? "";
        _settings.TimelineBounceTailSeconds = Math.Clamp(settings.TimelineBounceTailSeconds, 0, 30);
        _settings.FollowOutputId = settings.FollowOutputId ?? "";
        _settings.UiLanguage = settings.UiLanguage is "pt-BR" or "es" or "fr" or "de" or "it" or "ja" or "ko" or "zh-CN"
            ? settings.UiLanguage
            : "en";
        _settings.Theme = settings.Theme switch
        {
            "ocean" => "blueprint",
            "ember" => "studio74",
            "midnightstudy" or "midnight" or "deepdive" or "glass" => "dark",
            "light" or "blueprint" or "studio74" or "vesper" => settings.Theme,
            "receiver" => "dark",
            _ => "dark",
        };
        _settings.UiScale = ClampUiScale(settings.UiScale);
        string motionMode = (settings.MotionMode ?? "system").ToLowerInvariant();
        _settings.MotionMode = motionMode is "reduced" or "full" ? motionMode : "system";
        ApplyWindowTheme();
        ApplyUiScale();
        _settings.StartRoutingOnLaunch = settings.StartRoutingOnLaunch;
        _settings.HighlightMutedNodes = settings.HighlightMutedNodes;
        _settings.SignalGlow = settings.SignalGlow;
        _settings.SnapToGrid = settings.SnapToGrid;
        _settings.HighlightCableOnHover = settings.HighlightCableOnHover;
        _settings.CableAnimation = settings.CableAnimation;
        _settings.CablePhysics = settings.CablePhysics;
        _settings.CanvasShadows = settings.CanvasShadows;
        _settings.CableGlow = settings.CableGlow;
        _settings.ConnectorAnimation = settings.ConnectorAnimation;
        _settings.MinimapMode = Math.Clamp(settings.MinimapMode, 0, 2);
        _settings.ShowWelcomeScreen = settings.ShowWelcomeScreen;
        bool trayChanged = _settings.MinimizeToTray != settings.MinimizeToTray ||
            _settings.StartMinimized != settings.StartMinimized ||
            _settings.MinimizeToTrayOnMinimize != settings.MinimizeToTrayOnMinimize;
        _settings.MinimizeToTray = settings.MinimizeToTray;
        _settings.StartMinimized = settings.StartMinimized;
        _settings.MinimizeToTrayOnMinimize = settings.MinimizeToTrayOnMinimize;
        if (trayChanged)
        {
            _settings.TrayPromptShown = true;
        }

        _settings.ShowDiagnostics = settings.ShowDiagnostics;
        bool controlApiChanged =
            _settings.ControlApiEnabled != settings.ControlApiEnabled ||
            _settings.ControlApiPort != Math.Clamp(settings.ControlApiPort, 0, 65535);
        _settings.ControlApiEnabled = settings.ControlApiEnabled;
        _settings.ControlApiPort = Math.Clamp(settings.ControlApiPort, 0, 65535);
        bool updateSettingsChanged =
            _settings.UpdateAutoCheck != settings.UpdateAutoCheck ||
            _settings.UpdateCheckIntervalDays != settings.UpdateCheckIntervalDays;
        _settings.UpdateAutoCheck = settings.UpdateAutoCheck;
        _settings.UpdateCheckIntervalDays = settings.UpdateCheckIntervalDays is 1 or 7 or 30
            ? settings.UpdateCheckIntervalDays
            : 1;
        bool audioEngineChanged =
            _settings.AudioAutoMode != settings.AudioAutoMode ||
            _settings.LowLatencyMode != settings.LowLatencyMode ||
            Math.Abs(_settings.AudioBlockSizeMs - settings.AudioBlockSizeMs) > 0.001 ||
            !string.Equals(_settings.OutputBufferMode, settings.OutputBufferMode, StringComparison.OrdinalIgnoreCase) ||
            _settings.OutputBufferManualMs != settings.OutputBufferManualMs ||
            !string.Equals(_settings.CaptureBufferMode, settings.CaptureBufferMode, StringComparison.OrdinalIgnoreCase) ||
            _settings.CaptureBufferMs != settings.CaptureBufferMs ||
            _settings.ExclusiveSafetyMarginMs != settings.ExclusiveSafetyMarginMs ||
            _settings.CrossfadeMs != settings.CrossfadeMs ||
            !string.Equals(_settings.EngineCushionMode, settings.EngineCushionMode, StringComparison.OrdinalIgnoreCase) ||
            _settings.EngineCushionManualMs != settings.EngineCushionManualMs ||
            _settings.ElasticRing != settings.ElasticRing;
        _settings.AudioAutoMode = settings.AudioAutoMode;
        _settings.LowLatencyMode = settings.LowLatencyMode;
        _settings.AudioBlockSizeMs = Math.Clamp(settings.AudioBlockSizeMs, 2.5, 10.0);
        _settings.OutputBufferMode = settings.OutputBufferMode ?? "balanced";
        _settings.OutputBufferManualMs = Math.Clamp(settings.OutputBufferManualMs, 2, 40);
        _settings.CaptureBufferMode = string.Equals(
            settings.CaptureBufferMode, "manual", StringComparison.OrdinalIgnoreCase)
            ? "manual" : "auto";
        _settings.CaptureBufferMs = Math.Clamp(settings.CaptureBufferMs, 5, 60);
        _settings.ExclusiveSafetyMarginMs = Math.Clamp(settings.ExclusiveSafetyMarginMs, 0, 10);
        _settings.CrossfadeMs = Math.Clamp(settings.CrossfadeMs, 2, 20);
        _settings.EngineCushionMode = settings.EngineCushionMode ?? "auto";
        _settings.EngineCushionManualMs = Math.Clamp(settings.EngineCushionManualMs, 2, 50);
        _settings.ElasticRing = settings.ElasticRing;
        _settings.AggressiveOutputCushion = settings.AggressiveOutputCushion;
        OutputNode.AggressiveCushion = _settings.AggressiveOutputCushion;
        _settings.ClipGuard = settings.ClipGuard;
        OutputNode.ClipGuardEnabled = _settings.ClipGuard;
        _settings.LowLatencyWasapi = settings.LowLatencyWasapi;
        OutputNode.LowLatencyWasapi = _settings.LowLatencyWasapi;
        _settings.RawWasapiOutput = settings.RawWasapiOutput;
        OutputNode.RawMode = _settings.RawWasapiOutput;
        _settings.ExclusiveOutput = settings.ExclusiveOutput;
        OutputNode.ExclusiveMode = _settings.ExclusiveOutput;
        bool nativePreferenceChanged = _settings.PreferNativePassthrough != settings.PreferNativePassthrough;
        _settings.PreferNativePassthrough = settings.PreferNativePassthrough;
        if (nativePreferenceChanged)
        {
            ApplyNativePassthroughPreference();
        }
        bool gpuChanged = _settings.UseGpu != settings.UseGpu;
        _settings.UseGpu = settings.UseGpu;
        ModelRuntime.UseGpu = _settings.UseGpu;
        _settings.IsolateVst3 = settings.IsolateVst3;
        Vst3ProcessorFactory.UseIsolation = _settings.IsolateVst3;
        bool midiEnabledChanged = _settings.MidiEnabled != settings.MidiEnabled;
        bool midiChanged =
            midiEnabledChanged ||
            !string.Equals(
                _settings.MidiInputDevice,
                settings.MidiInputDevice ?? "",
                StringComparison.OrdinalIgnoreCase);
        bool midiTransportChanged =
            midiChanged ||
            !string.Equals(
                _settings.MidiTransportInputDevice,
                settings.MidiTransportInputDevice ?? "",
                StringComparison.OrdinalIgnoreCase);
        bool midiOutputChanged =
            midiEnabledChanged ||
            !string.Equals(
                _settings.MidiOutputDevice,
                settings.MidiOutputDevice ?? "",
                StringComparison.OrdinalIgnoreCase);
        _settings.MidiEnabled = settings.MidiEnabled;
        _settings.MidiInputDevice = settings.MidiInputDevice ?? "";
        _settings.MidiTransportInputDevice = settings.MidiTransportInputDevice ?? "";
        _settings.MidiOutputDevice = settings.MidiOutputDevice ?? "";
        if (gpuChanged)
        {
            ModelRuntime.ClearGpuFallback();
        }
        _settings.TranscriberModel = TranscriptionModels.Find(settings.TranscriberModel)?.Id ?? TranscriptionModels.DefaultId;
        _settings.TranslatorModel = TranslationModels.Find(settings.TranslatorModel)?.Id ?? TranslationModels.DefaultId;
        _settings.TranslatorTarget = TranslationLanguages.Normalize(settings.TranslatorTarget);
        _settings.TranslationGlossary = settings.TranslationGlossary ?? "";
        _settings.TranslationMemoryEnabled = settings.TranslationMemoryEnabled;
        TranslationSettings.Update(_settings.TranslationGlossary, _settings.TranslationMemoryEnabled);
        _settings.TranslationProvider = string.Equals(settings.TranslationProvider, "opus", StringComparison.OrdinalIgnoreCase)
            ? "opus" : "qwen";
        _settings.TtsModel = TtsModels.Find(settings.TtsModel)?.Id ?? TtsModels.DefaultId;
        _settings.TtsSpeed = Math.Clamp(settings.TtsSpeed <= 0 ? 1f : settings.TtsSpeed, 0.5f, 2f);
        _settings.StemModel = StemSeparationService.FindModel(settings.StemModel).Id;
        _settings.StemSampleRate = StemSeparationService.NormalizeSampleRate(settings.StemSampleRate);
        _settings.StemOutputFormat = StemSeparationService.FormatId(
            StemSeparationService.ParseFormat(settings.StemOutputFormat));
        _settings.StemKaraoke = settings.StemKaraoke;
        _settings.StemOutputDirectory = NormalizeStemOutputDirectory(settings.StemOutputDirectory);
        _settings.StreamingAsrEnabled = settings.StreamingAsrEnabled;
        StreamingAsrOptions.Enabled = _settings.StreamingAsrEnabled;
        _settings.SpeechLatencyMode = string.Equals(settings.SpeechLatencyMode, "dubbing", StringComparison.OrdinalIgnoreCase)
            ? "dubbing" : "balanced";
        SpeechLatencySettings.Dubbing = _settings.SpeechLatencyMode == "dubbing";
        StartupRegistration.SetEnabled(settings.StartWithWindows);
        _settings.Save();
        ConfigureAudioEngine();
        if (midiChanged)
        {
            _ = ConfigureMidiAsync();
        }
        if (midiTransportChanged)
        {
            _ = ConfigureMidiTransportAsync();
        }
        if (midiOutputChanged)
        {
            _ = ConfigureMidiOutputAsync();
        }

        // App-follow should notice a newly playing app as it starts, not up to
        // four seconds later when the first sound is already gone.
        _appsIdleScans = 0;
        _appsTimer.Interval = TimeSpan.FromMilliseconds(_settings.FollowPlayingApps ? 750 : 4000);
        if (_settings.FollowPlayingApps)
        {
            RefreshApps();
        }

        if (gpuChanged)
        {
            if (_settings.UseGpu)
            {
                _ = Task.Run(ModelRuntime.ConfigureNativeLibraries);
            }

            SpeechModelCache.DropAll();
            TranslationModelCache.DropAll();
            TranslationModelProbe.Clear();
            RestartSpeechSessions();
        }

        string newModel = TranscriptionModels.Resolve(_settings.TranscriberModel);
        if (!string.Equals(oldResolvedModel, newModel, StringComparison.OrdinalIgnoreCase))
        {
            // A node that was following the previous default should follow the
            // new default too. Compare against the resolved model, not the raw
            // setting, so a node that fell back to another installed model is
            // not left behind when the user picks a new default.
            foreach (var entry in _nodes.Values.Where(entry =>
                         (entry.Modifier?.Processors.OfType<TranscriptionProcessor>().Any() == true ||
                          entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true) &&
                         (string.IsNullOrEmpty(entry.TranscriberModel) ||
                          string.Equals(entry.TranscriberModel, oldResolvedModel, StringComparison.OrdinalIgnoreCase))))
            {
                ApplyTranscriberModel(entry, newModel);
            }
        }

        string newTranslatorModel = TranslationModels.Resolve(_settings.TranslatorModel);
        string newTranslatorTarget = TranslationLanguages.Normalize(_settings.TranslatorTarget);
        bool providerChanged = !string.Equals(
            oldTranslationProvider, _settings.TranslationProvider, StringComparison.OrdinalIgnoreCase);
        foreach (var entry in _nodes.Values.Where(entry =>
                     entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true))
        {
            bool modelChanged = !string.Equals(entry.TranslatorModel, newTranslatorModel, StringComparison.OrdinalIgnoreCase) &&
                                (string.IsNullOrEmpty(entry.TranslatorModel) ||
                                 string.Equals(entry.TranslatorModel, oldTranslatorModel, StringComparison.OrdinalIgnoreCase));
            bool targetChanged = !string.Equals(entry.TranslatorTarget, newTranslatorTarget, StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(entry.TranslatorTarget, oldTranslatorTarget, StringComparison.OrdinalIgnoreCase);
            if (modelChanged || targetChanged || providerChanged)
            {
                ApplyTranslatorSettings(entry,
                    modelChanged ? newTranslatorModel : entry.TranslatorModel,
                    targetChanged ? newTranslatorTarget : entry.TranslatorTarget);
            }
        }

        string newTtsModel = TtsModels.Find(_settings.TtsModel)?.Id ?? TtsModels.DefaultId;
        if (!string.Equals(oldTtsModel, newTtsModel, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var entry in _nodes.Values.Where(entry => entry.Source?.Kind == SourceKind.Tts &&
                         (string.IsNullOrEmpty(entry.TtsModel) || string.Equals(entry.TtsModel, oldTtsModel, StringComparison.OrdinalIgnoreCase))))
            {
                entry.TtsModel = newTtsModel;
            }
        }

        if (trayChanged)
        {
            _window.SyncTrayIcon();
        }

        bool graphSettingsChanged =
            !string.Equals(oldResolvedModel, newModel, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(oldTranslatorModel, newTranslatorModel, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(oldTranslatorTarget, newTranslatorTarget, StringComparison.OrdinalIgnoreCase) ||
            providerChanged ||
            !string.Equals(oldTtsModel, newTtsModel, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(oldStemModel, _settings.StemModel, StringComparison.OrdinalIgnoreCase) ||
            oldStemKaraoke != _settings.StemKaraoke;

        PublishSettings();
        if (graphSettingsChanged)
        {
            PublishGraph();
        }
        if (controlApiChanged)
        {
            _ = RestartControlServerAsync();
        }

        if (updateSettingsChanged)
        {
            _ = _updates.MaybeAutoCheckAsync();
        }

        if (audioEngineChanged && _running)
        {
            StopRouting();
            StartRouting();
        }
        else
        {
            SetStatus("Settings saved.");
        }
    }

    /// <summary>Reopens speech sessions so a backend change takes effect immediately.</summary>
    private void RestartSpeechSessions()
    {
        foreach (var entry in _nodes.Values)
        {
            if (entry.Modifier == null)
            {
                continue;
            }

            foreach (var transcriber in entry.Modifier.Processors.OfType<TranscriptionProcessor>())
            {
                TranscriptionRegistry.Stop(transcriber.TapId);
                if (!string.IsNullOrEmpty(entry.TranscriberModel))
                {
                    TranscriptionRegistry.Ensure(transcriber.TapId, entry.TranscriberModel);
                }
            }

            foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
            {
                TranslationRegistry.Stop(translator.TapId);
                if (!string.IsNullOrEmpty(entry.TranscriberModel))
                {
                    TranslationRegistry.Ensure(
                        translator.TapId,
                        entry.TranscriberModel,
                        entry.TranslatorModel ?? "",
                        entry.TranslatorTarget ?? TranslationLanguages.DefaultCode,
                        _settings.TranslationProvider);
                }
            }
        }
    }

    private void ApplyTranscriberModel(NodeEntry entry, string? modelId)
    {
        if (entry.Modifier == null)
        {
            return;
        }

        bool hasTranslator = entry.Modifier.Processors.OfType<TranslatorProcessor>().Any();
        string? translatorSpeechModel = hasTranslator
            ? TranscriptionModels.ResolveMultilingual(modelId)
            : null;
        entry.TranscriberModel = hasTranslator ? translatorSpeechModel : modelId;
        foreach (var transcriber in entry.Modifier.Processors.OfType<TranscriptionProcessor>())
        {
            TranscriptionRegistry.Stop(transcriber.TapId);
            if (!string.IsNullOrEmpty(modelId))
            {
                TranscriptionRegistry.Ensure(transcriber.TapId, modelId);
            }
        }

        foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
        {
            TranslationRegistry.Stop(translator.TapId);
            if (!string.IsNullOrEmpty(translatorSpeechModel))
            {
                TranslationRegistry.Ensure(
                    translator.TapId,
                    translatorSpeechModel,
                    entry.TranslatorModel ?? "",
                    entry.TranslatorTarget ?? TranslationLanguages.DefaultCode,
                    _settings.TranslationProvider);
            }
        }
    }

    private void ApplyTranslatorSettings(NodeEntry entry, string? translationModel, string? target)
    {
        if (entry.Modifier == null)
        {
            return;
        }

        entry.TranslatorTarget = TranslationLanguages.Normalize(target);
        entry.TranslatorModel = TranslationLanguages.NeedsModel(entry.TranslatorTarget)
            ? TranslationModels.Resolve(translationModel)
            : null;
        string speechModel = TranscriptionModels.ResolveMultilingual(entry.TranscriberModel);
        entry.TranscriberModel = string.IsNullOrEmpty(speechModel) ? null : speechModel;

        foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
        {
            TranslationRegistry.Stop(translator.TapId);
            if (!string.IsNullOrEmpty(speechModel))
            {
                TranslationRegistry.Ensure(
                    translator.TapId,
                    speechModel,
                    entry.TranslatorModel ?? "",
                    entry.TranslatorTarget,
                    _settings.TranslationProvider);
            }
        }

        RestartTranslatorText(entry);
    }

    private void SetTranscriberModel(string id, string modelId)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<TranscriptionProcessor>().Any() != true)
        {
            return;
        }

        if (!TranscriptionModels.IsInstalled(modelId))
        {
            SetStatus("That speech model is not installed.", isError: true);
            return;
        }

        ApplyTranscriberModel(entry, modelId);
        SetStatus($"{entry.Title}: using {TranscriptionModels.Find(modelId)?.Name ?? modelId}.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private async void DownloadTranscriberModel(string modelId)
    {
        var model = TranscriptionModels.Find(modelId);
        if (model == null) return;
        if (_modelDownloadCancel != null)
        {
            SetStatus("Another speech model is already downloading.", isError: true);
            return;
        }

        var cancel = new CancellationTokenSource();
        _modelDownloadCancel = cancel;
        var progress = new Progress<TranscriberModelProgress>(PublishModelProgress);
        try
        {
            await TranscriptionModels.DownloadAsync(modelId, progress, cancel.Token);
            ModelProbe.Clear();
            if (string.IsNullOrEmpty(TranscriptionModels.Resolve(_settings.TranscriberModel)))
            {
                _settings.TranscriberModel = modelId;
                _settings.Save();
            }

            foreach (var entry in _nodes.Values.Where(entry =>
                         (entry.Modifier?.Processors.OfType<TranscriptionProcessor>().Any() == true ||
                          entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true) &&
                         (string.IsNullOrEmpty(entry.TranscriberModel) ||
                          string.Equals(entry.TranscriberModel, modelId, StringComparison.OrdinalIgnoreCase))))
            {
                ApplyTranscriberModel(entry, modelId);
            }

            bool otherNodes = _nodes.Values.Any(entry =>
                entry.Modifier?.Processors.OfType<TranscriptionProcessor>().Any() == true &&
                !string.Equals(entry.TranscriberModel, modelId, StringComparison.OrdinalIgnoreCase));

            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus(otherNodes
                ? $"{model.Name} installed. Select it in the Transcriber node to use it."
                : $"{model.Name} installed.");
        }
        catch (OperationCanceledException)
        {
            SetStatus($"{model.Name} download cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"{model.Name} download failed: {ex.Message}", isError: true);
        }
        finally
        {
            _modelDownloadCancel = null;
            cancel.Dispose();
            PublishSettings();
        }
    }

    private void CancelTranscriberDownload()
    {
        _modelDownloadCancel?.Cancel();
    }

    private void PublishModelProgress(TranscriberModelProgress progress)
    {
        _modelDownload = progress;
        long now = Environment.TickCount64;
        if (progress.Phase is "done" or "error" or "cancelled" || now - _lastModelPublish >= 150)
        {
            _lastModelPublish = now;
            PublishSettings();
        }

        if (progress.Phase is "done" or "error" or "cancelled")
        {
            SetStatus(progress.Message, isError: progress.Phase == "error");
        }
        else if (now - _lastModelStatus >= 1000)
        {
            _lastModelStatus = now;
            SetStatus(progress.Message);
        }
    }

    private async void DeleteTranscriberModel(string modelId)
    {
        var model = TranscriptionModels.Find(modelId);
        if (model == null) return;

        try
        {
            if (_modelDownload is { } download &&
                string.Equals(download.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
            {
                _modelDownloadCancel?.Cancel();
            }

            TranscriptionRegistry.StopModel(modelId);
            TranslationRegistry.StopSpeechModel(modelId);
            SpeechModelCache.Drop(modelId);
            await TranscriptionModels.DeleteAsync(modelId).ConfigureAwait(true);
            ModelProbe.Clear();

            string fallback = TranscriptionModels.Resolve(
                string.Equals(_settings.TranscriberModel, modelId, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : _settings.TranscriberModel);
            if (string.Equals(_settings.TranscriberModel, modelId, StringComparison.OrdinalIgnoreCase))
            {
                _settings.TranscriberModel = fallback;
                _settings.Save();
            }

            foreach (var entry in _nodes.Values.Where(entry =>
                         (entry.Modifier?.Processors.OfType<TranscriptionProcessor>().Any() == true ||
                          entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true) &&
                         string.Equals(entry.TranscriberModel, modelId, StringComparison.OrdinalIgnoreCase)))
            {
                ApplyTranscriberModel(entry, fallback);
            }

            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{model.Name} removed.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not remove {model.Name}: {ex.Message}", isError: true);
            AppLog.Error($"Could not delete speech model '{modelId}'.", ex);
        }
    }

    private void ClearTranscription(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        foreach (var transcriber in entry.Modifier.Processors.OfType<TranscriptionProcessor>())
        {
            TranscriptionRegistry.Clear(transcriber.TapId);
        }

        SetStatus($"{entry.Title}: transcript cleared.");
        PublishTelemetry(force: true);
    }

    private void RestartTranscription(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        string modelId = string.IsNullOrEmpty(entry.TranscriberModel)
            ? TranscriptionModels.Resolve(_settings.TranscriberModel)
            : entry.TranscriberModel;
        if (string.IsNullOrEmpty(modelId))
        {
            SetStatus("Install a speech model before retrying.", isError: true);
            return;
        }

        entry.TranscriberModel = modelId;
        ModelProbe.Invalidate(TranscriptionModels.GetInstalledPath(modelId));
        foreach (var transcriber in entry.Modifier.Processors.OfType<TranscriptionProcessor>())
        {
            TranscriptionRegistry.Restart(transcriber.TapId, modelId);
        }

        SetStatus($"{entry.Title}: transcription restarted.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ExportTranscription(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        var transcriber = entry.Modifier.Processors.OfType<TranscriptionProcessor>().FirstOrDefault();
        if (transcriber == null) return;

        var snapshot = TranscriptionRegistry.Snapshot(transcriber.TapId, includeCues: true);
        string text = snapshot?.Transcript?.Trim() ?? "";
        if (text.Length == 0)
        {
            SetStatus("There is no transcript to export yet.", isError: true);
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export transcript",
            Filter = "SubRip subtitles (*.srt)|*.srt|WebVTT subtitles (*.vtt)|*.vtt|Text file (*.txt)|*.txt|All files (*.*)|*.*",
            FileName = SanitizeFileName(entry.Title) + ".srt",
            DefaultExt = "srt",
            AddExtension = true,
            FilterIndex = 1,
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Exports),
        };
        if (dialog.ShowDialog(_window) != true) return;

        int filter = dialog.FilterIndex;
        string extension = filter switch
        {
            1 => ".srt",
            2 => ".vtt",
            3 => ".txt",
            _ => Path.GetExtension(dialog.FileName).ToLowerInvariant(),
        };
        string path = filter is 1 or 2 or 3
            ? Path.ChangeExtension(dialog.FileName, extension)
            : dialog.FileName;
        if (extension is ".srt" or ".vtt")
        {
            var cues = snapshot?.Segments is { Count: > 0 } segments
                ? segments
                : new[] { new SubtitleCue(0, 1, text) };
            File.WriteAllText(path,
                extension == ".vtt" ? SubtitleExporter.Vtt(cues) : SubtitleExporter.Srt(cues));
        }
        else
        {
            File.WriteAllText(path,
                $"{entry.Title}{Environment.NewLine}" +
                $"{DateTime.Now:yyyy-MM-dd HH:mm}{Environment.NewLine}{Environment.NewLine}" +
                text + Environment.NewLine);
        }

        SetStatus($"Transcript saved: {Path.GetFileName(path)}");
    }

    private void SetTranslatorTarget(string id, string target)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() != true)
        {
            return;
        }

        string code = TranslationLanguages.Normalize(target);
        ApplyTranslatorSettings(entry, entry.TranslatorModel, code);
        var language = TranslationLanguages.Find(code);
        SetStatus($"{entry.Title}: translating to {language?.Label ?? code}.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetTranslatorModel(string id, string modelId)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() != true)
        {
            return;
        }

        if (!TranslationModels.IsInstalled(modelId))
        {
            SetStatus("That translation model is not installed.", isError: true);
            return;
        }

        ApplyTranslatorSettings(entry, modelId, entry.TranslatorTarget);
        SetStatus($"{entry.Title}: using {TranslationModels.Find(modelId)?.Name ?? modelId}.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private async void DownloadTranslationModel(string modelId)
    {
        var model = TranslationModels.Find(modelId);
        if (model == null) return;
        if (_translationDownloadCancel != null)
        {
            SetStatus("Another translation model is already downloading.", isError: true);
            return;
        }

        var cancel = new CancellationTokenSource();
        _translationDownloadCancel = cancel;
        var progress = new Progress<TranslationModelProgress>(PublishTranslationProgress);
        try
        {
            await TranslationModels.DownloadAsync(modelId, progress, cancel.Token);
            TranslationModelProbe.Clear();
            if (string.IsNullOrEmpty(TranslationModels.Resolve(_settings.TranslatorModel)))
            {
                _settings.TranslatorModel = modelId;
                _settings.Save();
            }

            foreach (var entry in _nodes.Values.Where(entry =>
                         entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true &&
                         (string.IsNullOrEmpty(entry.TranslatorModel) ||
                          string.Equals(entry.TranslatorModel, modelId, StringComparison.OrdinalIgnoreCase))))
            {
                ApplyTranslatorSettings(entry, modelId, entry.TranslatorTarget);
            }

            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{model.Name} installed.");
        }
        catch (OperationCanceledException)
        {
            SetStatus($"{model.Name} download cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"{model.Name} download failed: {ex.Message}", isError: true);
        }
        finally
        {
            _translationDownloadCancel = null;
            cancel.Dispose();
            PublishSettings();
        }
    }

    private async void DownloadOpusTranslationModel(string modelId)
    {
        var model = OpusTranslationModels.Find(modelId);
        if (model == null) return;
        if (_translationDownloadCancel != null)
        {
            SetStatus("Another translation model is already downloading.", isError: true);
            return;
        }

        var cancel = new CancellationTokenSource();
        _translationDownloadCancel = cancel;
        var progress = new Progress<TranslationModelProgress>(PublishTranslationProgress);
        try
        {
            await OpusTranslationModels.DownloadAsync(modelId, progress, cancel.Token);
            RestartTranslationNodes();
            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{model.Name} installed.");
        }
        catch (OperationCanceledException)
        {
            SetStatus($"{model.Name} download cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"{model.Name} download failed: {ex.Message}", isError: true);
        }
        finally
        {
            _translationDownloadCancel = null;
            cancel.Dispose();
            PublishSettings();
        }
    }

    private async void DeleteOpusTranslationModel(string modelId)
    {
        var model = OpusTranslationModels.Find(modelId);
        if (model == null) return;
        try
        {
            if (_translationDownload is { } download &&
                string.Equals(download.ModelId, "opus:" + modelId, StringComparison.OrdinalIgnoreCase))
            {
                _translationDownloadCancel?.Cancel();
            }

            OpusMtEngine.Drop(modelId);
            await OpusTranslationModels.DeleteAsync(modelId).ConfigureAwait(true);
            RestartTranslationNodes();
            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{model.Name} removed.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not remove {model.Name}: {ex.Message}", isError: true);
            AppLog.Error($"Could not delete OPUS-MT model '{modelId}'.", ex);
        }
    }

    private void RestartTranslationNodes()
    {
        foreach (var entry in _nodes.Values.Where(entry =>
                     entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true))
        {
            ApplyTranslatorSettings(entry, entry.TranslatorModel, entry.TranslatorTarget);
        }
    }

    private void CancelTranslationDownload()
    {
        _translationDownloadCancel?.Cancel();
    }

    private void PublishTranslationProgress(TranslationModelProgress progress)
    {
        _translationDownload = progress;
        long now = Environment.TickCount64;
        if (progress.Phase is "done" or "error" or "cancelled" || now - _lastTranslationPublish >= 150)
        {
            _lastTranslationPublish = now;
            PublishSettings();
        }

        if (progress.Phase is "done" or "error" or "cancelled")
        {
            SetStatus(progress.Message, isError: progress.Phase == "error");
        }
        else if (now - _lastTranslationStatus >= 1000)
        {
            _lastTranslationStatus = now;
            SetStatus(progress.Message);
        }
    }

    private async void DeleteTranslationModel(string modelId)
    {
        var model = TranslationModels.Find(modelId);
        if (model == null) return;

        try
        {
            if (_translationDownload is { } download &&
                string.Equals(download.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
            {
                _translationDownloadCancel?.Cancel();
            }

            TranslationRegistry.StopTranslationModel(modelId);
            TranslationModelCache.Drop(modelId);
            await TranslationModels.DeleteAsync(modelId).ConfigureAwait(true);
            TranslationModelProbe.Clear();

            string fallback = TranslationModels.Resolve(
                string.Equals(_settings.TranslatorModel, modelId, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : _settings.TranslatorModel);
            if (string.Equals(_settings.TranslatorModel, modelId, StringComparison.OrdinalIgnoreCase))
            {
                _settings.TranslatorModel = fallback;
                _settings.Save();
            }

            foreach (var entry in _nodes.Values.Where(entry =>
                         entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true &&
                         string.Equals(entry.TranslatorModel, modelId, StringComparison.OrdinalIgnoreCase)))
            {
                ApplyTranslatorSettings(entry, fallback, entry.TranslatorTarget);
            }

            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{model.Name} removed.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not remove {model.Name}: {ex.Message}", isError: true);
            AppLog.Error($"Could not delete translation model '{modelId}'.", ex);
        }
    }

    private void ClearTranslation(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
        {
            TranslationRegistry.Clear(translator.TapId);
        }

        SetStatus($"{entry.Title}: translation cleared.");
        PublishTelemetry(force: true);
    }

    private void RestartTranslation(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        string speechModel = TranscriptionModels.ResolveMultilingual(
            string.IsNullOrEmpty(entry.TranscriberModel)
                ? _settings.TranscriberModel
                : entry.TranscriberModel);
        string translationModel = string.IsNullOrEmpty(entry.TranslatorModel)
            ? TranslationModels.Resolve(_settings.TranslatorModel)
            : entry.TranslatorModel;
        string target = TranslationLanguages.Normalize(entry.TranslatorTarget);

        if (string.IsNullOrEmpty(speechModel))
        {
            SetStatus("Install a multilingual speech model before retrying.", isError: true);
            return;
        }

        if (TranslationLanguages.NeedsModel(target) &&
            _settings.TranslationProvider != "opus" &&
            string.IsNullOrEmpty(translationModel))
        {
            SetStatus("Install a translation model before retrying.", isError: true);
            return;
        }

        entry.TranscriberModel = speechModel;
        entry.TranslatorModel = TranslationLanguages.NeedsModel(target) ? translationModel : null;
        ModelProbe.Invalidate(TranscriptionModels.GetInstalledPath(speechModel));
        TranslationModelProbe.Invalidate(TranslationModels.GetInstalledPath(translationModel));
        foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
        {
            TranslationRegistry.Restart(
                translator.TapId,
                speechModel,
                entry.TranslatorModel ?? "",
                target,
                _settings.TranslationProvider);
        }

        SetStatus($"{entry.Title}: translation restarted.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ExportTranslation(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        var translator = entry.Modifier.Processors.OfType<TranslatorProcessor>().FirstOrDefault();
        if (translator == null) return;

        var snapshot = TranslationRegistry.Snapshot(translator.TapId, includeCues: true);
        string source = snapshot?.SourceText?.Trim() ?? "";
        string translated = snapshot?.TranslatedText?.Trim() ?? "";
        if (source.Length == 0 && translated.Length == 0)
        {
            SetStatus("There is no translation to export yet.", isError: true);
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export translation",
            Filter = "SubRip subtitles (*.srt)|*.srt|WebVTT subtitles (*.vtt)|*.vtt|Text file (*.txt)|*.txt|All files (*.*)|*.*",
            FileName = SanitizeFileName(entry.Title) + ".srt",
            DefaultExt = "srt",
            AddExtension = true,
            FilterIndex = 1,
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Exports),
        };
        if (dialog.ShowDialog(_window) != true) return;

        int filter = dialog.FilterIndex;
        string extension = filter switch
        {
            1 => ".srt",
            2 => ".vtt",
            3 => ".txt",
            _ => Path.GetExtension(dialog.FileName).ToLowerInvariant(),
        };
        string path = filter is 1 or 2 or 3
            ? Path.ChangeExtension(dialog.FileName, extension)
            : dialog.FileName;
        if (extension is ".srt" or ".vtt")
        {
            if (translated.Length == 0)
            {
                SetStatus("There is no translated text to export yet.", isError: true);
                return;
            }

            var cues = snapshot?.TranslatedSegments is { Count: > 0 } segments
                ? segments
                : new[] { new SubtitleCue(0, 1, translated) };
            File.WriteAllText(path,
                extension == ".vtt" ? SubtitleExporter.Vtt(cues) : SubtitleExporter.Srt(cues));
        }
        else
        {
            string targetLabel = TranslationLanguages.Find(entry.TranslatorTarget)?.Label ?? entry.TranslatorTarget ?? "";
            File.WriteAllText(path,
                $"{entry.Title}{Environment.NewLine}" +
                $"{DateTime.Now:yyyy-MM-dd HH:mm}{Environment.NewLine}{Environment.NewLine}" +
                $"Original{Environment.NewLine}{source}{Environment.NewLine}{Environment.NewLine}" +
                $"{targetLabel}{Environment.NewLine}{translated}{Environment.NewLine}");
        }

        SetStatus($"Translation saved: {Path.GetFileName(path)}");
    }

    private void OpenTranslationModelsFolder()
    {
        try
        {
            Directory.CreateDirectory(TranslationModels.Root);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = TranslationModels.Root,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetStatus("Could not open the translation models folder: " + ex.Message, isError: true);
        }
    }

    private void CopyDiagnostics()
    {
        try
        {
            bool full = _settings.ShowDiagnostics;
            System.Windows.Clipboard.SetText(full ? BuildDiagnosticsReport() : BuildBasicDiagnosticsReport());
            SetStatus(full ? "Full diagnostics copied to the clipboard." : "Basic diagnostics copied to the clipboard.");
        }
        catch (Exception ex)
        {
            SetStatus("Could not copy diagnostics: " + ex.Message, isError: true);
        }
    }

    private void OpenSoundSettings()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ms-settings:sound",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetStatus("Could not open Windows sound settings: " + ex.Message, isError: true);
        }
    }

    private void OpenTranscriberModelsFolder()
    {
        Directory.CreateDirectory(TranscriptionModels.Root);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = TranscriptionModels.Root,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetStatus("Could not open the models folder: " + ex.Message, isError: true);
        }
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '-');
        }

        return string.IsNullOrWhiteSpace(name) ? "transcript" : name.Trim();
    }

    private static long TimelineAudioBudgetBytes()
    {
        long available = SystemMemory.AvailablePhysicalBytes;
        if (available <= 0)
        {
            return 0;
        }

        const long step = 128L * 1024 * 1024;
        long half = Math.Max(0, available / 2);
        long stepped = half / step * step;
        return Math.Clamp(
            stepped > 0 ? stepped : half,
            16L * 1024 * 1024,
            16L * 1024 * 1024 * 1024);
    }

    private static long EstimateTimelineAudioBytes(TimelineProject? project)
    {
        if (project?.Tracks == null)
        {
            return 0;
        }

        long maxFrames = AudioEngineConfig.SampleRate * 60L * 10L;
        long total = 0;
        var countedArrays = new HashSet<float[]>();
        var pitchedClips = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in project.Tracks)
        {
            if (track?.Automation == null)
            {
                continue;
            }

            foreach (var lane in track.Automation)
            {
                if (lane?.TargetNodeId == null ||
                    !lane.TargetNodeId.StartsWith(
                        TimelineService.ClipPitchAutomationPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                pitchedClips.Add(lane.TargetNodeId[
                    TimelineService.ClipPitchAutomationPrefix.Length..]);
            }
        }

        var paths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in project.Tracks)
        {
            if (track?.Clips == null)
            {
                continue;
            }

            foreach (var clip in track.Clips)
            {
                if (clip == null)
                {
                    continue;
                }

                if (clip.Audio != null)
                {
                    if (countedArrays.Add(clip.Audio))
                    {
                        total += (long)clip.Audio.Length * sizeof(float);
                    }

                    continue;
                }

                if (string.IsNullOrWhiteSpace(clip.SourcePath) ||
                    !TrustedPath.IsLocalFile(clip.SourcePath))
                {
                    continue;
                }

                bool forceDecode = pitchedClips.Contains(clip.Id) ||
                    Math.Abs(clip.PitchSemitones) > 0.0001f;
                paths[clip.SourcePath] = forceDecode ||
                    (paths.TryGetValue(clip.SourcePath, out bool existing) && existing);
            }
        }

        foreach (var (path, forceDecode) in paths)
        {
            long frames;
            try
            {
                using var reader = new AudioFileDecoder(path);
                frames = (long)Math.Round(
                    reader.TotalSeconds * AudioEngineConfig.SampleRate);
            }
            catch
            {
                frames = 0;
            }

            frames = Math.Clamp(frames, 0, maxFrames);
            if (forceDecode || frames <= TimelineService.StreamingThresholdFrames)
            {
                total += frames * 2 * sizeof(float);
            }
        }

        return total;
    }
}
