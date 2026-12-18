using System.Text;
using System.Threading.Channels;
using LLama;
using LLama.Common;
using LLama.Sampling;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;
using Whisper.net;

namespace Ruse.App;

internal sealed record TranslationSnapshot(
    string Status,
    string SourceText,
    string SourcePartial,
    string TranslatedText,
    string TranslatedPartial,
    string? Error,
    float Level,
    bool HasAudio,
    double ElapsedSeconds,
    string? DetectedLanguage,
    bool? GpuActive,
    IReadOnlyList<SubtitleCue> SourceSegments,
    IReadOnlyList<SubtitleCue> TranslatedSegments);

internal sealed class TranslationSession : IDisposable
{
    private const int TranslationContextSize = 2048;

    private static readonly SemaphoreSlim TranslationGate = new(1, 1);

    private readonly int _tapId;
    private readonly string _speechModelId;
    private readonly string _translationModelId;
    private readonly string _targetCode;
    private readonly string _provider;
    private readonly CancellationTokenSource _cancel = new();
    private readonly object _textLock = new();
    private readonly List<SubtitleCue> _sourceCues = new();
    private readonly List<SubtitleCue> _translatedCues = new();
    private readonly StringBuilder _sourceTextBuilder = new();
    private readonly StringBuilder _translatedTextBuilder = new();
    private readonly Task _worker;
    private readonly Task? _waitFor;
    private readonly long _startedAt = Environment.TickCount64;

    private StatelessExecutor? _translator;
    private OpusMtEngine? _opus;
    private string _baseStatus = "Starting";
    private string _sourceText = "";
    private string _sourcePartial = "";
    private string _translatedText = "";
    private string _translatedPartial = "";
    private string _lastContextSource = "";
    private string _lastContextTranslation = "";
    private bool _sourceTextDirty;
    private bool _translatedTextDirty;
    private string? _error;
    private string? _detectedLanguage;
    private bool _modelReady;
    private bool _gpuActive;
    private bool _processing;
    private long _generation;
    private int _disposed;

    public TranslationSession(int tapId, string speechModelId, string translationModelId, string targetCode, string translationProvider = "qwen", Task? waitFor = null)
    {
        _tapId = tapId;
        _speechModelId = speechModelId;
        _translationModelId = translationModelId;
        _targetCode = TranslationLanguages.Normalize(targetCode);
        _provider = string.Equals(translationProvider, "opus", StringComparison.OrdinalIgnoreCase)
            ? "opus" : "qwen";
        _waitFor = waitFor;
        _worker = Task.Run(RunAsync);
    }

    internal Task Completion => _worker;

    public string SpeechModelId => _speechModelId;
    public string TranslationModelId => _translationModelId;
    public string TargetCode => _targetCode;
    public string Provider => _provider;

    public TranslationSnapshot Snapshot(bool includeCues = false)
    {
        long lastAudio = TranscriptionProcessor.GetLastAudioTick(_tapId);
        bool hasAudio = lastAudio > 0 && Environment.TickCount64 - lastAudio < 2500;
        float level = TranscriptionProcessor.GetLevel(_tapId);

        lock (_textLock)
        {
            if (_sourceTextDirty)
            {
                _sourceText = _sourceTextBuilder.ToString();
                _sourceTextDirty = false;
            }

            if (_translatedTextDirty)
            {
                _translatedText = _translatedTextBuilder.ToString();
                _translatedTextDirty = false;
            }

            string status = !_modelReady
                ? _baseStatus
                : _error != null ? "Error" : _processing ? _baseStatus : "Listening";
            return new TranslationSnapshot(
                status,
                _sourceText,
                _sourcePartial,
                _translatedText,
                _translatedPartial,
                _error,
                level,
                hasAudio,
                Math.Max(0, (Environment.TickCount64 - _startedAt) / 1000.0),
                _detectedLanguage,
                _modelReady ? _gpuActive : null,
                includeCues ? _sourceCues.ToArray() : Array.Empty<SubtitleCue>(),
                includeCues ? _translatedCues.ToArray() : Array.Empty<SubtitleCue>());
        }
    }

