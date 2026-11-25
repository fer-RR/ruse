using System.IO;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using Microsoft.ML.OnnxRuntime;
using PiperSharp;
using PiperSharp.Models;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal interface IStreamingTtsProvider : IAsyncDisposable
{
    Task StreamAsync(string text, float speed, int voice, Action<float[], int> onSamples, CancellationToken token);
}

internal static class StreamingTtsProviders
{
    public static IStreamingTtsProvider Create(string modelId) =>
        TtsModels.Find(modelId)?.Family == "piper"
            ? new PiperStreamingProvider()
            : new KokoroStreamingProvider();

    public static bool IsInstalled(string modelId) =>
        TtsModels.Find(modelId)?.Family == "piper"
            ? PiperStreamingProvider.IsInstalled
            : KokoroStreamingProvider.IsInstalled;

    public static Task DownloadAsync(string modelId, IProgress<TtsModelProgress>? progress, CancellationToken token) =>
        TtsModels.Find(modelId)?.Family == "piper"
            ? PiperStreamingProvider.DownloadAsync(progress, token)
            : KokoroStreamingProvider.DownloadAsync(progress, token);

    public static Task DeleteAsync(string modelId) =>
        TtsModels.Find(modelId)?.Family == "piper"
            ? PiperStreamingProvider.DeleteAsync()
            : KokoroStreamingProvider.DeleteAsync();

    public static long InstalledSize(string modelId) =>
        TtsModels.Find(modelId)?.Family == "piper"
            ? PiperStreamingProvider.InstalledSize
            : KokoroStreamingProvider.InstalledSize;

