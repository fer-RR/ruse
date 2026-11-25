using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using Ruse.App.Audio;

namespace Ruse.App;

/// <summary>
/// Downloads the optional DeepFilterNet3 runtime and model from a pinned,
/// MIT-licensed PyPI wheel. The wheel is only a transport: Ruse extracts the
/// native C API library and the ONNX tar.gz model into its own model folder.
/// </summary>
internal static class DeepFilterNetModel
{
    public const string Id = "deepfilternet3";

    private const string DownloadUrl =
        "https://files.pythonhosted.org/packages/ec/a6/7b35f6b960494f2081bb340e97d584e99aa27b2eaafd77d5d270bac16176/" +
        "deepfilternet_slim-0.1.0-py3-none-win_amd64.whl";

    private const string WheelSha256 =
        "de8f866bebdb52b41026aee3be2ee081bb8bfeabf371e642c487950f469fa777";

    private const string LibrarySha256 =
        "cf117e4e6b40ea302a64f600e32449e58d0a2313fc24372de0f0b3698936d14d";

    private const string ModelSha256 =
        "c94d91f70911001c946e0fabb4aa9adc37045f45a03b56008cb0c8244cb63616";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    public static bool IsInstalled => DeepFilterNetPaths.IsInstalled;

    public static long InstalledSize
    {
        get
        {
            try
            {
                if (!Directory.Exists(DeepFilterNetPaths.Root))
                {
                    return 0;
                }

                return new DirectoryInfo(DeepFilterNetPaths.Root)
                    .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                    .Sum(file => file.Length);
            }
            catch
            {
                return 0;
            }
        }
    }

    public static async Task DownloadAsync(
        IProgress<TtsModelProgress>? progress,
        CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string temp = Path.Combine(Path.GetTempPath(), "Ruse", "deepfilternet-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (IsInstalled)
            {
                progress?.Report(new TtsModelProgress(Id, "done", 1));
                return;
            }

            Directory.CreateDirectory(DeepFilterNetPaths.Root);
            Directory.CreateDirectory(temp);
            string wheel = Path.Combine(temp, "deepfilternet.whl");
            progress?.Report(new TtsModelProgress(Id, "downloading", 0));

            using (var response = await Http.GetAsync(
                       DownloadUrl,
                       HttpCompletionOption.ResponseHeadersRead,
                       cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0;
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var output = new FileStream(
                    wheel, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                long read = 0;
                while (true)
                {
                    int count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (count <= 0)
                    {
                        break;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    read += count;
                    if (total > 0)
                    {
                        progress?.Report(new TtsModelProgress(Id, "downloading", read / (double)total));
                    }
                }
            }

            await EnsureHashAsync(wheel, WheelSha256, cancellationToken).ConfigureAwait(false);
            progress?.Report(new TtsModelProgress(Id, "installing", 0.9));

            using var archive = ZipFile.OpenRead(wheel);
            var library = archive.GetEntry("deepfilternet_slim/_native/deepfilter.dll")
                ?? throw new InvalidDataException("The DeepFilterNet wheel has no native library.");
            var model = archive.GetEntry("deepfilternet_slim/_models/DeepFilterNet3_onnx.tar.gz")
                ?? throw new InvalidDataException("The DeepFilterNet wheel has no model.");
            string libraryPath = Path.Combine(temp, DeepFilterNetPaths.LibraryFileName);
            string modelPath = Path.Combine(temp, DeepFilterNetPaths.ModelFileName);
            Extract(library, libraryPath);
            Extract(model, modelPath);
            await EnsureHashAsync(libraryPath, LibrarySha256, cancellationToken).ConfigureAwait(false);
            await EnsureHashAsync(modelPath, ModelSha256, cancellationToken).ConfigureAwait(false);

            File.Move(libraryPath, DeepFilterNetPaths.LibraryPath, overwrite: true);
            File.Move(modelPath, DeepFilterNetPaths.ModelPath, overwrite: true);
            progress?.Report(new TtsModelProgress(Id, "done", 1));
        }
        catch
        {
            TryDelete(DeepFilterNetPaths.LibraryPath);
            TryDelete(DeepFilterNetPaths.ModelPath);
            throw;
        }
        finally
        {
            Gate.Release();
            try
            {
                if (Directory.Exists(temp))
                {
                    Directory.Delete(temp, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    public static Task DeleteAsync()
    {
        if (Directory.Exists(DeepFilterNetPaths.Root))
        {
            Directory.Delete(DeepFilterNetPaths.Root, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static void Extract(ZipArchiveEntry entry, string path)
    {
        using var source = entry.Open();
        using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        source.CopyTo(target);
    }

    private static async Task EnsureHashAsync(string path, string expected, CancellationToken token)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
        string actual = Convert.ToHexString(hash).ToLowerInvariant();
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("DeepFilterNet download checksum did not match.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
