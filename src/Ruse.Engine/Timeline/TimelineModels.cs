using System.Text.Json.Serialization;

namespace Ruse.App.Audio;

public sealed class TimelineProject
{
    public int Version { get; set; } = 1;
    public int SampleRate { get; set; } = AudioEngineConfig.SampleRate;
    public double Tempo { get; set; } = 120.0;
    public int TimeSignatureNumerator { get; set; } = 4;
    public int TimeSignatureDenominator { get; set; } = 4;
    public long LoopStartSample { get; set; } = -1;
    public long LoopEndSample { get; set; } = -1;
    public List<TimelineMarker> Markers { get; set; } = new();
    public List<TimelineTrack> Tracks { get; set; } = new();
}

public sealed class TimelineMarker
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Marker";
    public long StartSample { get; set; }
    public long EndSample { get; set; } = -1;
    public string? Color { get; set; }
}

public sealed class TimelineTrack
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Track";
    public string? SourceNodeId { get; set; }
    public string? GeneratorNodeId { get; set; }
    public float Gain { get; set; } = 1f;
    public bool Muted { get; set; }
    public bool Solo { get; set; }
    public List<TimelineClip> Clips { get; set; } = new();
    public List<TimelineAutomationLane> Automation { get; set; } = new();
}

public enum TimelineAutomationCurve
{
    Linear,
    Step,
    Exponential,
}

public sealed class TimelineAutomationPoint
{
    public long Sample { get; set; }
    public float Value { get; set; }
    public TimelineAutomationCurve Curve { get; set; } = TimelineAutomationCurve.Linear;
}

public sealed class TimelineAutomationLane
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string TargetNodeId { get; set; } = "";
    public int ProcessorIndex { get; set; }
    public int ParameterIndex { get; set; }
    public List<TimelineAutomationPoint> Points { get; set; } = new();
}

public sealed class TimelineClip
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Audio";
    public string SourcePath { get; set; } = "";
    public long StartSample { get; set; }
    public long LengthSamples { get; set; }
    public long SourceOffsetSamples { get; set; }
    public float Gain { get; set; } = 1f;
    public float PitchSemitones { get; set; }
    [JsonIgnore]
    public float? PitchAutomationSemitones { get; set; }
    public int FadeInSamples { get; set; }
    public int FadeOutSamples { get; set; }
    public bool Loop { get; set; }

    /// <summary>True for an instrument clip whose notes are scheduled as MIDI.</summary>
    public bool IsMidi { get; set; }

    public List<TimelineMidiNote> MidiNotes { get; set; } = new();

    public List<TimelineMidiControllerEvent> MidiControllers { get; set; } = new();

    public List<TimelineMidiPitchBendEvent> MidiPitchBends { get; set; } = new();

    /// <summary>
    /// Disk cache for a long source file. When set, <see cref="Audio"/> stays
    /// null and playback reads blocks from the cache instead of holding the
    /// whole file in managed memory.
    /// </summary>
    [JsonIgnore]
    public StreamedClipInfo? StreamedAudio { get; set; }

    [JsonIgnore]
    public int FrameCount => Audio != null ? Audio.Length / 2 : StreamedAudio?.FrameCount ?? 0;

    public float[] Peaks { get; set; } = Array.Empty<float>();

    [JsonIgnore]
    public float[]? Audio { get; set; }
}

public sealed class TimelineMidiNote
{
    public long StartSample { get; set; }
    public long LengthSamples { get; set; }
    public int Channel { get; set; }
    public int Note { get; set; }
    public int Velocity { get; set; } = 100;
}

public sealed class TimelineMidiControllerEvent
{
    public long StartSample { get; set; }
    public int Channel { get; set; }
    public int Controller { get; set; }
    public int Value { get; set; }
}

public sealed class TimelineMidiPitchBendEvent
{
    public long StartSample { get; set; }
    public int Channel { get; set; }

    /// <summary>14-bit pitch value; 8192 is center.</summary>
    public int Value { get; set; } = 8192;
}
