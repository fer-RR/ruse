using System.IO;
using Ruse.App.Diagnostics;

namespace Ruse.App;

/// <summary>
/// Removes stale files left in the Ruse temp folder by a previous run (for
/// example speech output or an interrupted model install). Only the dedicated
/// %TEMP%\Ruse folder is touched, and only entries older than a day.
/// </summary>
internal static class TempStorage
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    public static void CleanupStale()
    {
        string root = Path.Combine(Path.GetTempPath(), "Ruse");
        if (!Directory.Exists(root))
        {
            return;
        }

        DateTime cutoff = DateTime.UtcNow - MaxAge;
        try
        {
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // A file may still be open in another process.
                }
            }

            foreach (string directory in Directory
                         .EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(directory) < cutoff &&
                        !Directory.EnumerateFileSystemEntries(directory).Any())
                    {
                        Directory.Delete(directory);
                    }
                }
                catch
                {
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not clean up temporary audio files: " + ex.Message);
        }
    }
}
