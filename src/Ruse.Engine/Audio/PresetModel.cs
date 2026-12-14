using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>
/// Serializable snapshot of a routing graph. Positions are stored so the
/// canvas looks identical after a reload.
/// </summary>
public sealed class Preset
{
    public string Name { get; set; } = "Preset";
    public List<PresetSource> Sources { get; set; } = new();
    public List<PresetOutput> Outputs { get; set; } = new();
    public List<PresetRoute> Routes { get; set; } = new();
    public TimelineProject? Timeline { get; set; }

    /// <summary>Effect-chain nodes placed on the canvas.</summary>
    public List<PresetModifier> Modifiers { get; set; } = new();

    /// <summary>Free-form text note nodes.</summary>
    public List<PresetTextNote> TextNotes { get; set; } = new();

    /// <summary>Per-input settings for mixer modifiers.</summary>
    public List<PresetMixerInput> MixerInputs { get; set; } = new();

    /// <summary>Background group frames used to organize the canvas.</summary>
    public List<PresetFrame> Frames { get; set; } = new();

    /// <summary>source â†’ modifier links, by index.</summary>
    public List<PresetSourceModifierLink> SourceModifiers { get; set; } = new();

    /// <summary>source → modifier key inputs, by index; these are not audible routes.</summary>
    public List<PresetSidechainLink> Sidechains { get; set; } = new();

    /// <summary>Transcriber/translator to TTS barge-in key links, by index.</summary>
    public List<PresetBargeKeyLink> BargeKeys { get; set; } = new();

    /// <summary>MIDI note/CC mappings for effect parameters.</summary>
    public List<PresetMidiBinding> MidiBindings { get; set; } = new();

    /// <summary>modifier â†’ output links, by index.</summary>
    public List<PresetModifierOutputLink> ModifierOutputs { get; set; } = new();

    /// <summary>modifier â†’ modifier links, by index.</summary>
    public List<PresetModifierLink> ModifierLinks { get; set; } = new();

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static Preset FromJson(string json) =>
        JsonSerializer.Deserialize<Preset>(json, Options) ?? new Preset();
}

public sealed class PresetSource
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string ControlId { get; set; } = "";
    public string Kind { get; set; } = "Application";
    public uint? ProcessId { get; set; }
    public string? ProcessName { get; set; }
    public string? DeviceId { get; set; }
    public string? FilePath { get; set; }
    public string? OutputId { get; set; }
    public string? Color { get; set; }
    public string? GroupId { get; set; }
    public bool Solo { get; set; }
    public bool FileLoop { get; set; }
    public float FileSpeed { get; set; } = 1f;
    public int FileRootNote { get; set; } = 60;
    public int FileTargetNote { get; set; } = 60;
    public float FilePitchCents { get; set; }
    public bool FileTapeMode { get; set; }
    public string ChannelMode { get; set; } = "Auto";
    public int ChannelPair { get; set; }
    public int MonoChannel { get; set; }
    public bool IncludeLfe { get; set; }
    public float ToneFrequency { get; set; } = 1000f;
    public string ToneWaveform { get; set; } = "Sine";
    public float ToneLevelDb { get; set; } = -18f;
    public bool IsMetronome { get; set; }
    public float MetronomeBpm { get; set; } = 120f;
    public int MetronomeBeatsPerBar { get; set; } = 4;
    public float SynthFrequency { get; set; } = 110f;
    public string SynthWaveform { get; set; } = "Saw";
    public float SynthLevelDb { get; set; } = -18f;
    public float SynthHarmonics { get; set; } = 0.3f;
    public float SynthDetuneCents { get; set; } = 6f;
    public float SynthNoise { get; set; } = 0.05f;
    public float SynthCutoffHz { get; set; } = 2200f;
    public float SynthResonance { get; set; } = 0.2f;
    public float SynthMovement { get; set; } = 0.15f;
    public float SynthLfoRateHz { get; set; } = 0.7f;
    public float SynthStereoWidth { get; set; } = 0.4f;
    public string? TtsText { get; set; }
    public string? TtsSourceNodeId { get; set; }
    public int TtsSourceModifierIndex { get; set; } = -1;
    public string? TtsModel { get; set; }
    public float TtsSpeed { get; set; } = 1f;
    public int TtsVoice { get; set; }
    public string? TtsLanguage { get; set; } = "auto";
    public string? TtsReferencePath { get; set; }
    public string? TtsReferenceName { get; set; }
    public int NetworkPort { get; set; } = NetworkPcm.DefaultPort;
    public bool IsCombinedNetwork { get; set; }
    public string? NetworkHost { get; set; }
    public int ChatPort { get; set; } = NetworkPcm.DefaultChatPort;
    public double X { get; set; }
    public double Y { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public float Volume { get; set; } = 1.0f;
    public bool Muted { get; set; }
}