    /// <summary>Loads a selected streaming voice before the first utterance.</summary>
    public static async Task PrewarmAsync(string modelId, CancellationToken token)
    {
        string? family = TtsModels.Find(modelId)?.Family;
        if (family is not ("kokoro-sharp" or "piper" or "supertonic") || !TtsModels.IsInstalled(modelId))
        {
            return;
        }

        try
        {
            if (family == "piper")
            {
                await PiperStreamingProvider.PrewarmAsync(token).ConfigureAwait(false);
            }
            else if (family == "kokoro-sharp")
            {
                await KokoroStreamingProvider.PrewarmAsync(token).ConfigureAwait(false);
            }
            else
            {
                await TtsSynthesis.WarmAsync(modelId, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warning("TTS prewarm failed: " + ex.Message);
        }
    }
}

internal sealed class KokoroStreamingProvider : IStreamingTtsProvider
{
    private const int SampleRate = 24000;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly object Sync = new();
    private static KokoroWavSynthesizer? _synthesizer;
    private static bool _verified;
    private static int _active;
    private static bool _deletePending;

    private const string ModelSha256 = "0cfd5e79aab70a3d8c1a57dc639835110ddb32c9f5ff4fdd1f4db202ea43bb05";

    public static string Root => Path.Combine(ModelStorage.Root, "kokoro-streaming");
    public static string ModelPath => Path.Combine(Root, "kokoro.onnx");
    public static bool IsInstalled => File.Exists(ModelPath);

    public static long InstalledSize
    {
        get
        {
            try { return File.Exists(ModelPath) ? new FileInfo(ModelPath).Length : 0; }
            catch { return 0; }
        }
    }

    public static async Task DownloadAsync(IProgress<TtsModelProgress>? progress, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (Sync)
            {
                if (_deletePending)
                {
                    throw new InvalidOperationException("The Kokoro model is being deleted.");
                }
            }

            if (IsInstalled) return;
            ModelPreflight.Check(Root, 340, diskMultiplier: 2.0);
            Directory.CreateDirectory(Root);
            string downloaded = await KokoroLoader.DownloadModelAsync(KModel.float32, value =>
                progress?.Report(new TtsModelProgress("kokoro-streaming", "downloading", value, "")))
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            string source = Path.GetFullPath(downloaded);
            if (!string.Equals(source, ModelPath, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(source, ModelPath, overwrite: true);
            }

            ModelIntegrity.Verify(
                await ModelIntegrity.ComputeFileSha256Async(ModelPath, token).ConfigureAwait(false),
                ModelSha256, "Kokoro model");
            _verified = true;
            progress?.Report(new TtsModelProgress("kokoro-streaming", "done", 1, ""));
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task DeleteAsync()
    {
        lock (Sync)
        {
            _deletePending = true;
        }

        bool stillActive = true;
        for (int attempt = 0; attempt < 100; attempt++)
        {
            lock (Sync)
            {
                stillActive = _active > 0;
            }

            if (!stillActive)
            {
                break;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }

        if (stillActive)
        {
            lock (Sync)
            {
                _deletePending = false;
            }

            throw new InvalidOperationException("Kokoro is still being used by active speech. Stop speech and try again.");
        }

        if (!await Gate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
        {
            lock (Sync)
            {
                _deletePending = false;
            }

            throw new InvalidOperationException("The Kokoro model is busy downloading. Cancel the download and try again.");
        }

        try
        {
            KokoroWavSynthesizer? old;
            lock (Sync)
            {
                old = _synthesizer;
                _synthesizer = null;
                _deletePending = false;
            }

            (old as IDisposable)?.Dispose();
            _verified = false;
            if (!DeleteModelFiles())
            {
                throw new IOException("The Kokoro model files could not be removed. Close Ruse and try again.");
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private static bool DeleteModelFiles()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, true);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ReleaseIfIdle()
    {
        KokoroWavSynthesizer? old = null;
        lock (Sync)
        {
            if (_active == 0 && _deletePending)
            {
                old = _synthesizer;
                _synthesizer = null;
            }
        }

        (old as IDisposable)?.Dispose();
    }

    public static async Task PrewarmAsync(CancellationToken token) =>
        await EnsureAsync(token).ConfigureAwait(false);

    private static async Task<KokoroWavSynthesizer> EnsureAsync(CancellationToken token)
    {
        if (_synthesizer != null) return _synthesizer;
        if (!IsInstalled)
        {
            await DownloadAsync(null, token).ConfigureAwait(false);
        }
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (Sync)
            {
                if (_deletePending)
                {
                    throw new OperationCanceledException("The Kokoro model is being deleted.");
                }
            }

            if (!IsInstalled)
            {
                throw new OperationCanceledException("The Kokoro model is no longer installed.");
            }

            if (_synthesizer == null)
            {
                if (!_verified)
                {
                    ModelIntegrity.Verify(
                        await ModelIntegrity.ComputeFileSha256Async(ModelPath, token).ConfigureAwait(false),
                        ModelSha256, "Kokoro model");
                    _verified = true;
                }

                var options = new SessionOptions
                {
                    InterOpNumThreads = 1,
                    IntraOpNumThreads = Math.Clamp(SpeechLatencySettings.SpeechThreads, 1, 4),
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                };
                _synthesizer = KokoroWavSynthesizer.LoadModel(ModelPath, options);
            }
            return _synthesizer;
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task StreamAsync(string text, float speed, int voice, Action<float[], int> onSamples, CancellationToken token)
    {
        lock (Sync)
        {
            if (_deletePending)
            {
                throw new OperationCanceledException("The Kokoro model is being deleted.");
            }

            _active++;
        }

        try
        {
            var synthesizer = await EnsureAsync(token).ConfigureAwait(false);
            string[] names = TtsModels.KokoroStreamingVoices;
            KokoroVoice? selected = voice >= 0 && voice < names.Length ? KokoroVoiceManager.GetVoice(names[voice]) : null;
            if (selected == null)
            {
                var voices = KokoroVoiceManager.Voices;
                if (voices.Count > 0) selected = voices[Math.Clamp(voice, 0, voices.Count - 1)];
            }
            if (selected == null) throw new InvalidOperationException("Kokoro has no voices installed.");

            var converter = new MonoToStereo48k(SampleRate, onSamples);
            var config = new KokoroTTSPipelineConfig { Speed = Math.Clamp(speed, 0.5f, 2f), PreprocessText = true };
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool canceled = false;
            synthesizer.Synthesize(text, selected, samples =>
            {
                if (canceled || token.IsCancellationRequested)
                {
                    canceled = true;
                    return;
                }

                converter.Push(samples);
            }, () => done.TrySetResult(true), config);
            try
            {
                await done.Task.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
                throw;
            }

            if (!canceled && !token.IsCancellationRequested)
            {
                converter.Flush();
            }
        }
        finally
        {
            lock (Sync)
            {
                _active--;
            }

            ReleaseIfIdle();
        }
    }

    private static void PushPcm16(byte[] buffer, int length, MonoToStereo48k converter)
    {
        int count = Math.Max(0, length / 2);
        var samples = new float[count];
        for (int index = 0; index < count; index++)
        {
            samples[index] = (short)(buffer[index * 2] | (buffer[index * 2 + 1] << 8)) / 32768f;
        }
        converter.Push(samples);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
internal sealed class PiperStreamingProvider : IStreamingTtsProvider
{
    private const string VoiceKey = "en_US-lessac-medium";
    private const string PiperVersion = "2023.11.14-2";
    private const string PiperZipSha256 = "f3c58906402b24f3a96d92145f58acba6d86c9b5db896d207f78dc80811efcea";
    private const string VoiceOnnxSha256 = "5efe09e69902187827af646e1a6e9d269dee769f9877d17b16b1b46eeaaf019f";
    private const string VoiceJsonSha256 = "efe19c417bed055f2d69908248c6ba650fa135bc868b0e6abb3da181dab690a0";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly object ActiveSync = new();
    private static readonly HashSet<PiperWaveProvider> Active = new();
    private static readonly System.Reflection.FieldInfo? ProcessField =
        typeof(PiperWaveProvider).GetField("_process",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    private static string? _piperDirectory;
    private static VoiceModel? _voice;
    private static bool _verified;
    private static bool _deleting;

    private static void Release(PiperWaveProvider wave)
    {
        try
        {
            if (ProcessField?.GetValue(wave) is System.Diagnostics.Process process)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }

                process.Dispose();
            }
        }
        catch
        {
        }
    }

    public static string Root => Path.Combine(ModelStorage.Root, "piper");
    public static bool IsInstalled => File.Exists(Path.Combine(Root, ".installed"));

    public static long InstalledSize
    {
        get
        {
            if (!Directory.Exists(Root)) return 0;
            try
            {
                return Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
                    .Sum(file => new FileInfo(file).Length);
            }
            catch
            {
                return 0;
            }
        }
    }

    public static async Task DownloadAsync(IProgress<TtsModelProgress>? progress, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (IsInstalled) return;
            ModelPreflight.Check(Root, 120, diskMultiplier: 2.0);
            Directory.CreateDirectory(Root);
            progress?.Report(new TtsModelProgress("piper-en-us", "downloading", 0, ""));
            string archive = Path.Combine(Root, "piper.zip");
            using (var input = await PiperDownloader.DownloadPiper(PiperVersion).ConfigureAwait(false))
            {
                await using var output = File.Create(archive);
                await input.CopyToAsync(output, token).ConfigureAwait(false);
            }

            ModelIntegrity.Verify(
                await ModelIntegrity.ComputeFileSha256Async(archive, token).ConfigureAwait(false),
                PiperZipSha256, "Piper executable");
            SafeZip.ExtractToDirectory(archive, Root, token);
            try { File.Delete(archive); } catch { }

            var model = await PiperDownloader.GetModelByKey(VoiceKey).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The Piper voice could not be downloaded.");
            await model.DownloadModel(Root).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            VerifyVoice(model);
            _voice = model;
            _verified = true;
            File.WriteAllText(Path.Combine(Root, ".installed"), "1");
            progress?.Report(new TtsModelProgress("piper-en-us", "done", 100, ""));
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task DeleteAsync()
    {
        if (!await Gate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The Piper model is busy downloading. Cancel the download and try again.");
        }

        try
        {
            DeleteCore();
        }
        finally
        {
            Gate.Release();
        }
    }

    private static void DeleteCore()
    {
        PiperWaveProvider[] active;
        lock (ActiveSync)
        {
            _deleting = true;
            active = Active.ToArray();
            Active.Clear();
        }

        foreach (var wave in active)
        {
            Release(wave);
        }

        try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch { }
        _piperDirectory = null;
        _voice = null;
        _verified = false;
        lock (ActiveSync)
        {
            _deleting = false;
        }
    }

    public static async Task PrewarmAsync(CancellationToken token) =>
        await EnsureAsync(token).ConfigureAwait(false);

    private static async Task<(string Directory, VoiceModel Voice)> EnsureAsync(CancellationToken token)
    {
        if (!IsInstalled)
        {
            await DownloadAsync(null, token).ConfigureAwait(false);
        }
        if (_voice == null)
        {
            _voice = await PiperDownloader.GetModelByKey(VoiceKey).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The Piper voice is not installed.");
            _voice.ModelLocation = Path.Combine(Root, VoiceKey);
        }

        if (!_verified)
        {
            VerifyVoice(_voice);
            _verified = true;
        }

        _piperDirectory ??= Directory.EnumerateDirectories(Root).FirstOrDefault(path => File.Exists(Path.Combine(path, "piper.exe")))
            ?? Root;
        return (_piperDirectory, _voice);
    }

    private static void VerifyVoice(VoiceModel model)
    {
        string directory = model.ModelLocation ?? Path.Combine(Root, VoiceKey);
        ModelIntegrity.Verify(
            ModelIntegrity.ComputeFileSha256Async(Path.Combine(directory, VoiceKey + ".onnx")).GetAwaiter().GetResult(),
            VoiceOnnxSha256, "Piper voice");
        ModelIntegrity.Verify(
            ModelIntegrity.ComputeFileSha256Async(Path.Combine(directory, VoiceKey + ".onnx.json")).GetAwaiter().GetResult(),
            VoiceJsonSha256, "Piper voice configuration");
    }

    public async Task StreamAsync(string text, float speed, int voice, Action<float[], int> onSamples, CancellationToken token)
    {
        var (directory, model) = await EnsureAsync(token).ConfigureAwait(false);
        string executable = Path.Combine(directory, "piper.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("The Piper executable is missing.", executable);
        var wave = new PiperWaveProvider(new PiperConfiguration
        {
            ExecutableLocation = executable,
            WorkingDirectory = directory,
            Model = model,
            SpeakingRate = Math.Clamp(speed, 0.5f, 2f),
        });
        lock (ActiveSync)
        {
            if (_deleting)
            {
                Release(wave);
                throw new OperationCanceledException("The Piper model is being deleted.");
            }

            Active.Add(wave);
        }

        try
        {
            wave.Start();
            var converter = new MonoToStereo48k(wave.WaveFormat.SampleRate, onSamples);
            var infer = wave.InferPlayback(text, token);
            var wait = wave.WaitForExit(token);
            var buffer = new byte[4096];
            while (!wait.IsCompleted)
            {
                token.ThrowIfCancellationRequested();
                int read = wave.Read(buffer, 0, buffer.Length);
                if (read > 0) PushPcm16(buffer, read, converter);
                else await Task.Delay(5, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();

            int tail;
            while ((tail = wave.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                PushPcm16(buffer, tail, converter);
            }

            await infer.ConfigureAwait(false);
            await wait.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            converter.Flush();
        }
        finally
        {
            lock (ActiveSync)
            {
                Active.Remove(wave);
            }

            Release(wave);
        }
    }

    private static void PushPcm16(byte[] buffer, int length, MonoToStereo48k converter)
    {
        int count = Math.Max(0, length / 2);
        var samples = new float[count];
        for (int index = 0; index < count; index++)
        {
            samples[index] = (short)(buffer[index * 2] | (buffer[index * 2 + 1] << 8)) / 32768f;
        }
        converter.Push(samples);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class MonoToStereo48k
{
    private readonly int _sourceRate;
    private readonly Action<float[], int> _emit;
    private readonly FormatConverter _converter;
    private readonly List<float> _converted = new();
    private long _inputFrames;
    private long _emittedFrames;

    public MonoToStereo48k(int sourceRate, Action<float[], int> emit)
    {
        _sourceRate = Math.Max(1, sourceRate);
        _emit = emit;
        _converter = new FormatConverter(1, _sourceRate);
    }

    public void Push(ReadOnlySpan<float> input)
    {
        if (input.IsEmpty) return;
        _inputFrames += input.Length;
        _converted.Clear();
        _converter.Convert(input, _converted);
        Emit(_converted, ExpectedFrames());
    }

    public void Flush()
    {
        long expected = ExpectedFrames();
        if (_emittedFrames >= expected) return;
        var silence = new float[256];
        for (int guard = 0; guard < 64 && _emittedFrames < expected; guard++)
        {
            _converted.Clear();
            _converter.Convert(silence, _converted);
            if (_converted.Count == 0) break;
            Emit(_converted, expected);
        }
    }

    private long ExpectedFrames() =>
        (long)Math.Round(_inputFrames * (double)FormatConverter.TargetSampleRate / _sourceRate);

    private void Emit(List<float> samples, long expected)
    {
        long remaining = expected - _emittedFrames;
        if (remaining <= 0) return;
        int frames = Math.Min(samples.Count / 2, (int)Math.Min(remaining, int.MaxValue));
        if (frames <= 0) return;
        var output = new float[frames * 2];
        samples.CopyTo(0, output, 0, frames * 2);
        _emittedFrames += frames;
        _emit(output, frames);
    }
}
