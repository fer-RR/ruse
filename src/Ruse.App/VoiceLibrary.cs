using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ruse.App;

internal sealed record VoiceReference(string Path, string Name, DateTime CreatedUtc);

/// <summary>
/// Local reference clips for voice cloning. Ruse copies an imported WAV into
/// the Ruse voices folder so the graph is not tied to the original location.
/// Every import requires an explicit consent confirmation in the UI.
/// </summary>
internal static partial class VoiceLibrary
{
    private const long MaxBytes = 100L * 1024 * 1024;

    public static string Root => RuseFolders.Voices;

    public static string Import(string sourcePath, string? displayName = null)
    {
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("The voice reference was not found.", sourcePath);
        }

        if (!string.Equals(Path.GetExtension(sourcePath), ".wav", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Choose a PCM WAV file for the voice reference.");
        }

        var info = new FileInfo(sourcePath);
        if (info.Length <= 44)
        {
            throw new InvalidDataException("The voice reference is empty.");
        }

        if (info.Length > MaxBytes)
        {
            throw new InvalidDataException("The voice reference is larger than 100 MB. Use a short clip.");
        }

        ValidateWave(sourcePath);

        Directory.CreateDirectory(Root);
        string name = CleanName(displayName ?? Path.GetFileNameWithoutExtension(sourcePath));
        string target = Path.Combine(Root, name + "-" + Guid.NewGuid().ToString("N")[..8] + ".wav");
        try
        {
            File.Copy(sourcePath, target, overwrite: false);
            var metadata = new VoiceReference(target, name, DateTime.UtcNow);
            File.WriteAllText(MetadataPath(target), JsonSerializer.Serialize(metadata));
        }
        catch
        {
            try
            {
                if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }
            catch
            {
            }

            throw;
        }

        return target;
    }

    private static void ValidateWave(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        try
        {
            stream.ReadExactly(header);
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("The voice reference is too short to be a WAV file.");
        }

        if (header[0] != (byte)'R' || header[1] != (byte)'I' ||
            header[2] != (byte)'F' || header[3] != (byte)'F' ||
            header[8] != (byte)'W' || header[9] != (byte)'A' ||
            header[10] != (byte)'V' || header[11] != (byte)'E')
        {
            throw new InvalidDataException("Choose a RIFF/WAVE file for the voice reference.");
        }
    }

    public static string NameFor(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "";
        }

        try
        {
            string metadata = MetadataPath(path);
            if (File.Exists(metadata))
            {
                var saved = JsonSerializer.Deserialize<VoiceReference>(File.ReadAllText(metadata));
                if (!string.IsNullOrWhiteSpace(saved?.Name))
                {
                    return saved.Name;
                }
            }
        }
        catch
        {
        }

        return Path.GetFileNameWithoutExtension(path);
    }

    private static string MetadataPath(string wavPath) => Path.ChangeExtension(wavPath, ".json");

    private static string CleanName(string value)
    {
        string cleaned = InvalidName.Replace(value.Trim(), "-").Trim('-', '.', ' ');
        if (cleaned.Length == 0)
        {
            cleaned = "Voice";
        }

        return cleaned.Length > 48 ? cleaned[..48].TrimEnd('.', ' ') : cleaned;
    }

    [GeneratedRegex(@"[<>:""/\\|?*\u0000-\u001F]+")]
    private static partial Regex InvalidName { get; }
}
