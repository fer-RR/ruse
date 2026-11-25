namespace Ruse.App;

/// <summary>
/// Conservative output filters for Whisper chunks. VAD already removes most
/// silence; these catch the remaining no-speech and repetition hallucinations.
/// </summary>
internal static class TranscriptFilter
{
    private const float NoSpeechThreshold = 0.6f;
    private const float LowConfidenceThreshold = 0.5f;

    public static bool IsLikelyHallucination(
        string text, float noSpeechProbability, float averageProbability)
    {
        string value = text.Trim();
        if (value.Length == 0)
        {
            return true;
        }

        if (value[0] == '[' && value[^1] == ']')
        {
            return true;
        }

        if (noSpeechProbability >= NoSpeechThreshold &&
            averageProbability < LowConfidenceThreshold)
        {
            return true;
        }

        return IsRepetitive(value);
    }

    public static bool IsRepetitive(string text)
    {
        string[] words = text.Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 12)
        {
            return false;
        }

        var grams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int total = 0;
        for (int i = 0; i + 3 < words.Length; i++)
        {
            total++;
            grams.Add($"{words[i]} {words[i + 1]} {words[i + 2]} {words[i + 3]}");
        }

        return total >= 8 && grams.Count <= total * 0.6;
    }
}
