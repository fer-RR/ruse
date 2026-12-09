using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Ruse.App;

internal sealed record ParsedLyricWord(long StartMs, long EndMs, string Text);

/// <summary>
/// Reads LRCLIB's Lyricsfile YAML when it carries word-level timings. The
/// format is documented at https://github.com/tranxuanthang/lyricsfile.
/// </summary>
internal static class LyricsFileParser
{
    private static readonly Lazy<IDeserializer> Deserializer = new(() =>
        new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build());

    public static IReadOnlyList<ParsedLyricLine> Parse(string yaml, int extraOffsetMs = 0)
    {
        if (string.IsNullOrWhiteSpace(yaml) || yaml.Length > 1_000_000)
        {
            return Array.Empty<ParsedLyricLine>();
        }

        LyricsFileDocument? document;
        try
        {
            document = Deserializer.Value.Deserialize<LyricsFileDocument>(yaml);
        }
        catch
        {
            return Array.Empty<ParsedLyricLine>();
        }

        if (document?.Lines == null || document.Lines.Count == 0)
        {
            return Array.Empty<ParsedLyricLine>();
        }

        int offset = extraOffsetMs + (document.Metadata?.OffsetMs ?? 0);
        var timed = document.Lines
            .Where(line => !string.IsNullOrWhiteSpace(line.Text))
            .Select(line => (Line: line, Start: line.StartMs + offset))
            .OrderBy(item => item.Start)
            .ToList();

        var result = new List<ParsedLyricLine>(timed.Count);
        for (int index = 0; index < timed.Count; index++)
        {
            var item = timed[index];
            long start = Math.Max(0, item.Start);
            long end = item.Line.EndMs is long declaredEnd
                ? Math.Max(start, declaredEnd + offset)
                : index + 1 < timed.Count
                    ? Math.Max(start + 1, Math.Max(0, timed[index + 1].Start))
                    : start + 5000;

            var words = new List<ParsedLyricWord>();
            if (item.Line.Words is { Count: > 0 } sourceWords)
            {
                var ordered = sourceWords
                    .Where(word => !string.IsNullOrEmpty(word.Text))
                    .Select(word => (Word: word, Start: Math.Max(0, word.StartMs + offset)))
                    .OrderBy(word => word.Start)
                    .ToList();
                for (int wordIndex = 0; wordIndex < ordered.Count; wordIndex++)
                {
                    var word = ordered[wordIndex];
                    long wordEnd = word.Word.EndMs is long wordDeclared
                        ? Math.Max(word.Start, wordDeclared + offset)
                        : wordIndex + 1 < ordered.Count
                            ? Math.Max(word.Start + 1, ordered[wordIndex + 1].Start)
                            : end;
                    words.Add(new ParsedLyricWord(word.Start, wordEnd, word.Word.Text));
                }
            }

            result.Add(new ParsedLyricLine(
                start,
                end,
                item.Line.Text.Trim(),
                words.Count > 0 ? words : null));
        }

        return result;
    }

    private sealed class LyricsFileDocument
    {
        public string? Version { get; set; }
        public LyricsFileMetadata? Metadata { get; set; }
        public List<LyricsFileLine>? Lines { get; set; }
        public string? Plain { get; set; }
    }

    private sealed class LyricsFileMetadata
    {
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public int? OffsetMs { get; set; }
        public bool? Instrumental { get; set; }
    }

    private sealed class LyricsFileLine
    {
        public string Text { get; set; } = "";
        public long StartMs { get; set; }
        public long? EndMs { get; set; }
        public List<LyricsFileWord>? Words { get; set; }
    }

    private sealed class LyricsFileWord
    {
        public string Text { get; set; } = "";
        public long StartMs { get; set; }
        public long? EndMs { get; set; }
    }
}
