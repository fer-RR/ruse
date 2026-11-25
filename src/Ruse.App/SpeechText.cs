using System.Text.RegularExpressions;

namespace Ruse.App;

/// <summary>
/// Splits TTS input into short, speakable clauses. Short clauses start playing
/// sooner and make the timing scheduler less likely to fall behind.
/// </summary>
internal static class SpeechText
{
    private const int MinChars = 18;
    private const int MaxChars = 110;
    private const int TtsFirstChars = 40;
    private const int TtsMaxChars = 140;

    private static readonly char[] TtsBoundaries =
        ['.', '!', '?', ';', ':', ',', '\u3002', '\uFF01', '\uFF1F', '\uFF1B', '\uFF0C', '\uFF1A', '\u3001'];

    private static readonly Regex Boundary = new(
        @"(?<=[.!?,;:.])\s+|(?<=[\u3002\uFF01\uFF1F\uFF1B\uFF0C\uFF1A\u3001])",
        RegexOptions.Compiled);

    public static List<string> Clauses(string text)
    {
        var result = new List<string>();
        string remaining = text.Trim();
        if (remaining.Length == 0) return result;

        foreach (string sentence in SentenceSplitter.Split(remaining, 0, 1).Select(cue => cue.Text))
        {
            string buffer = "";
            foreach (string part in Boundary.Split(sentence))
            {
                string value = part.Trim();
                if (value.Length == 0) continue;
                buffer = buffer.Length == 0 ? value : buffer + " " + value;
                if (buffer.Length >= MinChars || EndsSentence(buffer))
                {
                    Flush(buffer);
                    buffer = "";
                }
            }

            if (buffer.Length > 0) Flush(buffer);
        }

        return result;

        void Flush(string value)
        {
            value = value.Trim();
            while (value.Length > MaxChars)
            {
                int split = value.LastIndexOf(' ', MaxChars);
                if (split < MinChars) split = MaxChars;
                result.Add(value[..split].Trim());
                value = value[split..].Trim();
            }

            if (value.Length > 0) result.Add(value);
        }
    }

    /// <summary>
    /// TTS-oriented chunking: keep sentences together where possible, but start
    /// with a short natural chunk so the first audio arrives sooner.
    /// </summary>
    public static List<string> TtsClauses(string text)
    {
        var result = new List<string>();
        string remaining = text.Trim();
        if (remaining.Length == 0) return result;

        bool first = true;
        foreach (var cue in SentenceSplitter.Split(remaining, 0, 1))
        {
            string sentence = cue.Text.Trim();
            while (sentence.Length > 0)
            {
                int limit = first ? TtsFirstChars : TtsMaxChars;
                // Do not split a naturally short sentence just to hit the
                // fast-start target; that hurts prosody for little gain.
                if (sentence.Length <= limit || (first && sentence.Length <= TtsFirstChars + 12))
                {
                    result.Add(sentence);
                    break;
                }

                int split = BestTtsBoundary(sentence, limit);
                string part = sentence[..split].Trim();
                sentence = sentence[split..].Trim();
                if (part.Length > 0)
                {
                    result.Add(part);
                }

                first = false;
            }

            first = false;
        }

        return result;
    }

    private static int BestTtsBoundary(string text, int limit)
    {
        int start = Math.Min(text.Length - 1, Math.Max(1, limit / 2));
        int index = text.LastIndexOfAny(TtsBoundaries, Math.Min(text.Length - 1, limit - 1),
            Math.Max(0, Math.Min(text.Length, limit) - start));
        if (index >= start)
        {
            return index + 1;
        }

        int space = text.LastIndexOf(' ', Math.Min(text.Length - 1, limit - 1),
            Math.Max(0, Math.Min(text.Length, limit) - start));
        if (space >= start)
        {
            return space;
        }

        return Math.Min(text.Length, limit);
    }

    private static bool EndsSentence(string value) =>
        value.EndsWith('.') || value.EndsWith('!') || value.EndsWith('?') ||
        value.EndsWith('\u3002') || value.EndsWith('\uFF01') || value.EndsWith('\uFF1F');
}
