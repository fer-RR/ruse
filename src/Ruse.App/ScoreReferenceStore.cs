using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

/// <summary>
/// Stores generated karaoke reference melodies and the local best score.
/// Cache keys include the vocal file identity so a re-export invalidates the
/// notes instead of silently using the wrong melody.
/// </summary>
internal static class ScoreReferenceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static string CachePath(string vocalPath)
    {
        string fullPath = Path.GetFullPath(vocalPath);
        var info = new FileInfo(fullPath);
        string key = string.Join('|',
            fullPath,
            info.Exists ? info.Length : 0,
            info.Exists ? info.LastWriteTimeUtc.Ticks : 0,
            ScoreReference.CurrentVersion);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(RuseFolders.Scores, Convert.ToHexString(hash).ToLowerInvariant() + ".json");
    }

    public static bool TryLoad(string vocalPath, out ScoreReference? reference)
    {
        reference = null;
        try
        {
            string path = CachePath(vocalPath);
            if (!File.Exists(path))
            {
                return false;
            }

            reference = JsonSerializer.Deserialize<ScoreReference>(File.ReadAllText(path), JsonOptions);
            if (reference == null ||
                reference.Version != ScoreReference.CurrentVersion ||
                reference.Notes.Count < 3)
            {
                reference = null;
                return false;
            }

            reference.Notes.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not read the score reference cache: " + ex.Message);
            return false;
        }
    }

    public static void Save(string vocalPath, ScoreReference reference)
    {
        try
        {
            Directory.CreateDirectory(RuseFolders.Scores);
            string path = CachePath(vocalPath);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(reference, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not write the score reference cache: " + ex.Message);
        }
    }

    public static double ReadBest(string vocalPath)
    {
        try
        {
            string path = CachePath(vocalPath) + ".best";
            if (!File.Exists(path))
            {
                return 0;
            }

            return double.TryParse(File.ReadAllText(path), NumberStyles.Float,
                       CultureInfo.InvariantCulture, out double value)
                ? Math.Clamp(value, 0, 100)
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    public static double SaveBest(string vocalPath, double score)
    {
        try
        {
            Directory.CreateDirectory(RuseFolders.Scores);
            string path = CachePath(vocalPath) + ".best";
            double best = Math.Max(ReadBest(vocalPath), Math.Clamp(score, 0, 100));
            File.WriteAllText(path, best.ToString("0.##", CultureInfo.InvariantCulture));
            return best;
        }
        catch
        {
            return Math.Clamp(score, 0, 100);
        }
    }
}
