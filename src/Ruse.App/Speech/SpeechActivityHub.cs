using Ruse.App.Diagnostics;

namespace Ruse.App;

/// <summary>Process-wide speech activity for barge-in and live indicators.</summary>
internal static class SpeechActivityHub
{
    public static event Action<int>? SpeechStarted;
    public static event Action<int>? SpeechEnded;

    public static void PublishSpeechStarted(int tapId)
    {
        try
        {
            SpeechStarted?.Invoke(tapId);
        }
        catch (Exception ex)
        {
            // The speech worker owns the VAD loop; a subscriber fault must not
            // stop transcription or translation.
            AppLog.Warning("Speech started handler failed: " + ex.Message);
        }
    }

    public static void PublishSpeechEnded(int tapId)
    {
        try
        {
            SpeechEnded?.Invoke(tapId);
        }
        catch (Exception ex)
        {
            AppLog.Warning("Speech ended handler failed: " + ex.Message);
        }
    }
}
