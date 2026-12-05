using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed class TtsRequest
{
    public string Family { get; set; } = "";
    public string ModelDir { get; set; } = "";
    public string Language { get; set; } = "en";
    public string Text { get; set; } = "";
    public float Speed { get; set; } = 1f;
    public int Voice { get; set; }
    public int Threads { get; set; }
    public bool Warmup { get; set; }
    public string OutputPath { get; set; } = "";
    public string ReferenceAudio { get; set; } = "";
    public string ReferenceText { get; set; } = "";
    public List<string> Texts { get; set; } = new();
    public List<string> OutputPaths { get; set; } = new();
}

/// <summary>
/// Runs synthesis in an isolated, persistent sherpa-onnx host. Keeping the
/// model in a child process avoids a second ONNX Runtime in the app, and reuse
/// avoids a process and model load for every sentence or clause.
/// </summary>
internal static class TtsSynthesis
{
    public static async Task<string> SynthesizeAsync(
        string modelId,
        string text,
        float speed,
        int voice,
        string language,
        CancellationToken cancellationToken,
        string? referenceAudio = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("There is no text to speak.");
        }

        var model = RequireModel(modelId);
        string outputPath = NewOutputPath(".wav");
        long started = Environment.TickCount64;
        var request = new TtsRequest
        {
            Family = model.Family,
            ModelDir = TtsModels.GetInstalledPath(model.Id),
            Text = text.Trim(),
            Speed = Math.Clamp(speed <= 0 ? 1f : speed, 0.5f, 2f),
            Voice = Math.Max(0, voice),
            Threads = SpeechLatencySettings.SpeechThreads,
            Language = NormalizeLanguage(language),
            ReferenceAudio = referenceAudio ?? "",
            Texts = new List<string> { text.Trim() },
            OutputPaths = new List<string> { outputPath },
        };

        try
        {
            int produced = await TtsHostSession.SendAsync(request, null, cancellationToken).ConfigureAwait(false);
            if (produced < 1 || !File.Exists(outputPath))
            {
                throw new InvalidOperationException("The text-to-speech model could not generate audio.");
            }

            AppLog.Info($"TTS {text.Length} chars in {Environment.TickCount64 - started} ms.");
            return outputPath;
        }
        catch
        {
            TryDelete(outputPath);
            throw;
        }
    }

    public static async Task WarmAsync(string modelId, CancellationToken cancellationToken)
    {
        var model = RequireModel(modelId);
        var request = new TtsRequest
        {
            Family = model.Family,
            ModelDir = TtsModels.GetInstalledPath(model.Id),
            Threads = SpeechLatencySettings.SpeechThreads,
            Warmup = true,
        };
        await TtsHostSession.SendAsync(request, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Synthesizes several clauses through the persistent host, yielding each
    /// WAV as soon as the host writes it.
    /// </summary>
    public static async IAsyncEnumerable<string> SynthesizeClausesAsync(
        string modelId,
        IReadOnlyList<string> texts,
        float speed,
        int voice,
        string language,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        string? referenceAudio = null)
    {
        var cleaned = texts
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text.Trim())
            .ToList();
        if (cleaned.Count == 0)
        {
            throw new InvalidOperationException("There is no text to speak.");
        }

        var model = RequireModel(modelId);
        var outputPaths = Enumerable.Range(0, cleaned.Count)
            .Select(_ => NewOutputPath(".wav"))
            .ToList();
        long started = Environment.TickCount64;
        bool firstLogged = false;
        var request = new TtsRequest
        {
            Family = model.Family,
            ModelDir = TtsModels.GetInstalledPath(model.Id),
            Speed = Math.Clamp(speed <= 0 ? 1f : speed, 0.5f, 2f),
            Voice = Math.Max(0, voice),
            Threads = SpeechLatencySettings.SpeechThreads,
            Language = NormalizeLanguage(language),
            ReferenceAudio = referenceAudio ?? "",
            Texts = cleaned,
            OutputPaths = outputPaths,
        };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delivered = new HashSet<int>();
        var outputIndex = outputPaths
            .Select((path, index) => (path, index))
            .ToDictionary(item => item.path, item => item.index, StringComparer.Ordinal);
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        var run = TtsHostSession.SendAsync(
            request,
            (_, path) => channel.Writer.TryWrite(path),
            linked.Token);
        _ = run.ContinueWith(
            task =>
            {
                if (task.IsFaulted)
                {
                    channel.Writer.TryComplete(task.Exception?.GetBaseException());
                }
                else
                {
                    channel.Writer.TryComplete();
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            await foreach (string path in channel.Reader.ReadAllAsync(linked.Token).ConfigureAwait(false))
            {
                if (!firstLogged)
                {
                    firstLogged = true;
                    AppLog.Info($"TTS first clause in {Environment.TickCount64 - started} ms.");
                }

                if (outputIndex.TryGetValue(path, out int index))
                {
                    lock (delivered)
                    {
                        delivered.Add(index);
                    }
                }

                yield return path;
            }

            int count = await run.ConfigureAwait(false);
            if (count != outputPaths.Count)
            {
                throw new InvalidOperationException("The text-to-speech host did not generate every clause.");
            }

            AppLog.Info($"TTS {cleaned.Count} clauses in {Environment.TickCount64 - started} ms.");
        }
        finally
        {
            linked.Cancel();
            try
            {
                await run.ConfigureAwait(false);
            }
            catch
            {
            }

            channel.Writer.TryComplete();
            lock (delivered)
            {
                for (int index = 0; index < outputPaths.Count; index++)
                {
                    if (!delivered.Contains(index))
                    {
                        TryDelete(outputPaths[index]);
                    }
                }
            }
        }
    }

    private static TtsModel RequireModel(string modelId)
    {
        var model = TtsModels.Find(modelId) ?? throw new InvalidOperationException("Choose a text-to-speech model first.");
        if (!TtsModels.IsInstalled(model.Id))
        {
            throw new InvalidOperationException("Install a text-to-speech model in Settings > Speech & translation first.");
        }

        return model;
    }

    private static string NormalizeLanguage(string language) =>
        SpeechLanguage.Normalize(language) == SpeechLanguage.Auto ? "en" : SpeechLanguage.Normalize(language);

    private static string NewOutputPath(string extension)
    {
        string folder = Path.Combine(Path.GetTempPath(), "Ruse", "tts");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, Guid.NewGuid().ToString("N") + extension);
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
