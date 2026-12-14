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
                    ChannelMode = entry.Source.ChannelMode.ToString(),
                    ChannelPair = entry.Source.ChannelPair,
                    MonoChannel = entry.Source.MonoChannel,
                    IncludeLfe = entry.Source.IncludeLfe,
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

}
