namespace Ruse.App;

/// <summary>Global MIDI actions that are not tied to a graph node or preset.</summary>
public static class MidiTransportActions
{
    public const string PlayPause = "play-pause";
    public const string Stop = "stop";
    public const string Record = "record";
    public const string Rewind = "rewind";
    public const string Forward = "forward";
    public const string Loop = "loop";
    public const string Metronome = "metronome";
    public const string Routing = "routing";

    public static readonly string[] All =
    {
        PlayPause, Stop, Record, Rewind, Forward, Loop, Metronome, Routing,
    };

    public static bool IsValid(string? action) =>
        action != null && Array.IndexOf(All, action) >= 0;

    public static string Label(string action) => action switch
    {
        PlayPause => "Play / Pause",
        Stop => "Stop",
        Record => "Record",
        Rewind => "Rewind to start",
        Forward => "Forward 5 seconds",
        Loop => "Loop",
        Metronome => "Metronome",
        Routing => "Routing start / stop",
        _ => action,
    };
}
