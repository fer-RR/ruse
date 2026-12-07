namespace Ruse.App;

/// <summary>
/// Trades a little accuracy for lower speech commit latency. Dubbing mode
/// shortens VAD hangover and segment length and gives the speech models a
/// smaller thread budget so ASR, MT and TTS do not oversubscribe the CPU.
/// </summary>
internal static class SpeechLatencySettings
{
    public static bool Dubbing { get; set; }

    public const int BalancedPreRollFrames = 10;   // 320 ms
    public const int BalancedMinSpeechFrames = 6;  // 192 ms
    public const int BalancedHangoverFrames = 5;   // 160 ms: commit on short pauses
    public const int BalancedMaxSegmentSeconds = 8;

    public const int DubbingPreRollFrames = 8;     // 256 ms
    public const int DubbingMinSpeechFrames = 5;   // 160 ms
    public const int DubbingHangoverFrames = 3;    // 96 ms
    public const int DubbingMaxSegmentSeconds = 6;

    public static int PreRollFrames => Dubbing ? DubbingPreRollFrames : BalancedPreRollFrames;
    public static int MinSpeechFrames => Dubbing ? DubbingMinSpeechFrames : BalancedMinSpeechFrames;
    public static int HangoverFrames => Dubbing ? DubbingHangoverFrames : BalancedHangoverFrames;
    public static int MaxSegmentSeconds => Dubbing ? DubbingMaxSegmentSeconds : BalancedMaxSegmentSeconds;

    public static int SpeechThreads =>
        Dubbing
            ? Math.Clamp(Environment.ProcessorCount / 3, 1, 4)
            : Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    public static int TtsPollMs => Dubbing ? 250 : 1000;
}