public sealed class PresetOutput
{
    public string Id { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string Title { get; set; } = "";
    public string ControlId { get; set; } = "";
    public bool IsVirtual { get; set; }
    public string? MicHint { get; set; }
    public bool IsFile { get; set; }
    public bool IsNetwork { get; set; }
    public bool IsCombinedNetwork { get; set; }
    public string? NetworkHost { get; set; }
    public int NetworkPort { get; set; } = NetworkPcm.DefaultPort;
    public string? FilePath { get; set; }
    public string? FileFormat { get; set; }
    public string RecordingMode { get; set; } = "Off";
    public bool AutoSave { get; set; }
    public bool SaveToSamples { get; set; }
    public double RecorderSilenceStopSeconds { get; set; }
    public double RecorderStartThresholdDb { get; set; } = -40;
    public string? Color { get; set; }
    public string? GroupId { get; set; }
    public bool Solo { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public float Volume { get; set; } = 1.0f;
    public bool Muted { get; set; }
}

/// <summary>Route by index into Sources/Outputs lists.</summary>
public sealed class PresetRoute
{
    public int SourceIndex { get; set; }
    public int OutputIndex { get; set; }
    public float Gain { get; set; } = 1.0f;
    public float Pan { get; set; }
    public float DelayMs { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Solo { get; set; }
    public bool BusB { get; set; }
    public bool Inverted { get; set; }
    public bool Native { get; set; }
    public bool? NativePreference { get; set; }
}

/// <summary>A free-form text note placed on the canvas.</summary>
public sealed class PresetTextNote
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "Text note";
    public string ControlId { get; set; } = "";
    public string Content { get; set; } = "";
    public string? FileName { get; set; }
    public string? Color { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
}

public sealed class PresetModifier
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "Modifier";
    public string ControlId { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool Parallel { get; set; }
    public float Send { get; set; } = 0.5f;
    public bool IsMixer { get; set; }
    public float MixerWidth { get; set; } = 1f;
    public bool MixerAutoGain { get; set; }
    public float MixerCrossfade { get; set; }
    public string? TranscriberModel { get; set; }
    public string? Color { get; set; }
    public string? TranslatorTarget { get; set; }
    public string? TranslatorModel { get; set; }
    public string? TranslatorTextSourceId { get; set; }
    public bool Vst3MidiEnabled { get; set; }
    public bool Vst3MidiConfigured { get; set; }
    public int Vst3MidiChannel { get; set; } = -1;
    public bool Vst3TransportEnabled { get; set; } = true;
    public double X { get; set; }
    public double Y { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public List<PresetProcessor> Processors { get; set; } = new();
}

/// <summary>Per-input settings for a mixer modifier.</summary>
public sealed class PresetMixerInput
{
    public int ModifierIndex { get; set; }
    public int SourceIndex { get; set; } = -1;
    public int InputModifierIndex { get; set; } = -1;
    public float Gain { get; set; } = 1f;
    public float Pan { get; set; }
    public float DelayMs { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Solo { get; set; }
    public bool BusB { get; set; }
    public bool Inverted { get; set; }
}

/// <summary>A named background frame used to group canvas nodes.</summary>
public sealed class PresetFrame
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "Group";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

/// <summary>One effect in a modifier's chain.</summary>
public sealed class PresetProcessor
{
    public string TypeId { get; set; } = "";
    public Dictionary<string, float> Parameters { get; set; } = new();

    /// <summary>For a VST3 processor: the bundle/class identifier it was loaded from.</summary>
    public string? PluginPath { get; set; }

    /// <summary>For a VST3 processor: the base64 component state chunk.</summary>
    public string? PluginState { get; set; }

    /// <summary>For a VST3 processor: load and render it as an instrument.</summary>
    public bool Vst3Instrument { get; set; }

    /// <summary>For a convolution reverb: the impulse response file path.</summary>
    public string? IrPath { get; set; }

    /// <summary>For noise suppression: the recorded noise-floor file path.</summary>
    public string? NoiseProfilePath { get; set; }

    /// <summary>For a parallel send chain: the wet amount.</summary>
    public float Send { get; set; } = 0.5f;

    /// <summary>For a saved chain: the effects it contains, in order.</summary>
    public List<PresetProcessor>? Elements { get; set; }

    /// <summary>For a saved chain: its name.</summary>
    public string? Name { get; set; }
}

public sealed class PresetSourceModifierLink
{
    public int SourceIndex { get; set; }
    public int ModifierIndex { get; set; }
}

public sealed class PresetSidechainLink
{
    public int SourceIndex { get; set; }
    public int? SourceModifierIndex { get; set; }
    public int ModifierIndex { get; set; }
    public float Gain { get; set; } = 1f;
    public bool Inverted { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class PresetBargeKeyLink
{
    public int ModifierIndex { get; set; }
    public int SourceIndex { get; set; }
}

public sealed class PresetModifierOutputLink
{
    public int ModifierIndex { get; set; }
    public int OutputIndex { get; set; }
    public float Gain { get; set; } = 1.0f;
    public bool Enabled { get; set; } = true;
}

public sealed class PresetMidiBinding
{
    public string Target { get; set; } = "parameter";
    public int ModifierIndex { get; set; }
    public int ProcessorIndex { get; set; }
    public int ParameterIndex { get; set; }
    public int SourceIndex { get; set; } = -1;
    public int OutputIndex { get; set; } = -1;
    public int Channel { get; set; }
    public string Kind { get; set; } = "cc";
    public int Number { get; set; }
    public float Min { get; set; }
    public float Max { get; set; } = 1f;
}

public sealed class PresetModifierLink
{
    public int FromModifierIndex { get; set; }
    public int ToModifierIndex { get; set; }
}

/// <summary>
/// Converts live effects to and from their preset representation. Shared by the
/// UI and the preset round-trip test so both exercise the same code.
/// </summary>
public static class PresetSerializer
{
    /// <summary>Captures an effect and its current parameter values.</summary>
    public static PresetProcessor SerializeProcessor(IAudioProcessor processor)
    {
        if (processor is IVst3Processor vst)
        {
            var vstEntry = new PresetProcessor
            {
                TypeId = Vst3Processor.Id,
                Name = vst.DisplayName,
                PluginPath = vst.Identifier,
                PluginState = vst.CaptureStateBase64(),
                Vst3Instrument = vst.IsInstrument,
            };
            AddFiniteParameters(vstEntry.Parameters, vst.Parameters);
            return vstEntry;
        }

        if (processor is ChainProcessor chain)
        {
            return new PresetProcessor
            {
                TypeId = chain.TypeId,
                Name = chain.DisplayName,
                Elements = chain.Processors.Select(SerializeProcessor).ToList(),
            };
        }

        if (processor is IImpulseResponseProcessor impulseResponse)
        {
            var irEntry = new PresetProcessor
            {
                TypeId = processor.TypeId,
                IrPath = impulseResponse.ImpulseResponsePath,
            };
            if (processor is IParameterizedProcessor irParameters)
            {
                AddFiniteParameters(irEntry.Parameters, irParameters.Parameters);
            }

            return irEntry;
        }

        if (processor is ParallelChainProcessor parallel)
        {
            return new PresetProcessor
            {
                TypeId = parallel.TypeId,
                Name = parallel.DisplayName,
                Send = parallel.Send,
                Elements = parallel.Processors.Select(SerializeProcessor).ToList(),
            };
        }

        var entry = new PresetProcessor { TypeId = processor.TypeId };
        if (processor is IParameterizedProcessor parameterized)
        {
            AddFiniteParameters(entry.Parameters, parameterized.Parameters);
        }

        if (processor is INoiseProfileProcessor noiseProfile)
        {
            entry.NoiseProfilePath = noiseProfile.NoiseProfilePath;
        }

        return entry;
    }

    /// <summary>
    /// Skips non-finite values so a broken VST3/parameter cannot make the whole
    /// session or preset fail to serialize.
    /// </summary>
    private static void AddFiniteParameters(
        Dictionary<string, float> target,
        IReadOnlyList<AudioParameter> parameters)
    {
        foreach (var parameter in parameters)
        {
            float value = parameter.Get();
            if (float.IsFinite(value))
            {
                target[parameter.Name] = value;
            }
        }
    }

    /// <summary>
    /// Recreates an effect and applies its saved parameters. Returns null when
    /// the type is no longer registered (e.g. a preset from a newer build).
    /// </summary>
    public static IAudioProcessor? CreateProcessor(PresetProcessor entry)
    {
        if (entry.TypeId == Vst3Processor.Id)
        {
            if (string.IsNullOrWhiteSpace(entry.PluginPath))
            {
                return null;
            }

            if (!Vst3ProcessorFactory.IsTrustedIdentifier(entry.PluginPath))
            {
                AppLog.Warning($"Skipped VST3 '{entry.PluginPath}': not in a standard VST3 folder.");
                return null;
            }

            var processor = Vst3ProcessorFactory.Create(
                entry.PluginPath,
                entry.PluginState,
                entry.Parameters,
                allowInstrument: entry.Vst3Instrument);
            if (entry.Vst3Instrument && processor is IVst3Processor vst)
            {
                // Preserve the "use as instrument" override for plugins whose
                // metadata reports an audio effect (legacy OB-Xd builds).
                vst.SetInstrumentOverride(true);
            }

            return processor;
        }

        if (entry.TypeId == "chain")
        {
            var chain = new ChainProcessor(entry.Name ?? "Chain");
            if (entry.Elements != null)
            {
                foreach (var inner in entry.Elements)
                {
                    var processor = CreateProcessor(inner);
                    if (processor != null && processor is not ITapProcessor && processor is not IVst3Processor)
                    {
                        chain.Add(processor);
                    }
                }
            }

            return chain;
        }

        if (entry.TypeId == ParallelChainProcessor.Id)
        {
            var processors = new List<IAudioProcessor>();
            if (entry.Elements != null)
            {
                foreach (var inner in entry.Elements)
                {
                    var processor = CreateProcessor(inner);
                    if (processor != null && processor is not ITapProcessor && processor is not IVst3Processor)
                    {
                        processors.Add(processor);
                    }
                }
            }

            float send = float.IsFinite(entry.Send) ? Math.Clamp(entry.Send, 0f, 1f) : 0.5f;
            return new ParallelChainProcessor(processors.ToArray(), send);
        }

        var created = AudioProcessorCatalog.Create(entry.TypeId);
        if (created is IImpulseResponseProcessor impulseResponse &&
            !string.IsNullOrWhiteSpace(entry.IrPath) &&
            TrustedPath.IsLocalFile(entry.IrPath))
        {
            try
            {
                impulseResponse.LoadImpulseResponse(entry.IrPath);
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Could not restore impulse response '{entry.IrPath}': {ex.Message}");
            }
        }

        if (created is INoiseProfileProcessor noiseProfile &&
            !string.IsNullOrWhiteSpace(entry.NoiseProfilePath) &&
            TrustedPath.IsLocalFile(entry.NoiseProfilePath))
        {
            try
            {
                noiseProfile.LoadNoiseProfile(entry.NoiseProfilePath);
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Could not restore noise floor '{entry.NoiseProfilePath}': {ex.Message}");
            }
        }

        if (created is IParameterizedProcessor parameterized)
        {
            foreach (var (name, value) in entry.Parameters)
            {
                var parameter = parameterized.Parameters.FirstOrDefault(p => p.Name == name);
                if (parameter == null || !float.IsFinite(value))
                {
                    continue;
                }

                float clamped = parameter.IsToggle
                    ? Math.Clamp(value, 0f, 1f)
                    : Math.Clamp(value, parameter.Min, parameter.Max);
                parameter.Set(parameter.IsInteger ? MathF.Round(clamped) : clamped);
            }
        }

        return created;
    }
}
