namespace Ruse.App.Audio;

/// <summary>One reference note in a karaoke score track.</summary>
public sealed class ScoreNote
{
    public double StartMs { get; set; }
    public double EndMs { get; set; }
    public int Midi { get; set; }
    public float Confidence { get; set; }
}

/// <summary>
/// A reference melody for karaoke scoring. The notes are generated from the
/// separated vocal stem and cached next to the user's score data.
/// </summary>
public sealed class ScoreReference
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public string Source { get; set; } = "vocal-stem";
    public double DurationMs { get; set; }
    public List<ScoreNote> Notes { get; set; } = new();
}

/// <summary>One pitch frame from the singer's microphone.</summary>
public readonly record struct ScorePitchFrame(
    bool Valid,
    float Midi,
    float Cents,
    float Hz,
    float Confidence,
    float Level,
    long Timestamp);
