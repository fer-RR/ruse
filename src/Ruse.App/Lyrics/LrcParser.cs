using System.Globalization;
using System.Text.RegularExpressions;

namespace Ruse.App;

internal sealed record ParsedLyricLine(long StartMs, long EndMs, string Text);

/// <summary>
/// Parses standard and enhanced LRC files. Timestamps are line-level; enhanced
/// word tags are removed for the MVP viewer.
/// </summary>
internal static class LrcParser
{
    private static readonly Regex Timestamp = new(
        @"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex OffsetTag = new(
        @"\[offset:\s*([+-]?\d+)\s*\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WordTag = new(
        @"<\d{1,3}:\d{2}(?:[.:]\d{1,3})?>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<ParsedLyricLine> Parse(string text, int extraOffsetMs = 0)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<ParsedLyricLine>();
        }

        int offset = extraOffsetMs;
        Match offsetMatch = OffsetTag.Match(text);
        if (offsetMatch.Success &&
            int.TryParse(offsetMatch.Groups[1].Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int fileOffset))
        {
            offset += fileOffset;
        }

        var timed = new List<(long StartMs, string Text)>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            MatchCollection matches = Timestamp.Matches(line);
            if (matches.Count == 0)
            {
                continue;
            }

            Match last = matches[^1];
            string content = line[(last.Index + last.Length)..].Trim();
            content = WordTag.Replace(content, "").Trim();
            if (content.Length == 0)
            {
                continue;
            }

            foreach (Match match in matches)
            {
                timed.Add((ParseTime(match) + offset, content));
            }
        }

        timed.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        var distinct = new List<(long StartMs, string Text)>(timed.Count);
        foreach (var current in timed)
        {
            if (distinct.Count > 0 &&
                distinct[^1].StartMs == current.StartMs &&
                string.Equals(distinct[^1].Text, current.Text, StringComparison.Ordinal))
            {
                continue;
            }

            distinct.Add(current);
        }

        var lines = new List<ParsedLyricLine>(distinct.Count);
        for (int index = 0; index < distinct.Count; index++)
        {
            var current = distinct[index];
            long end = index + 1 < distinct.Count
                ? Math.Max(current.StartMs + 1, distinct[index + 1].StartMs)
                : current.StartMs + 5000;
            lines.Add(new ParsedLyricLine(current.StartMs, end, current.Text));
        }

        return lines;
    }

    private static long ParseTime(Match match)
    {
        int minutes = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        int seconds = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        int milliseconds = 0;
        string fraction = match.Groups[3].Value;
        if (fraction.Length > 0)
        {
            milliseconds = fraction.Length switch
            {
                1 => int.Parse(fraction, CultureInfo.InvariantCulture) * 100,
                2 => int.Parse(fraction, CultureInfo.InvariantCulture) * 10,
                _ => int.Parse(fraction[..3], CultureInfo.InvariantCulture),
            };
        }

        return ((minutes * 60L) + seconds) * 1000L + milliseconds;
    }
}
