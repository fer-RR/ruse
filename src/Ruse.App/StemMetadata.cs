using System.IO;
using System.Text.Json;
using TagLibSharp2.Core;

namespace Ruse.App;

/// <summary>
/// Sidecar metadata written next to separated stems. It keeps the source
/// track's tags, identifiers and original location so the stems can still be
/// recognised after they are moved or the source file is renamed.
/// </summary>
internal sealed class StemMetadata
{
    public const string FileName = "metadata.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string AlbumArtist { get; set; } = "";
    public string Year { get; set; } = "";
    public string Genre { get; set; } = "";
    public uint? Track { get; set; }
    public uint? TotalTracks { get; set; }
    public uint? DiscNumber { get; set; }
    public uint? TotalDiscs { get; set; }
    public string? Comment { get; set; }
    public string? Isrc { get; set; }
    public string? MusicBrainzTrackId { get; set; }
    public string? MusicBrainzReleaseId { get; set; }
    public string? MusicBrainzArtistId { get; set; }
    public string? MusicBrainzRecordingId { get; set; }
    public string? AcoustIdId { get; set; }
    public string? Barcode { get; set; }
    public string? CatalogNumber { get; set; }
    public double DurationSeconds { get; set; }
    public string SourceFile { get; set; } = "";
    public long SourceBytes { get; set; }
    public DateTimeOffset? SourceModifiedUtc { get; set; }
    public string ModelId { get; set; } = "";
    public string ModelName { get; set; } = "";
    public int SampleRate { get; set; }
    public string Format { get; set; } = "";
    public bool Karaoke { get; set; }
    public string CreatedBy { get; set; } = "Ruse";
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<string> Stems { get; set; } = new();

    public static StemMetadata Create(
        string inputPath,
        string outputName,
        StemModel model,
        StemExportOptions options,
        double durationSeconds)
    {
        var metadata = new StemMetadata
        {
            SourceFile = inputPath,
            ModelId = model.Id,
            ModelName = model.Name,
            SampleRate = options.SampleRate,
            Format = StemSeparationService.FormatId(options.Format),
            Karaoke = options.Karaoke,
            DurationSeconds = durationSeconds,
        };

        try
        {
            FileInfo source = new(inputPath);
            if (source.Exists)
            {
                metadata.SourceBytes = source.Length;
                metadata.SourceModifiedUtc = source.LastWriteTimeUtc;
            }
        }
        catch
        {
        }

        try
        {
            MediaFileResult media = MediaFile.Read(inputPath, DefaultFileSystem.Instance);
            if (media.IsSuccess && media.Tag is { } tag)
            {
                metadata.Title = Clean(tag.Title);
                metadata.Artist = Clean(tag.Artist);
                metadata.Album = Clean(tag.Album);
                metadata.AlbumArtist = Clean(tag.AlbumArtist);
                metadata.Year = Clean(tag.Year);
                metadata.Genre = Clean(tag.Genre);
                metadata.Track = tag.Track;
                metadata.TotalTracks = tag.TotalTracks;
                metadata.DiscNumber = tag.DiscNumber;
                metadata.TotalDiscs = tag.TotalDiscs;
                metadata.Comment = Clean(tag.Comment);
                metadata.Isrc = Clean(tag.Isrc);
                metadata.MusicBrainzTrackId = Clean(tag.MusicBrainzTrackId);
                metadata.MusicBrainzReleaseId = Clean(tag.MusicBrainzReleaseId);
                metadata.MusicBrainzArtistId = Clean(tag.MusicBrainzArtistId);
                metadata.MusicBrainzRecordingId = Clean(tag.MusicBrainzRecordingId);
                metadata.AcoustIdId = Clean(tag.AcoustIdId);
                metadata.Barcode = Clean(tag.Barcode);
                metadata.CatalogNumber = Clean(tag.CatalogNumber);
            }
        }
        catch
        {
            // Tags are optional; the sidecar still records the source file.
        }

        string fallback = string.IsNullOrWhiteSpace(outputName)
            ? Path.GetFileNameWithoutExtension(inputPath)
            : outputName;
        int separator = fallback.IndexOf(" - ", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(metadata.Title))
        {
            metadata.Title = separator > 0 ? fallback[(separator + 3)..].Trim() : fallback.Trim();
        }

        if (string.IsNullOrWhiteSpace(metadata.Artist) && separator > 0)
        {
            metadata.Artist = fallback[..separator].Trim();
        }

        if (string.IsNullOrWhiteSpace(metadata.Title))
        {
            metadata.Title = Path.GetFileNameWithoutExtension(inputPath);
        }

        return metadata;
    }

    public static StemMetadata? TryRead(string directory)
    {
        try
        {
            string path = Path.Combine(directory, FileName);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<StemMetadata>(File.ReadAllText(path), JsonOptions)
                : null;
        }
        catch
        {
            return null;
        }
    }

    public void Write(string directory)
    {
        string path = Path.Combine(directory, FileName);
        string json = JsonSerializer.Serialize(this, JsonOptions);
        if (!AtomicFile.TryWriteAllText(path, json, out string error))
        {
            Diagnostics.AppLog.Warning("Could not write stem metadata: " + error);
        }
    }

    private static string Clean(string? value) => value?.Trim() ?? "";
}