    public void Clear()
    {
        TranscriptionProcessor.ClearTap(_tapId);
        lock (_textLock)
        {
            _generation++;
            _sourceText = "";
            _sourceTextBuilder.Clear();
            _sourceTextDirty = false;
            _sourcePartial = "";
            _translatedText = "";
            _translatedTextBuilder.Clear();
            _translatedTextDirty = false;
            _translatedPartial = "";
            _lastContextSource = "";
            _lastContextTranslation = "";
            _error = null;
            _detectedLanguage = null;
            _sourceCues.Clear();
            _translatedCues.Clear();
            _processing = false;
            if (_modelReady)
            {
                _baseStatus = "Listening";
            }
        }
    }

    private async Task RunAsync()
    {
        // Wait for the replaced reader without blocking the UI.
        if (_waitFor != null && !_waitFor.IsCompleted)
        {
            await Task.WhenAny(_waitFor, Task.Delay(3000, _cancel.Token));
        }

        WhisperProcessor? processor = null;
        bool speechAcquired = false;
        bool translationAcquired = false;
        try
        {
            string? speechPath = TranscriptionModels.GetInstalledPath(_speechModelId);
            if (speechPath == null)
            {
                SetStatus("No speech model installed");
                return;
            }

            if (!TranscriptionModels.IsMultilingual(_speechModelId))
            {
                lock (_textLock) _error = "The translator needs a multilingual Whisper model.";
                SetStatus("Transcription error");
                return;
            }

            SetStatus("Checking speech model");
            var speechProbe = await ModelProbe.EnsureAsync(_speechModelId, speechPath, _cancel.Token);
            if (!speechProbe.Success)
            {
                lock (_textLock) _error = speechProbe.Message;
                SetStatus("Transcription error");
                AppLog.Warning(speechProbe.Message);
                return;
            }

            SetStatus("Loading speech model");
            var speechModel = TranscriptionModels.Find(_speechModelId);
            var factory = SpeechModelCache.Acquire(_speechModelId, speechPath, _cancel.Token);
            if (factory == null)
            {
                lock (_textLock) _error = "Could not load the speech model.";
                SetStatus("Transcription error");
                return;
            }

            speechAcquired = true;

            if (_provider == "opus")
            {
                _opus = new OpusMtEngine();
            }
            if (TranslationLanguages.NeedsModel(_targetCode) &&
                (_provider != "opus" || _targetCode is "ja" or "ko"))
            {
                if (string.IsNullOrEmpty(_translationModelId))
                {
                    lock (_textLock) _error = "No translation model installed.";
                    SetStatus("No translation model installed");
                    return;
                }

                string? translationPath = TranslationModels.GetInstalledPath(_translationModelId);
                if (translationPath == null)
                {
                    lock (_textLock) _error = "No translation model installed.";
                    SetStatus("No translation model installed");
                    return;
                }

                SetStatus("Checking translation model");
                var translationProbe = await TranslationModelProbe.EnsureAsync(
                    _translationModelId, translationPath, _cancel.Token);
                if (!translationProbe.Success)
                {
                    lock (_textLock) _error = translationProbe.Message;
                    SetStatus("Translation error");
                    AppLog.Warning(translationProbe.Message);
                    return;
                }

                SetStatus("Loading translation model");
                var weights = TranslationModelCache.Acquire(_translationModelId, translationPath, _cancel.Token);
                if (weights == null)
                {
                    lock (_textLock) _error = "Could not load the translation model.";
                    SetStatus("Translation error");
                    return;
                }

                translationAcquired = true;
                int threads = SpeechLatencySettings.SpeechThreads;
                try
                {
                    _translator = new StatelessExecutor(
                        weights,
                        ModelRuntime.TranslationParams(translationPath, 256, TranslationContextSize, threads))
                    {
                        ApplyTemplate = true,
                        SystemMessage = TranslationPrompt.System(_targetCode),
                    };
                }
                catch (Exception gpuError) when (ModelRuntime.UseGpu)
                {
                    AppLog.Warning(
                        "GPU context creation failed for translation; falling back to CPU. " +
                        gpuError.GetBaseException().Message);
                    ModelRuntime.ReportGpuFallback(
                        "Translation context: " + gpuError.GetBaseException().Message);
                    _translator = new StatelessExecutor(weights, new ModelParams(translationPath)
                    {
                        ContextSize = TranslationContextSize,
                        BatchSize = 256,
                        GpuLayerCount = 0,
                        Threads = threads,
                    })
                    {
                        ApplyTemplate = true,
                        SystemMessage = TranslationPrompt.System(_targetCode),
                    };
                }
            }

            try
            {
                var builder = factory.CreateBuilder()
                    .WithThreads(SpeechLatencySettings.SpeechThreads)
                    .WithNoContext();
                builder = _targetCode == TranslationLanguages.English && _provider != "opus"
                    ? builder.WithTranslate()
                    : builder.WithLanguage("auto");

                processor = builder.Build();
                bool speechGpu = SpeechModelCache.IsGpu(_speechModelId);
                bool qwenFallback = _provider == "opus" &&
                                    _targetCode is "ja" or "ko" && _translator != null;
                bool translationGpu = (_provider != "opus" || qwenFallback) &&
                                      (!TranslationLanguages.NeedsModel(_targetCode) ||
                                       string.IsNullOrEmpty(_translationModelId) ||
                                       TranslationModelCache.IsGpu(_translationModelId));
                _gpuActive = speechGpu && translationGpu;
                _modelReady = true;
                SetStatus("Listening");
                await RunRecognitionAsync(processor);
            }
            finally
            {
                if (processor != null) await processor.DisposeAsync();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            lock (_textLock) _error = ex.Message;
            SetStatus("Translation error");
            AppLog.Error("Offline translation failed.", ex);
        }
        finally
        {
            (_translator as IDisposable)?.Dispose();
            _translator = null;
            _opus = null;

            if (speechAcquired)
            {
                SpeechModelCache.Release(_speechModelId);
            }

            if (translationAcquired)
            {
                TranslationModelCache.Release(_translationModelId);
            }
        }
    }

    private async Task RunRecognitionAsync(WhisperProcessor processor)
    {
        using var vad = new VadSegmenter(_tapId, SileroVad.TryCreate());
        using var vosk = StreamingAsrOptions.SupportsEnglishPartials(_speechModelId) ? VoskStreamingRecognizer.TryCreate() : null;
        int partialFrames = 0;
        vad.SpeechStarted += () => SpeechActivityHub.PublishSpeechStarted(_tapId);
        vad.SpeechEnded += () =>
        {
            vosk?.Reset();
            partialFrames = 0;
            SpeechActivityHub.PublishSpeechEnded(_tapId);
        };
        vad.FrameAvailable += (frame, _) =>
        {
            if (vosk == null) return;
            vosk.Accept(frame);
            if (++partialFrames < 15) return;
            partialFrames = 0;
            string partial = vosk.Partial();
            if (partial.Length > 0)
            {
                lock (_textLock) _sourcePartial = partial;
            }
        };

        var segments = Channel.CreateBounded<(SpeechSegment Segment, long Generation)>(
            new BoundedChannelOptions(4)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest,
            });

        async Task ConsumeAsync()
        {
            try
            {
                await foreach (var item in segments.Reader.ReadAllAsync(_cancel.Token))
                {
                    try
                    {
                        await TranslateChunkAsync(
                            processor,
                            item.Segment.Samples,
                            item.Segment.StartSeconds,
                            item.Generation);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("Translation chunk consumer failed.", ex);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLog.Error("Translation chunk consumer failed.", ex);
            }
        }

        Task consumer = ConsumeAsync();
        try
        {
            while (!_cancel.IsCancellationRequested)
            {
                var segment = await vad.ReadAsync(_cancel.Token);
                if (segment != null)
                {
                    long generation;
                    lock (_textLock)
                    {
                        generation = _generation;
                    }

                    segments.Writer.TryWrite((segment, generation));
                }
            }
        }
        finally
        {
            segments.Writer.TryComplete();
            try
            {
                await consumer;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private async Task TranslateChunkAsync(
        WhisperProcessor processor, float[] chunk, double chunkStart, long generation)
    {
        lock (_textLock)
        {
            if (generation != _generation)
            {
                return;
            }

            _processing = true;
            _sourcePartial = "\u2026";
            _baseStatus = "Transcribing";
            _error = null;
        }

        SpeechAudio.Normalize(chunk);
        var source = new StringBuilder();
        var sourceCues = new List<SubtitleCue>();
        string? detected = null;
        bool transcriptionFailed = false;
        try
        {
            await foreach (var segment in processor.ProcessAsync(chunk, _cancel.Token))
            {
                string value = segment.Text.Trim();
                if (value.Length == 0 || (value.StartsWith('[') && value.EndsWith(']')))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(segment.Language))
                {
                    detected ??= segment.Language;
                }

                double start = chunkStart + segment.Start.TotalSeconds;
                double end = chunkStart + segment.End.TotalSeconds;
                sourceCues.AddRange(SentenceSplitter.Split(value, start, end));

                if (source.Length > 0) source.Append(' ');
                source.Append(value);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            transcriptionFailed = true;
            lock (_textLock)
            {
                if (generation == _generation)
                {
                    _error = "Transcription failed: " + ex.Message;
                }
            }

            AppLog.Error("Speech chunk transcription failed.", ex);
        }
        finally
        {
            lock (_textLock)
            {
                if (generation == _generation)
                {
                    _sourcePartial = "";
                }
            }
        }

        if (transcriptionFailed)
        {
            FinishChunk(generation);
            return;
        }

        string text = source.ToString().Trim();
        if (text.Length == 0)
        {
            FinishChunk(generation);
            return;
        }

        if (!AppendSource(text, sourceCues, detected, generation))
        {
            FinishChunk(generation);
            return;
        }

        long translationStarted = Environment.TickCount64;

        if ((_provider == "qwen" && _targetCode == TranslationLanguages.English) ||
            TranslationLanguages.MatchesSource(_targetCode, detected))
        {
            AppendTranslation(text, sourceCues, generation);
        }
        else if (_provider == "opus" && _opus != null && _targetCode is not "ja" and not "ko")
        {
            lock (_textLock)
            {
                if (generation != _generation)
                {
                    return;
                }

                _baseStatus = "Translating";
                _translatedPartial = "...";
            }

            try
            {
                string? translated = TranslationMemory.TryGet(_provider, _translationModelId, _targetCode, detected, text);
                if (translated == null)
                {
                    translated = await Task.Run(
                        () => _opus.Translate(text, detected, _targetCode, _cancel.Token),
                        _cancel.Token);
                    TranslationMemory.Store(_provider, _translationModelId, _targetCode, detected, text, translated);
                }

                AppendTranslation(translated, SentenceSplitter.Align(sourceCues, translated), generation);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (_textLock)
                {
                    if (generation == _generation)
                    {
                        _error = "Translation failed: " + ex.Message;
                    }
                }

                AppLog.Error("OPUS-MT inference failed.", ex);
            }
            finally
            {
                lock (_textLock)
                {
                    if (generation == _generation)
                    {
                        _translatedPartial = "";
                    }
                }
            }
        }
        else if (_translator != null)
        {
            lock (_textLock)
            {
                if (generation != _generation)
                {
                    return;
                }

                _baseStatus = "Translating";
                _translatedPartial = "\u2026";
            }

            try
            {
                string? translated = TranslationMemory.TryGet(_provider, _translationModelId, _targetCode, detected, text);
                if (translated == null)
                {
                    string contextSource;
                    string contextTranslation;
                    lock (_textLock)
                    {
                        contextSource = _lastContextSource;
                        contextTranslation = _lastContextTranslation;
                    }

                    translated = await TranslateTextAsync(
                        _translator,
                        text,
                        _cancel.Token,
                        partial =>
                        {
                            lock (_textLock)
                            {
                                if (generation == _generation)
                                {
                                    _translatedPartial = partial;
                                }
                            }
                        },
                        contextSource,
                        contextTranslation);
                    TranslationMemory.Store(_provider, _translationModelId, _targetCode, detected, text, translated);
                }

                AppendTranslation(translated, SentenceSplitter.Align(sourceCues, translated), generation);
                RememberContext(text, translated, generation);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (_textLock)
                {
                    if (generation == _generation)
                    {
                        _error = "Translation failed: " + ex.Message;
                    }
                }

                AppLog.Error("Offline translation inference failed.", ex);
            }
            finally
            {
                lock (_textLock)
                {
                    if (generation == _generation)
                    {
                        _translatedPartial = "";
                    }
                }
            }
        }

        FinishChunk(generation);
        long translationMs = Environment.TickCount64 - translationStarted;
        AppLog.Info($"Speech MT {text.Length} chars in {translationMs} ms ({_provider} to {_targetCode}).");
    }

    private void FinishChunk(long generation)
    {
        lock (_textLock)
        {
            if (generation == _generation)
            {
                _processing = false;
                _baseStatus = "Listening";
            }
        }
    }

    internal static async Task<string> TranslateTextAsync(
        StatelessExecutor translator,
        string text,
        CancellationToken token,
        Action<string>? onPartial = null,
        string? contextSource = null,
        string? contextTranslation = null)
    {
        await TranslationGate.WaitAsync(token);
        try
        {
            var inference = new InferenceParams
            {
                MaxTokens = Math.Clamp(text.Length * 2 + 64, 64, 512),
                SamplingPipeline = new GreedySamplingPipeline(),
                AntiPrompts = new List<string> { "<|im_end|>", "<|endoftext|>", "<|eot_id|>" },
            };

            var result = new StringBuilder();
            long lastPartial = 0;
            string input = BuildTranslationInput(text, contextSource, contextTranslation);
            await foreach (var piece in translator.InferAsync(input, inference, token))
            {
                result.Append(piece);
                if (onPartial == null)
                {
                    continue;
                }

                long now = Environment.TickCount64;
                if (now - lastPartial < 80)
                {
                    continue;
                }

                lastPartial = now;
                onPartial(StreamingPreview(result));
            }

            if (onPartial != null)
            {
                onPartial(StreamingPreview(result));
            }

            return CleanTranslation(result.ToString());
        }
        finally
        {
            TranslationGate.Release();
        }
    }

    private static string BuildTranslationInput(string text, string? contextSource, string? contextTranslation)
    {
        if (string.IsNullOrWhiteSpace(contextSource) || string.IsNullOrWhiteSpace(contextTranslation))
        {
            return text;
        }

        return "Previous source utterance:\n" + contextSource.Trim() +
               "\nPrevious translation:\n" + contextTranslation.Trim() +
               "\n\nTranslate only the new source text below. Do not repeat the previous text.\nNew source:\n" +
               text;
    }

    private void RememberContext(string source, string translation, long generation)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(translation))
        {
            return;
        }

        lock (_textLock)
        {
            if (generation != _generation)
            {
                return;
            }

            _lastContextSource = Tail(source.Trim(), 480);
            _lastContextTranslation = Tail(translation.Trim(), 960);
        }
    }

    private static string Tail(string value, int max) =>
        value.Length <= max ? value : value[^max..];

    private static string StreamingPreview(StringBuilder result)
    {
        string text = result.ToString();
        int cut = text.Length;
        foreach (string marker in new[] { "<|im_end|>", "<|endoftext|>", "<|eot_id|>" })
        {
            int index = text.IndexOf(marker, StringComparison.Ordinal);
            if (index >= 0 && index < cut) cut = index;
        }

        return text[..cut].Trim();
    }

    private static string CleanTranslation(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return text;

        foreach (string prefix in new[] { "Translation:", "Translation :", "Tradução:", "Traduccion:" })
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[prefix.Length..].TrimStart();
                break;
            }
        }

        if (text.Length >= 2 &&
            ((text[0] == '"' && text[^1] == '"') || (text[0] == '\u201C' && text[^1] == '\u201D') || (text[0] == '\u2018' && text[^1] == '\u2019')))
        {
            text = text[1..^1];
        }

        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private bool AppendSource(string text, List<SubtitleCue> cues, string? detected, long generation)
    {
        lock (_textLock)
        {
            if (generation != _generation)
            {
                return false;
            }

            if (_sourceTextBuilder.Length > 0) _sourceTextBuilder.Append(' ');
            _sourceTextBuilder.Append(text);
            _sourceTextDirty = true;
            if (cues.Count > 0)
            {
                _sourceCues.AddRange(cues);
            }

            if (!string.IsNullOrWhiteSpace(detected))
            {
                _detectedLanguage = detected;
            }

            return true;
        }
    }

    private void AppendTranslation(string text, List<SubtitleCue> cues, long generation)
    {
        text = text.Trim();
        if (text.Length == 0) return;

        lock (_textLock)
        {
            if (generation != _generation)
            {
                return;
            }

            if (_translatedTextBuilder.Length > 0) _translatedTextBuilder.Append(' ');
            _translatedTextBuilder.Append(text);
            _translatedTextDirty = true;
            if (cues.Count > 0)
            {
                _translatedCues.AddRange(cues);
            }

            _translatedPartial = "";
        }
    }

    private void SetStatus(string status)
    {
        lock (_textLock) _baseStatus = status;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cancel.Cancel();

        // A large model probe can outlive the UI removal. Do not block the UI
        // waiting for native inference to unwind; release the token when the
        // worker actually exits.
        _ = _worker.ContinueWith(
            _ => _cancel.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}

internal static class TranslationRegistry
{
    private static readonly object Lock = new();
    private static readonly Dictionary<int, TranslationSession> Sessions = new();

    public static void Ensure(
        int tapId,
        string speechModelId,
        string translationModelId,
        string targetCode,
        string translationProvider = "qwen")
    {
        if (tapId <= 0 || string.IsNullOrWhiteSpace(speechModelId))
        {
            return;
        }

        targetCode = TranslationLanguages.Normalize(targetCode);
        TranslationSession? previous = null;
        lock (Lock)
        {
            if (Sessions.TryGetValue(tapId, out var current))
            {
                if (string.Equals(current.SpeechModelId, speechModelId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(current.TranslationModelId, translationModelId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(current.TargetCode, targetCode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(current.Provider, translationProvider, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                previous = current;
                Sessions.Remove(tapId);
            }
        }

        Replace(tapId, speechModelId, translationModelId, targetCode, translationProvider, previous);
    }

    private static void Replace(
        int tapId,
        string speechModelId,
        string translationModelId,
        string targetCode,
        string translationProvider,
        TranslationSession? previous)
    {
        // Cancel the old reader first; this call never blocks the dispatcher.
        previous?.Dispose();
        TranscriptionProcessor.ClearTap(tapId);

        lock (Lock)
        {
            if (!Sessions.ContainsKey(tapId))
            {
                Sessions[tapId] = new TranslationSession(
                    tapId, speechModelId, translationModelId, targetCode, translationProvider,
                    previous?.Completion);
            }
        }
    }

    public static TranslationSnapshot? Snapshot(int tapId, bool includeCues = false)
    {
        lock (Lock)
        {
            return Sessions.TryGetValue(tapId, out var session) ? session.Snapshot(includeCues) : null;
        }
    }

    public static void Clear(int tapId)
    {
        lock (Lock)
        {
            if (Sessions.TryGetValue(tapId, out var session)) session.Clear();
        }

        TranscriptionProcessor.ClearTap(tapId);
    }

    public static void Restart(
        int tapId,
        string speechModelId,
        string translationModelId,
        string targetCode,
        string translationProvider = "qwen")
    {
        TranslationSession? previous;
        lock (Lock)
        {
            Sessions.Remove(tapId, out previous);
        }

        Replace(tapId, speechModelId, translationModelId, targetCode, translationProvider, previous);
    }

    public static void Stop(int tapId)
    {
        TranslationSession? session;
        lock (Lock)
        {
            if (!Sessions.Remove(tapId, out session)) return;
        }

        session.Dispose();
    }

    public static void StopAll()
    {
        List<TranslationSession> sessions;
        lock (Lock)
        {
            sessions = Sessions.Values.ToList();
            Sessions.Clear();
        }

        foreach (var session in sessions) session.Dispose();
    }

    public static Task StopSpeechModel(string modelId)
    {
        List<TranslationSession> sessions;
        lock (Lock)
        {
            var matches = Sessions
                .Where(pair => string.Equals(pair.Value.SpeechModelId, modelId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            sessions = matches.Select(pair => pair.Value).ToList();
            foreach (var pair in matches) Sessions.Remove(pair.Key);
        }

        foreach (var session in sessions) session.Dispose();
        return Task.WhenAll(sessions.Select(session => session.Completion));
    }

    public static Task StopTranslationModel(string modelId)
    {
        List<TranslationSession> sessions;
        lock (Lock)
        {
            var matches = Sessions
                .Where(pair => string.Equals(pair.Value.TranslationModelId, modelId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            sessions = matches.Select(pair => pair.Value).ToList();
            foreach (var pair in matches) Sessions.Remove(pair.Key);
        }

        foreach (var session in sessions) session.Dispose();
        return Task.WhenAll(sessions.Select(session => session.Completion));
    }
}
