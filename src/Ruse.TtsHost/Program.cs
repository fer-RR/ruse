using System.Collections;
using System.Text;
using System.Text.Json;
using SherpaOnnx;

namespace Ruse.TtsHost;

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
    public List<string> Texts { get; set; } = new();
    public List<string> OutputPaths { get; set; } = new();
}

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static int Main(string[] args)
    {
        if (args.Length == 1 && string.Equals(args[0], "--serve", StringComparison.OrdinalIgnoreCase))
        {
            return Serve();
        }

        if (args.Length != 2 || !string.Equals(args[0], "--request", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Usage: Ruse.TtsHost --request <request.json> | --serve");
            return 64;
        }

        try
        {
            var request = JsonSerializer.Deserialize<TtsRequest>(File.ReadAllText(args[1]), JsonOptions)
                ?? throw new InvalidDataException("The TTS request is empty.");
            using var tts = new OfflineTts(BuildConfig(request));
            Generate(request, tts);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int Serve()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
        {
            AutoFlush = false,
        };
        OfflineTts? tts = null;
        string cacheKey = "";
        try
        {
            while (input.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                TtsRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize<TtsRequest>(line, JsonOptions);
                    if (request == null)
                    {
                        throw new InvalidDataException("The TTS request is empty.");
                    }

                    string key = RequestKey(request);
                    if (!string.Equals(key, cacheKey, StringComparison.Ordinal) || tts == null)
                    {
                        tts?.Dispose();
                        tts = null;
                        tts = new OfflineTts(BuildConfig(request));
                        cacheKey = key;
                    }

                    if (request.Warmup)
                    {
                        output.WriteLine("DONE");
                    }
                    else
                    {
                        Generate(request, tts, output);
                        output.WriteLine("DONE");
                    }
                }
                catch (Exception ex)
                {
                    output.WriteLine("ERROR " + OneLine(ex.Message));
                }

                output.Flush();
            }

            return 0;
        }
        finally
        {
            tts?.Dispose();
        }
    }

    private static void Generate(TtsRequest request, OfflineTts tts, TextWriter? output = null)
    {
        var texts = request.Texts.Count > 0
            ? request.Texts
            : new List<string> { request.Text };
        var outputPaths = request.OutputPaths.Count > 0
            ? request.OutputPaths
            : new List<string> { request.OutputPath };
        if (texts.Count == 0 || outputPaths.Count != texts.Count)
        {
            throw new InvalidDataException("The TTS request has mismatched text and output lists.");
        }

        if (texts.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidDataException("The TTS text is empty.");
        }

        for (int index = 0; index < texts.Count; index++)
        {
            float speed = Math.Clamp(request.Speed <= 0 ? 1f : request.Speed, 0.5f, 2f);
            int voice = Math.Max(0, request.Voice);
            OfflineTtsGeneratedAudio audio;
            if (string.Equals(request.Family, "supertonic", StringComparison.OrdinalIgnoreCase))
            {
                string language = NormalizeLanguage(request.Language);
                var generation = new OfflineTtsGenerationConfig
                {
                    Sid = voice,
                    Speed = speed,
                    NumSteps = 8,
                    Extra = new Hashtable { ["lang"] = language },
                };
                audio = tts.GenerateWithConfig(texts[index], generation, null);
            }
            else
            {
                audio = tts.Generate(texts[index], speed, voice);
            }

            try
            {
                if (audio.NumSamples <= 0)
                {
                    throw new InvalidDataException("The TTS model returned no audio.");
                }

                string outputPath = outputPaths[index];
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
                if (!audio.SaveToWaveFile(outputPath))
                {
                    throw new IOException("The TTS host could not write the generated audio.");
                }

                TextWriter writer = output ?? Console.Out;
                writer.WriteLine("OK " + index);
                writer.Flush();
            }
            finally
            {
                audio.Dispose();
            }
        }
    }

    private static OfflineTtsConfig BuildConfig(TtsRequest request)
    {
        string modelDir = Path.GetFullPath(request.ModelDir);
        var config = new OfflineTtsConfig
        {
            MaxNumSentences = 1,
            SilenceScale = 0.2f,
        };
        config.Model.NumThreads = request.Threads > 0
            ? Math.Clamp(request.Threads, 1, 16)
            : Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        config.Model.Provider = "cpu";
        config.Model.Debug = 0;

        if (string.Equals(request.Family, "kokoro", StringComparison.OrdinalIgnoreCase))
        {
            config.Model.Kokoro.Model = Required(modelDir, "model.int8.onnx");
            config.Model.Kokoro.Voices = Required(modelDir, "voices.bin");
            config.Model.Kokoro.Tokens = Required(modelDir, "tokens.txt");
            config.Model.Kokoro.Lexicon =
                Required(modelDir, "lexicon-us-en.txt") + "," + Required(modelDir, "lexicon-zh.txt");
        }
        else if (string.Equals(request.Family, "supertonic", StringComparison.OrdinalIgnoreCase))
        {
            config.Model.Supertonic.DurationPredictor = Required(modelDir, "duration_predictor.int8.onnx");
            config.Model.Supertonic.TextEncoder = Required(modelDir, "text_encoder.int8.onnx");
            config.Model.Supertonic.VectorEstimator = Required(modelDir, "vector_estimator.int8.onnx");
            config.Model.Supertonic.Vocoder = Required(modelDir, "vocoder.int8.onnx");
            config.Model.Supertonic.TtsJson = Required(modelDir, "tts.json");
            config.Model.Supertonic.UnicodeIndexer = Required(modelDir, "unicode_indexer.bin");
            config.Model.Supertonic.VoiceStyle = Required(modelDir, "voice.bin");
        }
        else
        {
            throw new InvalidDataException($"Unknown TTS model family '{request.Family}'.");
        }

        return config;
    }

    private static string RequestKey(TtsRequest request) =>
        string.Join('|',
            request.Family.ToLowerInvariant(),
            Path.GetFullPath(request.ModelDir),
            Math.Clamp(request.Threads > 0 ? request.Threads : Environment.ProcessorCount / 2, 1, 16));

    private static string OneLine(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string NormalizeLanguage(string? language)
    {
        string value = (language ?? "").Trim().ToLowerInvariant();
        if (value.Length >= 2 && char.IsLetter(value[0]) && char.IsLetter(value[1]))
        {
            return value[..2];
        }

        return "en";
    }

    private static string Required(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Missing TTS model file: {name}", path);
        }

        return path;
    }
}
