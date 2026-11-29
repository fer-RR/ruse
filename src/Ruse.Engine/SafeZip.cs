using System;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace Ruse.App;

public static class SafeZip
{
    private const int MaxEntries = 20_000;
    private const long MaxExtractedBytes = 8L * 1024 * 1024 * 1024;

    public static void ExtractToDirectory(string archivePath, string destination, CancellationToken token)
    {
        Directory.CreateDirectory(destination);
        string root = Path.GetFullPath(destination);
        string rootPrefix = root + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(archivePath);
        var buffer = new byte[81920];
        int entries = 0;
        long extracted = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            if (++entries > MaxEntries)
            {
                throw new InvalidDataException("The archive contains too many entries.");
            }

            if (entry.Length < 0 || entry.Length > MaxExtractedBytes - extracted)
            {
                throw new InvalidDataException("The archive expands to more data than allowed.");
            }

            extracted += entry.Length;

            string key = entry.FullName.Replace('\\', '/');
            if (key.StartsWith('/') || key.Split('/').Contains(".."))
            {
                continue;
            }

            string path = Path.GetFullPath(Path.Combine(root, key));
            if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var input = entry.Open();
            using var output = File.Create(path);
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
            }
        }
    }
}

