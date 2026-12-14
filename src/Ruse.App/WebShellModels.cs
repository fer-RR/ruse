using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ruse.App;

/// <summary>JSON contracts for the WebView2 shell. No WPF or NAudio types cross this boundary.</summary>
internal sealed class CatalogItemDto
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Details { get; set; } = "";
    public uint? ProcessId { get; set; }
    public string? ProcessName { get; set; }
    public bool Active { get; set; }
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public string? Direction { get; set; }
    public string? Provider { get; set; }
    public bool Virtual { get; set; }
    public bool IsVst3Instrument { get; set; }
    public bool IsDefault { get; set; }
    public string? Badge { get; set; }
    public string? MicHint { get; set; }
    public string? IconDataUrl { get; set; }
    public string? FilePath { get; set; }
    public List<ParameterDto> Parameters { get; set; } = new();
    public List<ChainElementDto> Elements { get; set; } = new();
}

internal sealed class ChainElementDto
{
    public string TypeId { get; set; } = "";
    public Dictionary<string, float> Parameters { get; set; } = new();
}

internal sealed class ChainSaveDto
{
    public string Name { get; set; } = "";
    public string? PreviousName { get; set; }
    public string? NodeId { get; set; }
    public List<ChainElementDto> Elements { get; set; } = new();
}

internal sealed class CatalogDto
{
    public List<CatalogItemDto> Apps { get; set; } = new();
    public List<CatalogItemDto> Outputs { get; set; } = new();
    public List<CatalogItemDto> Inputs { get; set; } = new();
    public List<CatalogItemDto> Virtuals { get; set; } = new();
    public List<CatalogItemDto> Effects { get; set; } = new();
    public List<CatalogItemDto> Chains { get; set; } = new();
    public List<CatalogItemDto> Vst3Plugins { get; set; } = new();
    public List<CatalogItemDto> FrameTemplates { get; set; } = new();
    public List<CatalogItemDto> Samples { get; set; } = new();
    public string SampleDirectory { get; set; } = "";
    public string DefaultOutputId { get; set; } = "";
    public string DefaultOutputName { get; set; } = "";
    public bool PerAppCaptureAvailable { get; set; } = true;
    public string PerAppCaptureMessage { get; set; } = "";
}

internal sealed class ParameterDto
{
    public int ProcessorIndex { get; set; }
    public int ParameterIndex { get; set; }
    public string Name { get; set; } = "";
    public float Min { get; set; }
    public float Max { get; set; }
    public float Value { get; set; }
    public string Unit { get; set; } = "";
    public bool Logarithmic { get; set; }
    public bool IsToggle { get; set; }
    public bool IsInteger { get; set; }
    public bool IsChoice { get; set; }
    public string[] Options { get; set; } = Array.Empty<string>();
    public string? MidiBinding { get; set; }
    public bool MidiLearning { get; set; }
}

