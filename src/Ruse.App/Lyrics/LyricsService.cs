using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ruse.App.Audio;
using TagLibSharp2.Core;

namespace Ruse.App;

internal sealed record LyricsMetadata(
    string Title,
    string Artist,
    string Album,
    double DurationSeconds,
    string? EmbeddedLyrics = null);

internal sealed class LyricsLineDto
{
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    public string Text { get; set; } = "";
    public List<LyricsWordDto> Words { get; set; } = new();
}

internal sealed class LyricsWordDto
{
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    public string Text { get; set; } = "";
}

internal sealed class LyricsState
{
    public string NodeId { get; set; } = "";
    public string Status { get; set; } = "notfound";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string? Provider { get; set; }
    public long? ProviderId { get; set; }
    public int OffsetMs { get; set; }
    public bool Instrumental { get; set; }
    public string? PlainLyrics { get; set; }
    public string? Error { get; set; }
    public List<LyricsLineDto> Lines { get; set; } = new();
}

/// <summary>
/// User-triggered LRCLIB lookup and local lyrics cache. Nothing here runs until
/// the user presses Find lyrics.
/// </summary>
internal static class LyricsService
{
    private const string BaseUrl = "https://lrclib.net";
    private static readonly Lazy<HttpClient> Client = new(() => new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 2 * 1024 * 1024,
    });

    private static readonly HashSet<string> StemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "vocals", "drums", "bass", "other", "guitar", "piano", "karaoke",
    };

    private static readonly string[] LocalLyricsExtensions =
    {
        ".lrc", ".txt", ".lyrics", ".lyricsfile.yaml", ".lyrics.yaml",
    };

    private sealed class CacheEntry
    {
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public double DurationSeconds { get; set; }
        public string? Provider { get; set; }
        public long? ProviderId { get; set; }
        public int OffsetMs { get; set; }
        public bool Instrumental { get; set; }
        public string? SyncedLyrics { get; set; }
        public string? PlainLyrics { get; set; }
        public string? LyricsFile { get; set; }
        public DateTimeOffset FetchedAtUtc { get; set; }
    }

    private sealed record LrclibRecord(
        string Title,
        string Artist,
        string Album,
        double Duration,
        bool Instrumental,
        string? SyncedLyrics,
        string? PlainLyrics,
        string? LyricsFile);

    public static async Task<LyricsState> FindAsync(
        string nodeId,
        string filePath,
        double durationSeconds,
        bool refresh,
        CancellationToken token)
    {
        CacheEntry? cache = LoadCache(filePath);
        int offsetMs = cache?.OffsetMs ?? 0;

        // A .lrc/.txt/.lyricsfile next to the audio (or named after the song in
        // the Lyrics folder) always wins over the network for a normal lookup.
        CacheEntry? sidecar = TryLoadSidecarLyrics(filePath, durationSeconds, offsetMs);
        if (!refresh)
        {
            if (sidecar != null)
            {
                SaveCache(filePath, sidecar);
                return BuildState(nodeId, sidecar, error: null);
            }

            if (cache != null)
            {
                return BuildState(nodeId, cache, error: null);
            }
        }

        LyricsMetadata metadata = BuildMetadata(filePath, durationSeconds);
        CacheEntry? local = sidecar ?? TryLoadNamedLocalLyrics(filePath, metadata, offsetMs);
        if (!refresh && local != null)
        {
            SaveCache(filePath, local);
            return BuildState(nodeId, local, error: null);
        }

        try
        {
            LrclibRecord? record = await LookupAsync(metadata, token).ConfigureAwait(false);
            if (record == null)
            {
                return new LyricsState
                {
                    NodeId = nodeId,
                    Status = "notfound",
                    Title = metadata.Title,
                    Artist = metadata.Artist,
                    Album = metadata.Album,
                };
            }

            cache = new CacheEntry
            {
                Title = string.IsNullOrWhiteSpace(record.Title) ? metadata.Title : record.Title,
                Artist = string.IsNullOrWhiteSpace(record.Artist) ? metadata.Artist : record.Artist,
                Album = string.IsNullOrWhiteSpace(record.Album) ? metadata.Album : record.Album,
                DurationSeconds = record.Duration > 0 ? record.Duration : metadata.DurationSeconds,
                Provider = "LRCLIB",
                ProviderId = null,
                Instrumental = record.Instrumental,
                SyncedLyrics = record.SyncedLyrics,
                PlainLyrics = record.PlainLyrics,
                LyricsFile = record.LyricsFile,
                FetchedAtUtc = DateTimeOffset.UtcNow,
            };
            SaveCache(filePath, cache);
            return BuildState(nodeId, cache, error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            CacheEntry? fallback = local ?? cache;
            if (fallback != null)
            {
                // An offline refresh should still show local or cached lyrics.
                return BuildState(nodeId, fallback, ex.Message);
            }

            return new LyricsState
            {
                NodeId = nodeId,
                Status = "error",
                Title = metadata.Title,
                Artist = metadata.Artist,
                Album = metadata.Album,
                Error = ex.Message,
            };
        }
    }

    public static LyricsState? SetOffset(string nodeId, string filePath, int offsetMs)
    {
        CacheEntry? cache = LoadCache(filePath);
        if (cache == null)
        {
            return null;
        }

        cache.OffsetMs = Math.Clamp(offsetMs, -10000, 10000);
        SaveCache(filePath, cache);
        return BuildState(nodeId, cache, error: null);
    }

    public static LyricsState Import(
        string nodeId,
        string filePath,
        double durationSeconds,
        string lrcPath)
    {
        string text = File.ReadAllText(lrcPath);
        if (text.Length > 2_000_000)
        {
            throw new InvalidOperationException("The lyrics file is too large.");
        }

        LyricsMetadata metadata = BuildMetadata(filePath, durationSeconds);
        IReadOnlyList<ParsedLyricLine> parsed = LrcParser.Parse(text);
        var cache = new CacheEntry
        {
            Title = metadata.Title,
            Artist = metadata.Artist,
            Album = metadata.Album,
            DurationSeconds = metadata.DurationSeconds,
            Provider = "Local .lrc",
            SyncedLyrics = parsed.Count > 0 ? text : null,
            PlainLyrics = parsed.Count > 0 ? null : text,
            OffsetMs = 0,
            FetchedAtUtc = DateTimeOffset.UtcNow,
        };
        SaveCache(filePath, cache);
        return BuildState(nodeId, cache, error: null);
    }

    public static void Clear(string filePath)
    {
        try
        {
            string path = CachePath(filePath);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static CacheEntry? TryLoadSidecarLyrics(
        string filePath,
        double durationSeconds,
        int offsetMs)
    {
        string? directory = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var names = new List<string>();
        AddCandidate(names, Path.GetFileNameWithoutExtension(filePath));
        AddCandidate(names, Path.GetFileName(directory));

        // Stems keep a metadata.json with the original source path. That lets a
        // .lrc downloaded next to the original song work for every stem too.
        StemMetadata? stem = StemMetadata.TryRead(directory);
        if (stem != null)
        {
            AddCandidate(names, stem.Artist + " - " + stem.Title);
            AddCandidate(names, stem.Title);
            string? sourceDirectory = Path.GetDirectoryName(stem.SourceFile);
            if (!string.IsNullOrWhiteSpace(sourceDirectory) &&
                !string.Equals(sourceDirectory, directory, StringComparison.OrdinalIgnoreCase))
            {
                AddCandidate(names, Path.GetFileNameWithoutExtension(stem.SourceFile));
                string? sourceSidecar = FindLocalLyrics(sourceDirectory, names);
                if (sourceSidecar != null)
                {
                    return BuildLocalEntry(
                        sourceSidecar, BuildMetadata(filePath, durationSeconds), offsetMs);
                }

                // The original file may also carry embedded lyrics or use an
                // artist-title filename in the same folder.
                if (File.Exists(stem.SourceFile))
                {
                    CacheEntry? sourceLocal = TryLoadNamedLocalLyrics(
                        stem.SourceFile,
                        BuildMetadata(stem.SourceFile, 0),
                        offsetMs);
                    if (sourceLocal != null)
                    {
                        return sourceLocal;
                    }
                }
            }
        }

        string? found = FindLocalLyrics(directory, names);
        return found == null
            ? null
            : BuildLocalEntry(found, BuildMetadata(filePath, durationSeconds), offsetMs);
    }

    private static CacheEntry? TryLoadNamedLocalLyrics(
        string filePath,
        LyricsMetadata metadata,
        int offsetMs)
    {
        var names = new List<string>();
        if (!string.IsNullOrWhiteSpace(metadata.Artist) &&
            !string.IsNullOrWhiteSpace(metadata.Title))
        {
            AddCandidate(names, metadata.Artist + " - " + metadata.Title);
        }

        AddCandidate(names, metadata.Title);
        AddCandidate(names, "lyrics");

        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            string? found = FindLocalLyrics(directory, names);
            if (found != null)
            {
                CacheEntry? entry = BuildLocalEntry(found, metadata, offsetMs);
                if (entry != null)
                {
                    return entry;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(metadata.EmbeddedLyrics))
        {
            return BuildEmbeddedEntry(metadata, offsetMs);
        }

        return null;
    }

    private static string? FindLocalLyrics(string directory, IReadOnlyList<string> names)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        string[] folders =
        {
            directory,
            Path.Combine(directory, "Lyrics"),
            RuseFolders.Lyrics,
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders)
        {
            if (!seen.Add(folder) || !Directory.Exists(folder))
            {
                continue;
            }

            foreach (string name in names)
            {
                foreach (string extension in LocalLyricsExtensions)
                {
                    string path = Path.Combine(folder, name + extension);
                    if (File.Exists(path))
                    {
                        return path;
                    }
                }
            }
        }

        return null;
    }

    private static CacheEntry? BuildLocalEntry(
        string path,
        LyricsMetadata metadata,
        int offsetMs)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 2_000_000)
            {
                return null;
            }

            string text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            string extension = Path.GetExtension(path).ToLowerInvariant();
            var entry = new CacheEntry
            {
                Title = metadata.Title,
                Artist = metadata.Artist,
                Album = metadata.Album,
                DurationSeconds = metadata.DurationSeconds,
                OffsetMs = offsetMs,
                FetchedAtUtc = DateTimeOffset.UtcNow,
            };

            if (extension is ".yaml" or ".yml")
            {
                if (LyricsFileParser.Parse(text, 0).Count == 0)
                {
                    return null;
                }

                entry.LyricsFile = text;
                entry.Provider = "Local lyricsfile";
            }
            else if (LrcParser.Parse(text).Count > 0)
            {
                entry.SyncedLyrics = text;
                entry.Provider = "Local " + extension;
            }
            else
            {
                entry.PlainLyrics = text;
                entry.Provider = "Local lyrics";
            }

            return entry;
        }
        catch
        {
            return null;
        }
    }

    private static CacheEntry BuildEmbeddedEntry(LyricsMetadata metadata, int offsetMs)
    {
        string text = metadata.EmbeddedLyrics ?? "";
        var entry = new CacheEntry
        {
            Title = metadata.Title,
            Artist = metadata.Artist,
            Album = metadata.Album,
            DurationSeconds = metadata.DurationSeconds,
            OffsetMs = offsetMs,
            Provider = "File tags",
            FetchedAtUtc = DateTimeOffset.UtcNow,
        };
        if (LrcParser.Parse(text).Count > 0)
        {
            entry.SyncedLyrics = text;
        }
        else
        {
            entry.PlainLyrics = text;
        }

        return entry;
    }

    private static void AddCandidate(List<string> names, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        string value = SafeFileName(name);
        if (value.Length > 0 &&
            !names.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            names.Add(value);
        }
    }

    private static string SafeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        char[] chars = name.Trim().ToCharArray();
        for (int index = 0; index < chars.Length; index++)
        {
            if (Array.IndexOf(invalid, chars[index]) >= 0)
            {
                chars[index] = '_';
            }
        }

        return new string(chars).Trim();
    }

    private static LyricsState BuildState(string nodeId, CacheEntry cache, string? error)
    {
        IReadOnlyList<ParsedLyricLine> parsed =
            LyricsFileParser.Parse(cache.LyricsFile ?? "", cache.OffsetMs);
        if (parsed.Count == 0 || !parsed.Any(line => line.Words is { Count: > 0 }))
        {
            // Fall back to line-synced LRC when the Lyricsfile has no word timing.
            IReadOnlyList<ParsedLyricLine> synced =
                LrcParser.Parse(cache.SyncedLyrics ?? "", cache.OffsetMs);
            if (synced.Count > 0)
            {
                parsed = synced;
            }
        }

        var lines = new List<LyricsLineDto>(parsed.Count);
        foreach (ParsedLyricLine line in parsed)
        {
            var words = new List<LyricsWordDto>();
            if (line.Words is { Count: > 0 } parsedWords)
            {
                foreach (ParsedLyricWord word in parsedWords)
                {
                    words.Add(new LyricsWordDto
                    {
                        StartMs = word.StartMs,
                        EndMs = word.EndMs,
                        Text = word.Text,
                    });
                }
            }

            lines.Add(new LyricsLineDto
            {
                StartMs = line.StartMs,
                EndMs = line.EndMs,
                Text = line.Text,
                Words = words,
            });
        }

        string status = lines.Count > 0
            ? "synced"
            : cache.Instrumental
                ? "instrumental"
                : !string.IsNullOrWhiteSpace(cache.PlainLyrics)
                    ? "plain"
                    : "notfound";

        return new LyricsState
        {
            NodeId = nodeId,
            Status = status,
            Title = cache.Title,
            Artist = cache.Artist,
            Album = cache.Album,
            Provider = cache.Provider,
            ProviderId = cache.ProviderId,
            OffsetMs = cache.OffsetMs,
            Instrumental = cache.Instrumental,
            PlainLyrics = cache.PlainLyrics,
            Error = error,
            Lines = lines,
        };
    }

    private static async Task<LrclibRecord?> LookupAsync(
        LyricsMetadata metadata,
        CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(metadata.Artist) &&
            !string.IsNullOrWhiteSpace(metadata.Title))
        {
            var query = new List<string>
            {
                "artist_name=" + Uri.EscapeDataString(metadata.Artist),
                "track_name=" + Uri.EscapeDataString(metadata.Title),
            };
            if (!string.IsNullOrWhiteSpace(metadata.Album))
            {
                query.Add("album_name=" + Uri.EscapeDataString(metadata.Album));
            }

            if (metadata.DurationSeconds >= 1 && metadata.DurationSeconds <= 3600)
            {
                query.Add("duration=" + Math.Round(metadata.DurationSeconds).ToString(
                    CultureInfo.InvariantCulture));
            }

            LrclibRecord? exact = await GetRecordAsync(
                BaseUrl + "/api/get?" + string.Join("&", query), token, allowNotFound: true)
                .ConfigureAwait(false);
            if (exact != null)
            {
                return exact;
            }
        }

        var search = new List<string>();
        if (!string.IsNullOrWhiteSpace(metadata.Artist))
        {
            search.Add("artist_name=" + Uri.EscapeDataString(metadata.Artist));
            search.Add("track_name=" + Uri.EscapeDataString(metadata.Title));
        }
        else
        {
            search.Add("q=" + Uri.EscapeDataString(metadata.Title));
        }

        return await SearchAsync(
            BaseUrl + "/api/search?" + string.Join("&", search), metadata, token)
            .ConfigureAwait(false);
    }

    private static async Task<LrclibRecord?> SearchAsync(
        string url,
        LyricsMetadata metadata,
        CancellationToken token)
    {
        string? json = await GetJsonAsync(url, token, allowNotFound: true).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var candidates = new List<LrclibRecord>();
        foreach (JsonElement element in document.RootElement.EnumerateArray())
        {
            LrclibRecord? record = ReadRecord(element);
            if (record == null)
            {
                continue;
            }

            if (!record.Instrumental &&
                string.IsNullOrWhiteSpace(record.SyncedLyrics) &&
                string.IsNullOrWhiteSpace(record.PlainLyrics) &&
                string.IsNullOrWhiteSpace(record.LyricsFile))
            {
                continue;
            }

            candidates.Add(record);
        }

        return candidates
            .OrderByDescending(record =>
                !string.IsNullOrWhiteSpace(record.SyncedLyrics) ||
                !string.IsNullOrWhiteSpace(record.LyricsFile))
            .ThenByDescending(record => record.LyricsFile?.Contains("words:", StringComparison.Ordinal) == true)
            .ThenBy(record => record.Instrumental ? 1 : 0)
            .ThenBy(record => Math.Abs(record.Duration - metadata.DurationSeconds))
            .FirstOrDefault();
    }

    private static async Task<LrclibRecord?> GetRecordAsync(
        string url,
        CancellationToken token,
        bool allowNotFound)
    {
        string? json = await GetJsonAsync(url, token, allowNotFound).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using JsonDocument document = JsonDocument.Parse(json);
        return ReadRecord(document.RootElement);
    }

    private static async Task<string?> GetJsonAsync(
        string url,
        CancellationToken token,
        bool allowNotFound)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            string version = typeof(LyricsService).Assembly.GetName().Version?.ToString(3) ?? "0.9";
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                $"Ruse/{version} (https://github.com/fer-RR/ruse)");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

            using HttpResponseMessage response =
                await Client.Value.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
            {
                int wait = 2;
                if (response.Headers.RetryAfter?.Delta is { } delta)
                {
                    wait = Math.Clamp((int)Math.Ceiling(delta.TotalSeconds), 1, 10);
                }

                await Task.Delay(TimeSpan.FromSeconds(wait), token).ConfigureAwait(false);
                continue;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }

        return null;
    }

    private static LrclibRecord? ReadRecord(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string title = GetString(element, "trackName") ?? GetString(element, "name") ?? "";
        string artist = GetString(element, "artistName") ?? "";
        string album = GetString(element, "albumName") ?? "";
        double duration = GetDouble(element, "duration");
        bool instrumental = GetBool(element, "instrumental");
        string? synced = GetString(element, "syncedLyrics");
        string? plain = GetString(element, "plainLyrics");
        string? lyricsFile = GetString(element, "lyricsfile");
        if (string.IsNullOrWhiteSpace(synced))
        {
            synced = null;
        }

        if (string.IsNullOrWhiteSpace(plain))
        {
            plain = null;
        }

        if (string.IsNullOrWhiteSpace(lyricsFile))
        {
            lyricsFile = null;
        }

        return new LrclibRecord(
            title, artist, album, duration, instrumental, synced, plain, lyricsFile);
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double GetDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out double result)
            ? result
            : 0;

    private static bool GetBool(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => false,
        };
    }

    internal static LyricsMetadata DescribeForTest(string filePath, double durationSeconds) =>
        BuildMetadata(filePath, durationSeconds);

    internal static LyricsState? FindLocalForTest(
        string nodeId,
        string filePath,
        double durationSeconds)
    {
        CacheEntry? entry = TryLoadSidecarLyrics(filePath, durationSeconds, offsetMs: 0) ??
            TryLoadNamedLocalLyrics(
                filePath, BuildMetadata(filePath, durationSeconds), offsetMs: 0);
        return entry == null ? null : BuildState(nodeId, entry, error: null);
    }

    private static LyricsMetadata BuildMetadata(string filePath, double durationSeconds)
    {
        string title = "";
        string artist = "";
        string album = "";
        string? embeddedLyrics = null;
        string stemName = Path.GetFileNameWithoutExtension(filePath);
        bool isStem = StemNames.Contains(stemName);
        if (isStem)
        {
            string? parent = Path.GetDirectoryName(filePath);
            StemMetadata? stemMetadata = string.IsNullOrWhiteSpace(parent)
                ? null
                : StemMetadata.TryRead(parent);
            if (stemMetadata != null)
            {
                title = stemMetadata.Title?.Trim() ?? "";
                artist = stemMetadata.Artist?.Trim() ?? "";
                album = stemMetadata.Album?.Trim() ?? "";
                if (durationSeconds <= 0 && stemMetadata.DurationSeconds > 0)
                {
                    durationSeconds = stemMetadata.DurationSeconds;
                }
            }
        }
        else
        {
            try
            {
                MediaFileResult media = MediaFile.Read(filePath, DefaultFileSystem.Instance);
                if (media.IsSuccess && media.Tag is { } tag)
                {
                    title = tag.Title?.Trim() ?? "";
                    artist = tag.Artist?.Trim() ?? "";
                    album = tag.Album?.Trim() ?? "";
                    embeddedLyrics = tag.Lyrics?.Trim();
                    if (string.IsNullOrWhiteSpace(embeddedLyrics))
                    {
                        embeddedLyrics = null;
                    }
                }
            }
            catch
            {
                // Tags are optional; fall back to the file/folder name.
            }
        }

        string name = stemName;
        if (isStem)
        {
            string? parent = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                name = Path.GetFileName(parent);
            }
        }

        name = System.Text.RegularExpressions.Regex.Replace(
            name, @"^\d{1,3}[\s._-]+", "").Replace('_', ' ').Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "Unknown track";
        }

        int separator = name.IndexOf(" - ", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(artist) && separator > 0)
        {
            artist = name[..separator].Trim();
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            title = separator > 0 ? name[(separator + 3)..].Trim() : name;
        }

        if (durationSeconds <= 0)
        {
            durationSeconds = AudioFileCapture.GetDuration(filePath);
        }

        return new LyricsMetadata(
            string.IsNullOrWhiteSpace(title) ? name : title,
            artist,
            album,
            durationSeconds,
            embeddedLyrics);
    }

    private static string CachePath(string filePath)
    {
        string key = filePath.Trim().ToLowerInvariant();
        try
        {
            var info = new FileInfo(filePath);
            if (info.Exists)
            {
                key += $"|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            }
        }
        catch
        {
        }

        string hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(RuseFolders.Lyrics, hash + ".json");
    }

    private static CacheEntry? LoadCache(string filePath)
    {
        try
        {
            string path = CachePath(filePath);
            if (!File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize<CacheEntry>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveCache(string filePath, CacheEntry entry)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(RuseFolders.Lyrics);
            string path = CachePath(filePath);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entry));
            File.Move(temp, path, overwrite: true);
            temp = null;
        }
        catch
        {
        }
        finally
        {
            if (temp != null)
            {
                try
                {
                    File.Delete(temp);
                }
                catch
                {
                }
            }
        }
    }
}
