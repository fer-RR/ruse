using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Ruse.App.Diagnostics;
using TagLibSharp2.Core;
using TagLibSharp2.Riff;
using TagLibSharp2.Xiph;

namespace Ruse.App;

internal sealed record StemProgress(string Phase, int Percent, string? Message = null);

internal sealed record StemOutput(string Name, string Path);

internal sealed record StemResult(string Directory, IReadOnlyList<StemOutput> Stems);

internal sealed record StemModel(
    string Id,
    string Name,
    string FileName,
    long Bytes,
    string Sha256,
    string Url,
    IReadOnlyList<string> StemKeys,
    string License,
    string Note);

internal enum StemOutputFormat
{
    WavFloat,
    Flac,
}

internal sealed record StemExportOptions(
    int SampleRate,
    StemOutputFormat Format,
    bool Karaoke,
    string? OutputDirectory = null);

/// <summary>
/// Offline neural stem separation through the bundled demucs.cpp CLI.
/// Models are downloaded on demand; nothing here runs at startup.
/// </summary>
internal static partial class StemSeparationService
{
    public const string DefaultModelId = "htdemucs";
    public const int DemucsSampleRate = 44100;
    public const int DefaultExportSampleRate = 48000;

    private static readonly StemModel[] ModelList =
    {
        new(
            "htdemucs",
            "HTDemucs 4-source",
            "ggml-model-htdemucs-4s-f16.bin",
            83_994_361,
            "72B17C42D308982DDB5069BC3BF48B81A5AAC4CB6516E4366C0FA7CEF6DF0064",
            "https://huggingface.co/datasets/Retrobear/demucs.cpp/resolve/main/ggml-model-htdemucs-4s-f16.bin",
            new[] { "vocals", "drums", "bass", "other" },
            "Research use only",
            "Vocals, drums, bass and other."),
        new(
            "htdemucs_6s",
            "HTDemucs 6-source",
            "ggml-model-htdemucs-6s-f16.bin",
            54_855_129,
            "09704F4CEAE204E56E77D5EEFD6AC71D7275BE81FD507E6913371D59ABCEE856",
            "https://huggingface.co/datasets/Retrobear/demucs.cpp/resolve/main/ggml-model-htdemucs-6s-f16.bin",
            new[] { "vocals", "drums", "bass", "other", "guitar", "piano" },
            "Research use only",
            "Adds guitar and piano; the piano stem is experimental."),
    };

