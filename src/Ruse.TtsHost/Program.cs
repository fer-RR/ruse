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
    public string ReferenceAudio { get; set; } = "";
    public string ReferenceText { get; set; } = "";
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

        (float[] Samples, int SampleRate)? pocketReference =
            string.Equals(request.Family, "pocket", StringComparison.OrdinalIgnoreCase)
                ? LoadPocketReference(request, Math.Max(0, request.Voice))
                : null;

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
            else if (string.Equals(request.Family, "pocket", StringComparison.OrdinalIgnoreCase))
            {
                var (samples, sampleRate) = pocketReference!.Value;
                var generation = new OfflineTtsGenerationConfig
                {
                    Sid = voice,
                    Speed = speed,
                    ReferenceAudio = samples,
                    ReferenceSampleRate = sampleRate,
                    ReferenceText = request.ReferenceText ?? "",
                    Extra = new Hashtable
                    {
                        ["max_reference_audio_len"] = 10.0,
                        ["seed"] = 42,
                    },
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
        else if (string.Equals(request.Family, "pocket", StringComparison.OrdinalIgnoreCase))
        {
            config.Model.Pocket.LmFlow = Required(modelDir, "lm_flow.int8.onnx");
            config.Model.Pocket.LmMain = Required(modelDir, "lm_main.int8.onnx");
            config.Model.Pocket.Encoder = Required(modelDir, "encoder.onnx");
            config.Model.Pocket.Decoder = Required(modelDir, "decoder.int8.onnx");
            config.Model.Pocket.TextConditioner = Required(modelDir, "text_conditioner.onnx");
            config.Model.Pocket.VocabJson = Required(modelDir, "vocab.json");
            config.Model.Pocket.TokenScoresJson = Required(modelDir, "token_scores.json");
            config.Model.Pocket.VoiceEmbeddingCacheCapacity = 32;
        }
        else if (string.Equals(request.Family, "kitten", StringComparison.OrdinalIgnoreCase))
        {
            config.Model.Kitten.Model = Required(modelDir, "model.int8.onnx");
            config.Model.Kitten.Voices = Required(modelDir, "voices.bin");
            config.Model.Kitten.Tokens = Required(modelDir, "tokens.txt");
            config.Model.Kitten.Lexicon = Required(modelDir, "lexicon-en-us.txt");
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

    private static (float[] Samples, int SampleRate) LoadPocketReference(TtsRequest request, int voice)
    {
        string path;
        if (!string.IsNullOrWhiteSpace(request.ReferenceAudio))
        {
            path = Path.GetFullPath(request.ReferenceAudio);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("The selected voice reference was not found.", path);
            }
        }
        else
        {
            string[] names = { "bria.wav", "loona.wav" };
            string name = names[Math.Clamp(voice, 0, names.Length - 1)];
            path = Path.Combine(Path.GetFullPath(request.ModelDir), "test_wavs", name);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException(
                    "Pocket TTS needs a reference voice. Choose a WAV in the speech node.", path);
            }
        }

        return ReadWaveMono(path, maxSeconds: 10);
    }

    /// <summary>
    /// Minimal PCM WAV reader for Pocket TTS reference clips. Keeping this in
    /// the host avoids adding an audio framework just to decode a reference.
    /// </summary>
    private static (float[] Samples, int SampleRate) ReadWaveMono(string path, int maxSeconds)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (new string(reader.ReadChars(4)) != "RIFF")
        {
            throw new InvalidDataException("The voice reference is not a RIFF WAV file.");
        }

        reader.ReadInt32();
        if (new string(reader.ReadChars(4)) != "WAVE")
        {
            throw new InvalidDataException("The voice reference is not a WAVE file.");
        }

        int format = 0;
        int channels = 0;
        int sampleRate = 0;
        int bits = 0;
        byte[]? data = null;
        while (stream.Position + 8 <= stream.Length)
        {
            string id = new(reader.ReadChars(4));
            int size = reader.ReadInt32();
            long start = stream.Position;
            if (size < 0 || start + size > stream.Length)
            {
                break;
            }

            if (id == "fmt ")
            {
                format = reader.ReadUInt16();
                channels = reader.ReadUInt16();
                sampleRate = reader.ReadInt32();
                reader.ReadInt32();
                reader.ReadUInt16();
                bits = reader.ReadUInt16();
                if (format == 0xFFFE && size >= 40)
                {
                    reader.ReadUInt16();
                    reader.ReadUInt16();
                    reader.ReadInt32();
                    byte[] guid = reader.ReadBytes(16);
                    format = BitConverter.ToUInt16(guid, 0);
                }
            }
            else if (id == "data")
            {
                const int maxDataBytes = 64 * 1024 * 1024;
                data = reader.ReadBytes(Math.Min(size, maxDataBytes));
            }

            stream.Position = start + size + (size & 1);
        }

        if (format is not (1 or 3) || channels < 1 || sampleRate < 8000 || bits is not (8 or 16 or 24 or 32))
        {
            throw new InvalidDataException("The voice reference must be 8/16/24/32-bit PCM or 32-bit float WAV.");
        }

        if (data == null || data.Length == 0)
        {
            throw new InvalidDataException("The voice reference WAV has no audio data.");
        }

        int bytesPerSample = bits / 8;
        int frameBytes = bytesPerSample * channels;
        int frames = data.Length / frameBytes;
        int limit = Math.Max(1, sampleRate * Math.Clamp(maxSeconds, 1, 30));
        if (frames > limit)
        {
            frames = limit;
        }

        var samples = new float[frames];
        for (int frame = 0; frame < frames; frame++)
        {
            float sum = 0;
            int frameOffset = frame * frameBytes;
            for (int channel = 0; channel < channels; channel++)
            {
                int offset = frameOffset + channel * bytesPerSample;
                sum += bits switch
                {
                    8 => (data[offset] - 128) / 128f,
                    16 => BitConverter.ToInt16(data, offset) / 32768f,
                    24 => ReadInt24(data, offset) / 8388608f,
                    _ => format == 3
                        ? BitConverter.ToSingle(data, offset)
                        : BitConverter.ToInt32(data, offset) / 2147483648f,
                };
            }

            samples[frame] = sum / channels;
        }

        return (samples, sampleRate);
    }

    private static int ReadInt24(byte[] data, int offset)
    {
        int value = data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16);
        return (value & 0x800000) != 0 ? value | ~0xFFFFFF : value;
    }
}