internal sealed class NodeDto
{
    public string Id { get; set; } = "";
    public string ControlId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Flavor { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Accent { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public float Volume { get; set; } = 1;
    public float GroupGain { get; set; } = 1;
    public bool GroupMuted { get; set; }
    public bool GroupSolo { get; set; }
    public bool Muted { get; set; }
    public bool Solo { get; set; }
    public string? Color { get; set; }
    public string? GroupId { get; set; }
    public string? GroupKey { get; set; }
    public bool SupportsSidechain { get; set; }
    public string? MicHint { get; set; }
    public string? DeviceId { get; set; }
    public uint? ProcessId { get; set; }
    public string? ProcessName { get; set; }
    public int SampleRate { get; set; } = 48000;
    public int BitsPerSample { get; set; } = 32;
    public int Channels { get; set; } = 2;
    public string ChannelLayout { get; set; } = "Stereo";
    public string ChannelMode { get; set; } = "Auto";
    public string EffectiveChannelMode { get; set; } = "Auto";
    public int ChannelPair { get; set; }
    public int MonoChannel { get; set; }
    public bool IncludeLfe { get; set; }
    public bool HasChannelChoice { get; set; }
    public bool HasSurroundLayout { get; set; }
    public bool HasLfe { get; set; }
    public List<ParameterDto> Parameters { get; set; } = new();
    public bool Enabled { get; set; } = true;
    public bool Faulted { get; set; }
    public long FaultCount { get; set; }
    public bool IsParallel { get; set; }
    public float Send { get; set; } = 0.5f;
    public bool IsMixer { get; set; }
    public float MixerWidth { get; set; } = 1f;
    public bool MixerAutoGain { get; set; }
    public float MixerCrossfade { get; set; }
    public List<MixerInputDto> MixerInputs { get; set; } = new();
    public bool IsRecorder { get; set; }
    public string RecordingPath { get; set; } = "";
    public string RecordingFormat { get; set; } = "Wav24";
    public int RecorderSampleRate { get; set; } = 48000;
    public string RecorderMode { get; set; } = "Off";
    public bool RecorderAutoSave { get; set; }
    public bool RecorderSaveToSamples { get; set; }
    public double RecorderSilenceStopSeconds { get; set; }
    public double RecorderStartThresholdDb { get; set; } = -40;
    public bool IsSpectrum { get; set; }
    public bool IsSpectrogram { get; set; }
    public bool IsWaveform { get; set; }
    public bool IsGraphicEq { get; set; }
    public bool IsParametricEq { get; set; }
    public bool IsHearingProfile { get; set; }
    public List<string> EqBandTypes { get; set; } = new();
    public bool IsConvolutionReverb { get; set; }
    public string? IrPath { get; set; }
    public string? IrName { get; set; }
    public string? IrError { get; set; }
    public bool IsNoiseSuppression { get; set; }
    public bool IsDeepFilterNet { get; set; }
    public bool DeepFilterNetInstalled { get; set; }
    public string? NoiseProfilePath { get; set; }
    public string? NoiseProfileName { get; set; }
    public string? NoiseProfileError { get; set; }
    public bool IsFilePlayer { get; set; }
    public bool CanFreezeEffects { get; set; }
    public string? FilePath { get; set; }
    public string? FileOutputId { get; set; }
    public bool FileLoop { get; set; }
    public float FileSpeed { get; set; } = 1f;
    public int FileRootNote { get; set; } = 60;
    public int FileTargetNote { get; set; } = 60;
    public float FilePitchCents { get; set; }
    public bool FileTapeMode { get; set; }
    public bool StemModelInstalled { get; set; }
    public string? StemModelName { get; set; }
    public int StemCount { get; set; } = 4;
    public bool StemKaraoke { get; set; }
    public string? StemPhase { get; set; }
    public int StemProgress { get; set; }
    public string? StemError { get; set; }
    public bool IsMetronome { get; set; }
    public float MetronomeBpm { get; set; } = 120f;
    public int MetronomeBeatsPerBar { get; set; } = 4;
    public bool IsToneGenerator { get; set; }
    public bool IsSynthGenerator { get; set; }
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
    public bool IsNoteDetector { get; set; }
    public bool IsNetworkInput { get; set; }
    public bool IsNetworkOutput { get; set; }
    public string? NetworkHost { get; set; }
    public int NetworkPort { get; set; }
    public string? NetworkLocalIp { get; set; }
    public string? NetworkError { get; set; }
    public double NetworkBufferedMs { get; set; }
    public int ChatPort { get; set; } = ChatService.DefaultPort;
    public float ToneFrequency { get; set; } = 1000f;
    public bool IsTts { get; set; }
    public string? TtsText { get; set; }
    public int TtsSpokenLength { get; set; }
    public string? TtsSourceNodeId { get; set; }
    public string? TtsModel { get; set; }
    public float TtsSpeed { get; set; } = 1f;
    public int TtsVoice { get; set; }
    public string? TtsLanguage { get; set; } = "auto";
    public string? TtsReferencePath { get; set; }
    public string? TtsReferenceName { get; set; }
    public List<string> TtsLanguages { get; set; } = new();
    public List<string> TtsVoices { get; set; } = new();
    public bool TtsCanClone { get; set; }
    public bool TtsUsesGpu { get; set; }
    public string? TtsStatus { get; set; }
    public bool TtsModelInstalled { get; set; }
    public List<TtsTextSourceDto> TtsSources { get; set; } = new();
    public string ToneWaveform { get; set; } = "Sine";
    public float ToneLevelDb { get; set; } = -18f;
    public bool FilePaused { get; set; }
    public double FilePositionSeconds { get; set; }
    public double FileDurationSeconds { get; set; }
    public bool IsDbMeter { get; set; }
    public bool IsLoudness { get; set; }
    public bool IsTranscriber { get; set; }
    public string? TranscriberModel { get; set; }
    public bool IsTranslator { get; set; }
    public string? TranslatorTarget { get; set; }
    public string? TranslatorModel { get; set; }
    public string? TranslatorProvider { get; set; }
    public string? TranslatorTextSourceId { get; set; }
    public List<TtsTextSourceDto> TranslatorTextSources { get; set; } = new();
    public bool IsVst3 { get; set; }
    public bool IsVst3Instrument { get; set; }
    public bool Vst3TakeRecording { get; set; }
    public bool Vst3MidiRecording { get; set; }
    public string? Vst3Identifier { get; set; }
    public string? Vst3Status { get; set; }
    public string? Vst3Vendor { get; set; }
    public string? Vst3Version { get; set; }
    public string? Vst3Error { get; set; }
    public bool Vst3HasEditor { get; set; }
    public bool Vst3EditorOpen { get; set; }
    public int Vst3LatencyMs { get; set; }
    public bool Vst3MidiEnabled { get; set; }
    public int Vst3MidiChannel { get; set; } = -1;
    public bool Vst3TransportEnabled { get; set; } = true;
    public string? MidiGainBinding { get; set; }
    public string? MidiMuteBinding { get; set; }
    public bool MidiGainLearning { get; set; }
    public bool MidiMuteLearning { get; set; }
    public string? ChainName { get; set; }
    public List<string> ChainElements { get; set; } = new();
    public bool DuplicateRisk { get; set; }
    public string? DuplicateWarning { get; set; }
    public string? WarningSeverity { get; set; }
    public bool Invalid { get; set; }
    public string? InvalidReason { get; set; }
    public bool IsTextNote { get; set; }
    public string TextContent { get; set; } = "";
    public string? TextFileName { get; set; }
}

internal sealed class MixerStateDto
{
    public string Id { get; set; } = "";
    public int GraphVersion { get; set; }
    public float Width { get; set; } = 1f;
    public bool AutoGain { get; set; }
    public float Crossfade { get; set; }
}

internal sealed class MixerInputStateDto
{
    public string MixerId { get; set; } = "";
    public int GraphVersion { get; set; }
    public MixerInputDto Input { get; set; } = new();
}

internal sealed class MixerInputDto
{
    public string LinkId { get; set; } = "";
    public string Title { get; set; } = "";
    public float Gain { get; set; } = 1f;
    public float Pan { get; set; }
    public float DelayMs { get; set; }
    public bool Muted { get; set; }
    public bool Solo { get; set; }
    public bool BusB { get; set; }
    public bool Inverted { get; set; }
}

internal sealed class SourceStateDto
{
    public string Id { get; set; } = "";
    public float? ToneFrequency { get; set; }
    public string? ToneWaveform { get; set; }
    public float? ToneLevelDb { get; set; }
    public float? MetronomeBpm { get; set; }
    public int? MetronomeBeatsPerBar { get; set; }
    public float? SynthFrequency { get; set; }
    public string? SynthWaveform { get; set; }
    public float? SynthLevelDb { get; set; }
    public float? SynthHarmonics { get; set; }
    public float? SynthDetuneCents { get; set; }
    public float? SynthNoise { get; set; }
    public float? SynthCutoffHz { get; set; }
    public float? SynthResonance { get; set; }
    public float? SynthMovement { get; set; }
    public float? SynthLfoRateHz { get; set; }
    public float? SynthStereoWidth { get; set; }
}

internal sealed class LinkDto
{
    public string Id { get; set; } = "";
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string Kind { get; set; } = "";
    public float Gain { get; set; } = 1;
    public float Pan { get; set; }
    public float DelayMs { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Solo { get; set; }
    public bool BusB { get; set; }
    public bool Inverted { get; set; }
    public bool Native { get; set; }
    public bool NativeFallback { get; set; }
    public int NativeRate { get; set; }
    public string? NativeBlockedReason { get; set; }
}

/// <summary>Lightweight update for one node's live state; never triggers a full graph rebuild.</summary>
internal sealed class NodeStateDto
{
    public string Id { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? Volume { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Muted { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Solo { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? GroupGain { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GroupMuted { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GroupSolo { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Enabled { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? Send { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Parallel { get; set; }

    public string Color { get; set; } = "";
    public string Accent { get; set; } = "";
}

/// <summary>Lightweight update for one cable's gain or enabled state.</summary>
internal sealed class LinkStateDto
{
    public string Id { get; set; } = "";
    public float Gain { get; set; } = 1;
    public float Pan { get; set; }
    public float DelayMs { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Solo { get; set; }
    public bool BusB { get; set; }
    public bool Inverted { get; set; }
    public bool Native { get; set; }
    public bool NativeFallback { get; set; }
    public int NativeRate { get; set; }
    public string? NativeBlockedReason { get; set; }
}

internal sealed class FrameDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

internal sealed class FramesPayload
{
    public List<FrameDto> Frames { get; set; } = new();
}

internal sealed class FrameRefPayload
{
    public string Id { get; set; } = "";
}

internal sealed class TemplateInsertPayload
{
    public string Id { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
}

internal sealed class GraphDto
{
    public int Version { get; set; }
    public List<NodeDto> Nodes { get; set; } = new();
    public List<LinkDto> Links { get; set; } = new();
    public List<FrameDto> Frames { get; set; } = new();
    public List<GraphWarningDto> Warnings { get; set; } = new();
    public bool Running { get; set; }
}

internal sealed class ScoreNoteDto
{
    public double StartMs { get; set; }
    public double EndMs { get; set; }
    public int Midi { get; set; }
}

internal sealed class ScoreNotesDto
{
    public string NodeId { get; set; } = "";
    public List<ScoreNoteDto> Notes { get; set; } = new();
}

internal sealed class ScoreStateDto
{
    public string NodeId { get; set; } = "";
    public string Status { get; set; } = "idle";
    public double Progress { get; set; }
    public string? Error { get; set; }
    public double Total { get; set; }
    public double Best { get; set; }
    public double PitchScore { get; set; }
    public double RhythmScore { get; set; }
    public double ExpressionScore { get; set; }
    public int NotesHit { get; set; }
    public int NotesTotal { get; set; }
    public int Combo { get; set; }
    public bool PitchValid { get; set; }
    public float PitchMidi { get; set; }
    public float PitchCents { get; set; }
    public float PitchHz { get; set; }
    public float PitchConfidence { get; set; }
    public double PositionSeconds { get; set; }
    public double DurationSeconds { get; set; }
    public double CurrentNoteStartMs { get; set; }
    public double CurrentNoteEndMs { get; set; }
    public int CurrentNoteMidi { get; set; }
    public double LatencyMs { get; set; }
    public double ToleranceSemitones { get; set; }
    public string MicDeviceId { get; set; } = "";
    public string MicName { get; set; } = "";
}

internal sealed class GraphWarningDto
{
    public string SourceId { get; set; } = "";
    public string OutputId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string Message { get; set; } = "";
    public string Severity { get; set; } = "warning";
}

internal sealed class FirstRouteDto
{
    public string SourceId { get; set; } = "";
    public string SourceTitle { get; set; } = "";
    public string OutputTitle { get; set; } = "";
    public string? Warning { get; set; }
    public string? Severity { get; set; }
}

internal sealed class NodeTelemetryDto
{
    public float Level { get; set; }
    public float LevelLeft { get; set; }
    public float LevelRight { get; set; }
    public float MeterDbLeft { get; set; } = -60f;
    public float MeterDbRight { get; set; } = -60f;
    public bool Clipping { get; set; }
    public bool ClipGuardActive { get; set; }
    public bool FilePlaying { get; set; }
    public bool FilePaused { get; set; }
    public double FilePositionSeconds { get; set; }
    public double FileDurationSeconds { get; set; }
    public string? RecordingStatus { get; set; }
    public double? RecordingSeconds { get; set; }
    public string? RecordingError { get; set; }
    public float[]? Spectrum { get; set; }
    public float? SpectrumPeakHz { get; set; }
    public byte[]? Spectrogram { get; set; }
    public float? SpectrogramPeakHz { get; set; }
    public int? SpectrogramBands { get; set; }
    public int? SpectrogramColumns { get; set; }
    public int? SpectrogramNewColumns { get; set; }
    public long? SpectrogramTotalColumns { get; set; }
    public bool? SpectrogramFull { get; set; }
    public double? SpectrogramWindowSeconds { get; set; }
    public float[]? Waveform { get; set; }
    public float? WaveformPeak { get; set; }
    public float? Db { get; set; }
    public float? PeakDb { get; set; }
    public float? DbLeft { get; set; }
    public float? DbRight { get; set; }
    public float? PeakDbLeft { get; set; }
    public float? PeakDbRight { get; set; }
    public bool? DbMeterVertical { get; set; }
    public float? LoudnessIntegrated { get; set; }
    public float? LoudnessShortTerm { get; set; }
    public float? LoudnessRange { get; set; }
    public float? LoudnessTruePeak { get; set; }
    public string? TranscriptionStatus { get; set; }
    public string? Transcript { get; set; }
    public string? PartialTranscript { get; set; }
    public string? TranslatedTranscript { get; set; }
    public string? TranslatedPartial { get; set; }
    public string? DetectedLanguage { get; set; }
    public string? TranscriptionError { get; set; }
    public float TranscriptionLevel { get; set; }
    public bool TranscriptionHasAudio { get; set; }
    public double? TranscriptionElapsed { get; set; }
    public bool? UsesGpu { get; set; }
    public string? NoteName { get; set; }
    public int? NoteMidi { get; set; }
    public float? NoteCents { get; set; }
    public float? NoteHz { get; set; }
    public float? NoteConfidence { get; set; }
    public bool NoteActive { get; set; }
    public double? InputLatencyMs { get; set; }
    public double? InputCaptureLatencyMs { get; set; }
    public double? InputBufferLatencyMs { get; set; }
    public double? OutputLatencyMs { get; set; }
    public int? InputSampleRate { get; set; }
    public bool? InputResampling { get; set; }
    public double? InputResamplerLatencyMs { get; set; }
    public int? OutputSampleRate { get; set; }
    public bool? OutputResampling { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NetworkPackets { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NetworkLostPackets { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NetworkUnderruns { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NetworkStreamResets { get; set; }

    public void Reset()
    {
        Level = 0;
        LevelLeft = 0;
        LevelRight = 0;
        MeterDbLeft = -60f;
        MeterDbRight = -60f;
        Clipping = false;
        ClipGuardActive = false;
        FilePlaying = false;
        FilePaused = false;
        FilePositionSeconds = 0;
        FileDurationSeconds = 0;
        RecordingStatus = null;
        RecordingSeconds = null;
        RecordingError = null;
        Spectrum = null;
        SpectrumPeakHz = null;
        Spectrogram = null;
        SpectrogramPeakHz = null;
        SpectrogramBands = null;
        SpectrogramColumns = null;
        SpectrogramNewColumns = null;
        SpectrogramTotalColumns = null;
        SpectrogramFull = null;
        SpectrogramWindowSeconds = null;
        Waveform = null;
        WaveformPeak = null;
        Db = null;
        PeakDb = null;
        DbLeft = null;
        DbRight = null;
        PeakDbLeft = null;
        PeakDbRight = null;
        DbMeterVertical = null;
        LoudnessIntegrated = null;
        LoudnessShortTerm = null;
        LoudnessRange = null;
        LoudnessTruePeak = null;
        TranscriptionStatus = null;
        Transcript = null;
        PartialTranscript = null;
        TranslatedTranscript = null;
        TranslatedPartial = null;
        DetectedLanguage = null;
        TranscriptionError = null;
        TranscriptionLevel = 0;
        TranscriptionHasAudio = false;
        TranscriptionElapsed = null;
        UsesGpu = null;
        NoteName = null;
        NoteMidi = null;
        NoteCents = null;
        NoteHz = null;
        NoteConfidence = null;
        NoteActive = false;
        InputLatencyMs = null;
        InputCaptureLatencyMs = null;
        InputBufferLatencyMs = null;
        OutputLatencyMs = null;
        InputSampleRate = null;
        InputResampling = null;
        InputResamplerLatencyMs = null;
        OutputSampleRate = null;
        OutputResampling = null;
        NetworkPackets = null;
        NetworkLostPackets = null;
        NetworkUnderruns = null;
        NetworkStreamResets = null;
    }
}

internal sealed class TelemetryDto
{
    public Dictionary<string, NodeTelemetryDto> Meters { get; set; } = new();
    public bool Running { get; set; }
    public bool Clipping { get; set; }
    public float MasterGain { get; set; }
    public bool MasterMuted { get; set; }
    public bool MicMuted { get; set; }
    public DiagnosticsDto? Diagnostics { get; set; }
}

internal sealed class DiagnosticsDto
{
    public double CpuPercent { get; set; }
    public double CpuShare { get; set; }
    public double? GpuPercent { get; set; }
    public int RenderTier { get; set; }
    public double WorkingSetMb { get; set; }
    public double ManagedMb { get; set; }
    public int Threads { get; set; }
    public double ProcessUptimeSeconds { get; set; }
    public int NodeCount { get; set; }
    public int LinkCount { get; set; }
    public int SourceCount { get; set; }
    public int SourcesRunning { get; set; }
    public double WorstBacklogMs { get; set; }
    public double SourceFillRateMsPerSec { get; set; }
    public double OutputRingFillPercent { get; set; }
    public double UnderrunsPerMinute { get; set; }
    public double SkippedFramesPerMinute { get; set; }
    public double LatencyMeanMs { get; set; }
    public double LatencyStdDevMs { get; set; }
    public double EstimatedDriftPpm { get; set; }
    public long SkippedFrames { get; set; }
    public long OverflowedFrames { get; set; }
    public int OutputCount { get; set; }
    public int OutputsRunning { get; set; }
    public double WorstLatencyMs { get; set; }
    public double InputLatencyMs { get; set; }
    public double RoundTripLatencyMs { get; set; }
    public double EngineBlockMs { get; set; } = 5;
    public double CaptureBufferMs { get; set; }
    public double OutputTargetMs { get; set; }
    public bool OutputDirect { get; set; }
    public double OutputBufferedMs { get; set; }
    public double EndpointLatencyMs { get; set; }
    public double EngineQueueMs { get; set; }
    public double ElasticCushionMs { get; set; }
    public int ElasticGrowths { get; set; }
    public double GraphRenderMs { get; set; }
    public double AdaptiveTargetMs { get; set; }
    public long DirectTrimEvents { get; set; }
    public long DirectTrimmedFrames { get; set; }
    public string OutputMode { get; set; } = "—";
    public int AsioBufferFrames { get; set; }
    public double AsioBufferMs { get; set; }
    public double ChainLatencyMs { get; set; }
    public long ShortReadFrames { get; set; }
    public long OutputUnderruns { get; set; }
    public long EndpointStarvedFrames { get; set; }
    public long EndpointStarvedReads { get; set; }
    public long EndpointDroppedFrames { get; set; }
    public long TapDroppedFrames { get; set; }
    public long NativeSkippedFrames { get; set; }
    public long RenderAllocatedBytes { get; set; }
    public long CaptureAllocatedBytes { get; set; }
    public bool LowLatency { get; set; }
    public double TelemetryMs { get; set; }
    public string AudioFormat { get; set; } = "48 kHz · stereo · float32";
    public bool GpuAvailable { get; set; }
    public string? GpuDeviceName { get; set; }
    public string? GpuStatusError { get; set; }
    public string? GpuFallbackReason { get; set; }
}

internal sealed class SettingsDto
{
    public bool AutoLoadSession { get; set; } = true;
    public bool FollowPlayingApps { get; set; }
    public bool RestoreAppRoutes { get; set; }
    public string TimelineBounceOutputId { get; set; } = "";
    public double TimelineBounceTailSeconds { get; set; } = 2.0;
    public string FollowOutputId { get; set; } = "";
    public string UiLanguage { get; set; } = "en";
    public string Theme { get; set; } = "dark";
    public double UiScale { get; set; } = 1.0;
    public string MotionMode { get; set; } = "system";
    public bool StartRoutingOnLaunch { get; set; }
    public bool FileAutoplay { get; set; } = true;
    public bool HighlightMutedNodes { get; set; } = true;
    public bool SignalGlow { get; set; } = true;
    public bool SnapToGrid { get; set; } = true;
    public bool HighlightCableOnHover { get; set; } = true;
    public bool CableAnimation { get; set; } = true;
    public bool CablePhysics { get; set; } = false;
    public bool CanvasShadows { get; set; } = true;
    public bool CableGlow { get; set; } = true;
    public bool ConnectorAnimation { get; set; } = true;
    public int MinimapMode { get; set; } = 2;
    public bool StartWithWindows { get; set; }
    public bool ShowWelcomeScreen { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool StartMinimized { get; set; }
    public bool MinimizeToTrayOnMinimize { get; set; }
    public bool ShowDiagnostics { get; set; }
    public bool ControlApiEnabled { get; set; }
    public int ControlApiPort { get; set; } = 47100;
    public string ControlApiUrl { get; set; } = "";
    public string ControlApiToken { get; set; } = "";
    public bool UpdateAutoCheck { get; set; }
    public int UpdateCheckIntervalDays { get; set; } = 1;
    public bool ClipGuard { get; set; } = true;
    public bool LowLatencyWasapi { get; set; } = true;
    public bool RawWasapiOutput { get; set; }
    public bool ExclusiveOutput { get; set; }
    public bool OutputDither { get; set; }
    public string GraphSampleRate { get; set; } = "auto";
    public bool PreferNativePassthrough { get; set; } = true;
    public bool AudioAutoMode { get; set; } = true;
    public bool LowLatencyMode { get; set; }
    public bool DirectMasterOutput { get; set; }
    public double AudioBlockSizeMs { get; set; } = 5.0;
    public string OutputBufferMode { get; set; } = "balanced";
    public int OutputBufferManualMs { get; set; } = 10;
    public string CaptureBufferMode { get; set; } = "auto";
    public int CaptureBufferMs { get; set; } = 20;
    public int ExclusiveSafetyMarginMs { get; set; } = 2;
    public int CrossfadeMs { get; set; } = 5;
    public string EngineCushionMode { get; set; } = "auto";
    public int EngineCushionManualMs { get; set; } = 10;
    public bool ElasticRing { get; set; }
    public bool UseGpu { get; set; }
    public bool IsolateVst3 { get; set; } = true;
    public bool MidiEnabled { get; set; }
    public string MidiInputDevice { get; set; } = "";
    public bool MidiOpen { get; set; }
    public string? MidiError { get; set; }
    public List<MidiInputDto> MidiInputs { get; set; } = new();
    public string MidiTransportInputDevice { get; set; } = "";
    public bool MidiTransportOpen { get; set; }
    public string? MidiTransportError { get; set; }
    public string MidiOutputDevice { get; set; } = "";
    public bool MidiOutputOpen { get; set; }
    public string? MidiOutputError { get; set; }
    public List<MidiInputDto> MidiOutputs { get; set; } = new();
    public List<MidiTransportActionDto> MidiTransportActions { get; set; } = new();
    public bool GpuAvailable { get; set; }
    public string? GpuDeviceName { get; set; }
    public string? GpuStatusError { get; set; }
    public string? GpuFallbackReason { get; set; }
    public string TranscriberModel { get; set; } = "";
    public List<TranscriberModelDto> TranscriberModels { get; set; } = new();
    public TranscriberDownloadDto? TranscriberDownload { get; set; }
    public string TranslatorModel { get; set; } = "";
    public string TranslatorTarget { get; set; } = "en";
    public string TranslationGlossary { get; set; } = "";
    public bool TranslationMemoryEnabled { get; set; } = true;
    public string TranslationProvider { get; set; } = "qwen";
    public string TtsModel { get; set; } = "";
    public float TtsSpeed { get; set; } = 1f;
    public List<TtsModelDto> TtsModels { get; set; } = new();
    public TtsDownloadDto? TtsDownload { get; set; }
    public string StemModel { get; set; } = "htdemucs";
    public List<StemModelDto> StemModels { get; set; } = new();
    public StemDownloadDto? StemDownload { get; set; }
    public string StemOutputDirectory { get; set; } = "";
    public string StemOutputFolder { get; set; } = "";
    public int StemSampleRate { get; set; } = 48000;
    public string StemOutputFormat { get; set; } = "wav";
    public bool StemKaraoke { get; set; }
    public bool StreamingAsrEnabled { get; set; }
    public string SpeechLatencyMode { get; set; } = "balanced";
    public bool VoskInstalled { get; set; }
    public string VoskSize { get; set; } = "";
    public TtsDownloadDto? VoskDownload { get; set; }
    public bool DeepFilterNetInstalled { get; set; }
    public string DeepFilterNetSize { get; set; } = "";
    public TtsDownloadDto? DeepFilterNetDownload { get; set; }
    public string InstalledTtsModelsSize { get; set; } = "";
    public int InstalledTtsModelsCount { get; set; }
    public List<TranslatorModelDto> TranslatorModels { get; set; } = new();
    public TranslatorDownloadDto? TranslatorDownload { get; set; }
    public string InstalledTranslatorModelsSize { get; set; } = "";
    public int InstalledTranslatorModelsCount { get; set; }
    public List<OpusModelDto> OpusModels { get; set; } = new();
    public string InstalledOpusModelsSize { get; set; } = "";
    public int InstalledOpusModelsCount { get; set; }
    public string InstalledModelsSize { get; set; } = "";
    public int InstalledModelsCount { get; set; }
    public string AppVersion { get; set; } = "";
    public string DotNetVersion { get; set; } = "";
    public string WebView2Version { get; set; } = "";
    public int RenderTier { get; set; }
    public string DataFolder { get; set; } = "";
    public string ModelsFolder { get; set; } = "";
    public string UserFolder { get; set; } = "";
    public bool StorageRestartRequired { get; set; }
    public string StorageWarning { get; set; } = "";
}

internal sealed class MidiInputDto
{
    public string Name { get; set; } = "";
}

internal sealed class MidiTransportActionDto
{
    public string Action { get; set; } = "";
    public string Binding { get; set; } = "";
    public bool Learning { get; set; }
}

internal sealed class TranscriberModelDto
{
    public string Id { get; set; } = "";
    public string Language { get; set; } = "";
    public string Name { get; set; } = "";
    public string Tier { get; set; } = "";
    public int SizeMb { get; set; }
    public int VramMb { get; set; }
    public bool Installed { get; set; }
    public string InstalledSize { get; set; } = "";
    public string? Note { get; set; }
}

internal sealed class TranscriberDownloadDto
{
    public string Id { get; set; } = "";
    public string Phase { get; set; } = "";
    public int Percent { get; set; }
    public string Message { get; set; } = "";
}

internal sealed class TranslatorModelDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Tier { get; set; } = "";
    public int SizeMb { get; set; }
    public int VramMb { get; set; }
    public bool Installed { get; set; }
    public string InstalledSize { get; set; } = "";
    public string License { get; set; } = "";
    public string? Note { get; set; }
}

internal sealed class OpusModelDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public int SizeMb { get; set; }
    public bool Installed { get; set; }
    public string InstalledSize { get; set; } = "";
    public string License { get; set; } = "";
    public string? Note { get; set; }
}

internal sealed class TranslatorDownloadDto
{
    public string Id { get; set; } = "";
    public string Phase { get; set; } = "";
    public int Percent { get; set; }
    public string Message { get; set; } = "";
}

internal sealed class TtsTextSourceDto
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "";
}

internal sealed class TtsModelDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Languages { get; set; } = "";
    public int SizeMb { get; set; }
    public bool Installed { get; set; }
    public string InstalledSize { get; set; } = "";
    public string License { get; set; } = "";
    public string? Note { get; set; }
}

internal sealed class TtsDownloadDto
{
    public string Id { get; set; } = "";
    public string Phase { get; set; } = "";
    public int Percent { get; set; }
    public string Message { get; set; } = "";
}

internal sealed class StemModelDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int StemCount { get; set; }
    public int SizeMb { get; set; }
    public bool Installed { get; set; }
    public string InstalledSize { get; set; } = "";
    public string License { get; set; } = "";
    public string Note { get; set; } = "";
}

internal sealed class StemDownloadDto
{
    public string Id { get; set; } = "";
    public string Phase { get; set; } = "";
    public int Percent { get; set; }
    public string Message { get; set; } = "";
}

internal sealed class StatusDto
{
    public string Text { get; set; } = "";
    public bool IsError { get; set; }
    public string? ActionLabel { get; set; }
    public string? Action { get; set; }
}

internal sealed class HistoryDto
{
    public bool CanUndo { get; set; }
    public bool CanRedo { get; set; }
    public string UndoLabel { get; set; } = "";
    public string RedoLabel { get; set; } = "";
}

internal sealed class MediaFolderDto
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Exists { get; set; }
}

internal sealed class MediaFileDto
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Extension { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime ModifiedUtc { get; set; }
}

internal sealed class MediaListDto
{
    public List<MediaFolderDto> Folders { get; set; } = new();
    public List<MediaFileDto> Files { get; set; } = new();
    public string? Error { get; set; }
}

internal sealed class ChatMessageDto
{
    public string Id { get; set; } = "";
    public string Sender { get; set; } = "";
    public string Text { get; set; } = "";
    public string SentAt { get; set; } = "";
    public bool Mine { get; set; }
}

internal sealed class ChatStateDto
{
    public bool Active { get; set; }
    public bool Hosting { get; set; }
    public bool Connected { get; set; }
    public string Mode { get; set; } = "";
    public string OwnerNodeId { get; set; } = "";
    public string LocalName { get; set; } = "";
    public string PeerName { get; set; } = "";
    public string PeerAddress { get; set; } = "";
    public string Passcode { get; set; } = "";
    public string HostAddress { get; set; } = "";
    public int Port { get; set; }
    public string? Error { get; set; }
    public List<ChatMessageDto> Messages { get; set; } = new();
}

internal sealed class BridgeMessage
{
    public string Type { get; set; } = "";
    public JsonElement Payload { get; set; }
}