    private static readonly Dictionary<string, string> StemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vocals"] = "Vocals",
        ["drums"] = "Drums",
        ["bass"] = "Bass",
        ["other"] = "Other",
        ["guitar"] = "Guitar",
        ["piano"] = "Piano",
        ["karaoke"] = "Karaoke",
    };

    // Windows treats these as device names even with an extension, so they
    // cannot be used as a folder name for the stem output.
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    [GeneratedRegex(@"\[THREAD\s+(\d+)\]\s*\(\s*([0-9.]+)%\)", RegexOptions.CultureInvariant)]
    private static partial Regex ThreadProgress();

    public static IReadOnlyList<StemModel> Models => ModelList;

    public static string ModelDirectory => Path.Combine(ModelStorage.Root, "demucs");

    public static string HostPath =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "StemHost", "demucs_mt.exe");

    public static bool HostAvailable => File.Exists(HostPath);

    public static string ResolveOutputRoot(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? RuseFolders.Stems : configured!;

    public static StemModel FindModel(string? id) =>
        ModelList.FirstOrDefault(model =>
            string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase)) ??
        ModelList[0];

    public static string ModelPath(StemModel model) =>
        Path.Combine(ModelDirectory, model.FileName);

    public static bool IsInstalled(string? modelId) => IsInstalled(FindModel(modelId));

    public static bool IsInstalled(StemModel model)
    {
        try
        {
            var file = new FileInfo(ModelPath(model));
            return file.Exists && file.Length == model.Bytes;
        }
        catch
        {
            return false;
        }
    }

    public static long InstalledSize(StemModel model)
    {
        try
        {
            var file = new FileInfo(ModelPath(model));
            return file.Exists ? file.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 MB";
        }

        double megabytes = bytes / (1024.0 * 1024.0);
        return megabytes >= 1024
            ? $"{megabytes / 1024.0:0.0} GB"
            : $"{megabytes:0} MB";
    }

    public static int NormalizeSampleRate(int sampleRate) =>
        sampleRate == DemucsSampleRate ? DemucsSampleRate : DefaultExportSampleRate;

    public static StemOutputFormat ParseFormat(string? value) =>
        string.Equals(value, "flac", StringComparison.OrdinalIgnoreCase)
            ? StemOutputFormat.Flac
            : StemOutputFormat.WavFloat;

    public static string FormatId(StemOutputFormat format) =>
        format == StemOutputFormat.Flac ? "flac" : "wav";

    public static string OutputFileName(string stem, StemOutputFormat format = StemOutputFormat.WavFloat) =>
        (StemNames.TryGetValue(stem, out string? name) ? name : stem) +
        (format == StemOutputFormat.Flac ? ".flac" : ".wav");

    public static async Task DownloadModelAsync(
        string modelId,
        IProgress<StemProgress>? progress,
        CancellationToken token)
    {
        StemModel model = FindModel(modelId);
        Directory.CreateDirectory(ModelDirectory);
        string destination = ModelPath(model);
        string part = destination + ".part";
        progress?.Report(new StemProgress("downloading", 0));

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Ruse");
        using var response = await http.GetAsync(model.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? model.Bytes;
        if (total <= 0)
        {
            total = model.Bytes;
        }

        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var target = new FileStream(
                             part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long done = 0;
                int lastPercent = -1;
                int read;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), token);
                    done += read;
                    int percent = (int)Math.Clamp(done * 100 / Math.Max(1, total), 0, 100);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Report(new StemProgress("downloading", percent));
                    }
                }

                await target.FlushAsync(token);
            }

            progress?.Report(new StemProgress("downloading", 100, "Verifying"));
            string hash = await ComputeSha256Async(part, token);
            if (!string.Equals(hash, model.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The stem model download is corrupt; please try again.");
            }

            File.Move(part, destination, overwrite: true);
            progress?.Report(new StemProgress("idle", 100));
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    public static bool DeleteModel(string modelId)
    {
        StemModel model = FindModel(modelId);
        bool modelDeleted = TryDelete(ModelPath(model));
        bool partDeleted = TryDelete(ModelPath(model) + ".part");
        return modelDeleted && partDeleted;
    }

    public static async Task<StemResult> SeparateAsync(
        string inputPath,
        string outputName,
        string? modelId,
        StemExportOptions options,
        IProgress<StemProgress>? progress,
        CancellationToken token)
    {
        StemModel model = FindModel(modelId);
        if (!HostAvailable)
        {
            throw new InvalidOperationException("The stem separator is not installed in this build.");
        }

        if (!IsInstalled(model))
        {
            throw new InvalidOperationException("The stem model is not downloaded yet.");
        }

        if (!System.Runtime.Intrinsics.X86.Avx2.IsSupported)
        {
            throw new InvalidOperationException(
                "The stem separator requires an x64 CPU with AVX2 support.");
        }

        try
        {
            RuseFolders.Ensure(ResolveOutputRoot(options.OutputDirectory));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "The stem output folder is not available: " + ex.Message, ex);
        }

        string work = Path.Combine(Path.GetTempPath(), "ruse-stems-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            string inputWav = Path.Combine(work, "input.wav");
            progress?.Report(new StemProgress("preparing", 0));
            long frames = await Task.Run(
                () => WriteDemucsInput(inputPath, inputWav, token), token);
            if (frames < DemucsSampleRate / 2)
            {
                throw new InvalidOperationException("The file is too short to separate.");
            }

            token.ThrowIfCancellationRequested();

            // The upstream multi-threaded driver reads 1.5 s of overlap around
            // each segment and walks off the end of the buffer when a segment
            // is shorter than that. Keep a 3 s floor per worker.
            int threads = WorkerCount(frames, Environment.ProcessorCount);
            var startInfo = new ProcessStartInfo
            {
                FileName = HostPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = work,
            };
            startInfo.ArgumentList.Add(ModelPath(model));
            startInfo.ArgumentList.Add(inputWav);
            startInfo.ArgumentList.Add(work);
            startInfo.ArgumentList.Add(threads.ToString(CultureInfo.InvariantCulture));

            using var process = new Process { StartInfo = startInfo };
            var perThread = new Dictionary<int, double>();
            var errors = new Queue<string>();
            var progressLock = new object();
            int lastReported = -1;

            process.OutputDataReceived += (_, args) =>
            {
                if (string.IsNullOrWhiteSpace(args.Data))
                {
                    return;
                }

                Match match = ThreadProgress().Match(args.Data);
                if (!match.Success)
                {
                    return;
                }

                int thread = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                double value = double.Parse(
                    match.Groups[2].Value, CultureInfo.InvariantCulture);
                int percent;
                bool changed;
                lock (progressLock)
                {
                    perThread[thread] = Math.Clamp(value, 0, 100);
                    percent = (int)Math.Round(perThread.Values.Average());
                    changed = percent != lastReported;
                    if (changed)
                    {
                        lastReported = percent;
                    }
                }

                if (changed)
                {
                    progress?.Report(new StemProgress("separating", Math.Min(99, percent)));
                }
            };
            process.ErrorDataReceived += (_, args) =>
            {
                if (string.IsNullOrWhiteSpace(args.Data))
                {
                    return;
                }

                lock (errors)
                {
                    errors.Enqueue(args.Data);
                    while (errors.Count > 12)
                    {
                        errors.Dequeue();
                    }
                }
            };

            progress?.Report(new StemProgress("separating", 0));
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var registration = token.Register(() =>
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // The process may already have exited.
                }
            });

            await process.WaitForExitAsync(token);
            if (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }

            if (process.ExitCode != 0)
            {
                string detail;
                lock (errors)
                {
                    detail = errors.Count > 0 ? string.Join(" ", errors) : "no diagnostics";
                }

                throw new InvalidOperationException(
                    $"The stem separator exited with code {process.ExitCode}: {detail}");
            }

            var stems = MoveStems(
                work, inputPath, outputName, model, options,
                frames / (double)DemucsSampleRate, token);
            progress?.Report(new StemProgress("done", 100));
            return new StemResult(Path.GetDirectoryName(stems[0].Path)!, stems);
        }
        finally
        {
            try
            {
                if (Directory.Exists(work))
                {
                    Directory.Delete(work, recursive: true);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warning("Could not remove stem work folder: " + ex.Message);
            }
        }
    }

    private static List<StemOutput> MoveStems(
        string work,
        string inputPath,
        string outputName,
        StemModel model,
        StemExportOptions options,
        double durationSeconds,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string directory = UniqueDirectory(
            RuseFolders.Ensure(ResolveOutputRoot(options.OutputDirectory)), outputName);
        Directory.CreateDirectory(directory);
        StemMetadata metadata = StemMetadata.Create(
            inputPath, outputName, model, options, durationSeconds);
        var outputs = new List<StemOutput>();
        try
        {
            foreach (string stem in model.StemKeys)
            {
                token.ThrowIfCancellationRequested();
                string? source = FindTarget(work, stem);
                if (source == null)
                {
                    throw new InvalidOperationException(
                        $"The separator did not produce a '{stem}' stem.");
                }

                string destination = Path.Combine(directory, OutputFileName(stem, options.Format));
                ConvertAudio(source, destination, options, token);
                ApplyStemTags(destination, StemNames[stem], metadata);
                outputs.Add(new StemOutput(StemNames[stem], destination));
            }

            if (options.Karaoke)
            {
                token.ThrowIfCancellationRequested();
                string karaokeSource = Path.Combine(work, "karaoke.wav");
                float peak = WriteKaraoke(work, model, karaokeSource, token);
                string destination = Path.Combine(
                    directory, OutputFileName("karaoke", options.Format));
                float gain = peak > 0.99f ? 0.99f / peak : 1f;
                ConvertAudio(karaokeSource, destination, options, token, gain);
                ApplyStemTags(destination, StemNames["karaoke"], metadata);
                outputs.Add(new StemOutput(StemNames["karaoke"], destination));
            }

            token.ThrowIfCancellationRequested();
            metadata.Stems = outputs.Select(output => output.Name).ToList();
            metadata.Write(directory);
            return outputs;
        }
        catch
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
            }

            throw;
        }
    }

    private static string? FindTarget(string work, string stem) =>
        Directory
            .EnumerateFiles(work, "target_*_" + stem + ".wav")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    private static void ConvertAudio(
        string sourcePath,
        string destination,
        StemExportOptions options,
        CancellationToken token,
        float gain = 1f)
    {
        token.ThrowIfCancellationRequested();
        using var reader = new AudioFileReader(sourcePath);
        ISampleProvider provider = reader;
        if (provider.WaveFormat.SampleRate != options.SampleRate)
        {
            provider = new WdlResamplingSampleProvider(provider, options.SampleRate);
        }

        if (provider.WaveFormat.Channels == 1)
        {
            provider = new MonoToStereoSampleProvider(provider);
        }

        if (Math.Abs(gain - 1f) > 1e-6f)
        {
            provider = new VolumeSampleProvider(provider) { Volume = Math.Clamp(gain, 0f, 1f) };
        }

        if (options.Format == StemOutputFormat.Flac)
        {
            WriteFlac(provider, destination, token);
            return;
        }

        WriteFloatWav(provider, destination, token);
    }

    internal static void ApplyStemTags(string path, string stemName, StemMetadata metadata)
    {
        try
        {
            if (path.EndsWith(".flac", StringComparison.OrdinalIgnoreCase))
            {
                WriteFlacTags(path, stemName, metadata);
            }
            else if (path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            {
                WriteWavTags(path, stemName, metadata);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warning(
                $"Could not write metadata to {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private static void WriteFlacTags(string path, string stemName, StemMetadata metadata)
    {
        FlacFileReadResult result = FlacFile.ReadFromFile(path, DefaultFileSystem.Instance);
        if (!result.IsSuccess || result.File is not { } file)
        {
            return;
        }

        if (file.Tag is not { } tag)
        {
            return;
        }

        tag.Title = metadata.Title;
        tag.Artist = metadata.Artist;
        tag.Album = metadata.Album;
        tag.AlbumArtist = metadata.AlbumArtist;
        tag.Year = metadata.Year;
        tag.Genre = metadata.Genre;
        tag.Track = metadata.Track;
        tag.TotalTracks = metadata.TotalTracks;
        tag.DiscNumber = metadata.DiscNumber;
        tag.TotalDiscs = metadata.TotalDiscs;
        tag.Comment = StemComment(metadata, stemName);
        tag.Grouping = "Ruse stems";
        tag.EncoderSettings = "Ruse stem separation";
        tag.DateTagged = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(metadata.Isrc))
        {
            tag.Isrc = metadata.Isrc;
        }

        if (!string.IsNullOrWhiteSpace(metadata.MusicBrainzTrackId))
        {
            tag.MusicBrainzTrackId = metadata.MusicBrainzTrackId;
        }

        if (!string.IsNullOrWhiteSpace(metadata.MusicBrainzReleaseId))
        {
            tag.MusicBrainzReleaseId = metadata.MusicBrainzReleaseId;
        }

        if (!string.IsNullOrWhiteSpace(metadata.MusicBrainzArtistId))
        {
            tag.MusicBrainzArtistId = metadata.MusicBrainzArtistId;
        }

        if (!string.IsNullOrWhiteSpace(metadata.MusicBrainzRecordingId))
        {
            tag.MusicBrainzRecordingId = metadata.MusicBrainzRecordingId;
        }

        if (!string.IsNullOrWhiteSpace(metadata.AcoustIdId))
        {
            tag.AcoustIdId = metadata.AcoustIdId;
        }

        if (!string.IsNullOrWhiteSpace(metadata.Barcode))
        {
            tag.Barcode = metadata.Barcode;
        }

        if (!string.IsNullOrWhiteSpace(metadata.CatalogNumber))
        {
            tag.CatalogNumber = metadata.CatalogNumber;
        }

        file.SaveToFile(path, DefaultFileSystem.Instance);
    }

    private static void WriteWavTags(string path, string stemName, StemMetadata metadata)
    {
        WavFileReadResult result = WavFile.ReadFromFile(path, DefaultFileSystem.Instance);
        if (!result.IsSuccess || result.File is not { } file)
        {
            return;
        }

        RiffInfoTag info = file.InfoTag ?? new RiffInfoTag();
        info.Title = metadata.Title;
        info.Artist = metadata.Artist;
        info.Album = metadata.Album;
        info.Year = metadata.Year;
        info.Track = metadata.Track;
        info.Genre = metadata.Genre;
        info.Comment = StemComment(metadata, stemName);
        info.Software = "Ruse";
        file.InfoTag = info;
        file.SaveToFile(path, DefaultFileSystem.Instance);
    }

    private static string StemComment(StemMetadata metadata, string stemName)
    {
        string marker = string.IsNullOrWhiteSpace(metadata.ModelName)
            ? $"Ruse stem: {stemName}"
            : $"Ruse stem: {stemName} ({metadata.ModelName})";
        return string.IsNullOrWhiteSpace(metadata.Comment)
            ? marker
            : $"{metadata.Comment} · {marker}";
    }

    private static void WriteFloatWav(
        ISampleProvider provider,
        string destination,
        CancellationToken token)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(
            provider.WaveFormat.SampleRate, provider.WaveFormat.Channels);
        using var writer = new WaveFileWriter(destination, format);
        var buffer = new float[16384 * format.Channels];
        int read;
        while ((read = provider.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            writer.WriteSamples(buffer, 0, read);
        }
    }

    private static void WriteFlac(
        ISampleProvider provider,
        string destination,
        CancellationToken token)
    {
        string temp = destination + ".tmp.wav";
        try
        {
            var format = new WaveFormat(
                provider.WaveFormat.SampleRate, 24, provider.WaveFormat.Channels);
            using (var writer = new WaveFileWriter(temp, format))
            {
                var buffer = new float[16384 * format.Channels];
                int read;
                while ((read = provider.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    writer.WriteSamples(buffer, 0, read);
                }
            }

            token.ThrowIfCancellationRequested();
            using var reader = new WaveFileReader(temp);
            MediaFoundationEncoder.EncodeToFlac(reader, destination);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>
    /// Builds the karaoke/instrumental stem. Prefer the original mix minus the
    /// vocal stem: summing the model's non-vocal stems is mathematically
    /// similar, but the experimental 6-source stems do not always reconstruct
    /// the input in phase, which makes the sum sound hollow or quiet. The sum
    /// remains a fallback for separators that do not keep the input.
    /// </summary>
    internal static float WriteKaraoke(
        string work,
        StemModel model,
        string destination,
        CancellationToken token)
    {
        string? vocalsPath = FindTarget(work, "vocals");
        string inputPath = Path.Combine(work, "input.wav");
        bool subtractVocals = vocalsPath != null && File.Exists(inputPath);

        var readers = new List<AudioFileReader>();
        AudioFileReader? inputReader = null;
        AudioFileReader? vocalReader = null;
        try
        {
            int channels;
            int sampleRate;
            if (subtractVocals)
            {
                inputReader = new AudioFileReader(inputPath);
                vocalReader = new AudioFileReader(vocalsPath!);
                channels = Math.Max(1, inputReader.WaveFormat.Channels);
                sampleRate = inputReader.WaveFormat.SampleRate;
            }
            else
            {
                foreach (string key in model.StemKeys)
                {
                    if (string.Equals(key, "vocals", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string? source = FindTarget(work, key);
                    if (source != null)
                    {
                        readers.Add(new AudioFileReader(source));
                    }
                }

                if (readers.Count == 0)
                {
                    throw new InvalidOperationException("No non-vocal stems were produced.");
                }

                channels = Math.Max(1, readers[0].WaveFormat.Channels);
                sampleRate = readers[0].WaveFormat.SampleRate;
            }

            var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            using var writer = new WaveFileWriter(destination, format);
            var mix = new float[16384 * channels];
            var block = new float[16384 * channels];
            float peak = 0f;
            float vocalSign = -1f;
            double totalDot = 0;
            double totalInputEnergy = 0;
            double totalVocalEnergy = 0;

            while (true)
            {
                token.ThrowIfCancellationRequested();
                Array.Clear(mix);
                int read;
                if (subtractVocals)
                {
                    int mixRead = ReadBlock(inputReader!, mix, token);
                    int vocalRead = ReadBlock(vocalReader!, block, token);
                    read = mixRead;
                    if (read == 0)
                    {
                        break;
                    }

                    int subtract = Math.Min(mixRead, vocalRead);
                    if (subtract > 0)
                    {
                        double blockDot = 0;
                        double blockInput = 0;
                        double blockVocal = 0;
                        for (int index = 0; index < subtract; index++)
                        {
                            double input = mix[index];
                            double vocal = block[index];
                            blockDot += input * vocal;
                            blockInput += input * input;
                            blockVocal += vocal * vocal;
                        }

                        totalDot += blockDot;
                        totalInputEnergy += blockInput;
                        totalVocalEnergy += blockVocal;

                        // Decide the polarity from the accumulated correlation,
                        // not just the first block: an instrumental intro may
                        // contain no vocals to correlate against. A normalized
                        // correlation below 5% is too weak to trust.
                        double energy = Math.Sqrt(totalInputEnergy * totalVocalEnergy);
                        if (energy > 1e-9 &&
                            Math.Abs(totalDot) > 0.05 * energy)
                        {
                            vocalSign = totalDot >= 0 ? -1f : 1f;
                        }
                    }

                    for (int index = 0; index < subtract; index++)
                    {
                        mix[index] += block[index] * vocalSign;
                    }
                }
                else
                {
                    int maxRead = 0;
                    foreach (AudioFileReader reader in readers)
                    {
                        int count = ReadBlock(reader, block, token);
                        for (int index = 0; index < count; index++)
                        {
                            mix[index] += block[index];
                        }

                        maxRead = Math.Max(maxRead, count);
                    }

                    read = maxRead;
                    if (read == 0)
                    {
                        break;
                    }
                }

                for (int index = 0; index < read; index++)
                {
                    peak = Math.Max(peak, Math.Abs(mix[index]));
                }

                writer.WriteSamples(mix, 0, read);
            }

            return peak;
        }
        finally
        {
            inputReader?.Dispose();
            vocalReader?.Dispose();
            foreach (AudioFileReader reader in readers)
            {
                reader.Dispose();
            }
        }
    }

    /// <summary>
    /// Fills the whole buffer unless the stream ends. A short read must not
    /// shift the stream relative to the other stems on the next block.
    /// </summary>
    private static int ReadBlock(
        AudioFileReader reader,
        float[] buffer,
        CancellationToken token)
    {
        Array.Clear(buffer);
        int total = 0;
        ISampleProvider provider = reader;
        while (total < buffer.Length)
        {
            token.ThrowIfCancellationRequested();
            int read = provider.Read(buffer.AsSpan(total));
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static long WriteDemucsInput(
        string inputPath,
        string destination,
        CancellationToken token)
    {
        ISampleProvider provider;
        IDisposable disposable;
        try
        {
            var reader = new AudioFileReader(inputPath);
            provider = reader;
            disposable = reader;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var reader = new MediaFoundationReader(inputPath);
            provider = reader.ToSampleProvider();
            disposable = reader;
        }

        try
        {
            if (provider.WaveFormat.Channels > 2)
            {
                throw new InvalidOperationException(
                    "Stem separation supports mono and stereo files only.");
            }

            if (provider.WaveFormat.SampleRate != DemucsSampleRate)
            {
                provider = new WdlResamplingSampleProvider(provider, DemucsSampleRate);
            }

            if (provider.WaveFormat.Channels == 1)
            {
                provider = new MonoToStereoSampleProvider(provider);
            }

            var format = new WaveFormat(
                provider.WaveFormat.SampleRate, 16, provider.WaveFormat.Channels);
            using var writer = new WaveFileWriter(destination, format);
            var buffer = new float[16384 * format.Channels];
            int read;
            while ((read = provider.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                writer.WriteSamples(buffer, 0, read);
            }
        }
        finally
        {
            disposable.Dispose();
        }

        using var written = new WaveFileReader(destination);
        return written.SampleCount;
    }

    internal static int WorkerCount(long frames, int processorCount)
    {
        int byDuration = (int)Math.Max(1, frames / (DemucsSampleRate * 3));
        int byCpu = Math.Max(1, processorCount) / 2;
        return Math.Clamp(Math.Min(byCpu, byDuration), 1, 4);
    }

    internal static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (char character in name)
        {
            builder.Append(invalid.Contains(character) ? '_' : character);
        }

        string safe = builder.ToString().Trim().TrimEnd('.');
        if (safe.Length == 0)
        {
            safe = "Stems";
        }

        if (safe.Length > 70)
        {
            safe = safe[..70].TrimEnd();
        }

        int dot = safe.IndexOf('.');
        string baseName = (dot >= 0 ? safe[..dot] : safe).TrimEnd(' ');
        if (ReservedNames.Contains(baseName))
        {
            safe = "_" + safe;
        }

        return safe;
    }

    private static string UniqueDirectory(string root, string name)
    {
        string safe = SafeName(name);
        string candidate = Path.Combine(root, safe);
        int suffix = 2;
        while (Directory.Exists(candidate) &&
               Directory.EnumerateFileSystemEntries(candidate).Any())
        {
            candidate = Path.Combine(root, $"{safe} ({suffix++})");
        }

        return candidate;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken token)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, token);
        return Convert.ToHexString(hash);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
