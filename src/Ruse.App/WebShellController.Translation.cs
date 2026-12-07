using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void SetTranslatorTarget(string id, string target)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() != true)
        {
            return;
        }

        string code = TranslationLanguages.Normalize(target);
        ApplyTranslatorSettings(entry, entry.TranslatorModel, code);
        var language = TranslationLanguages.Find(code);
        SetStatus($"{entry.Title}: translating to {language?.Label ?? code}.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetTranslatorModel(string id, string modelId)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() != true)
        {
            return;
        }

        if (!TranslationModels.IsInstalled(modelId))
        {
            SetStatus("That translation model is not installed.", isError: true);
            return;
        }

        ApplyTranslatorSettings(entry, modelId, entry.TranslatorTarget);
        SetStatus($"{entry.Title}: using {TranslationModels.Find(modelId)?.Name ?? modelId}.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private async void DownloadTranslationModel(string modelId)
    {
        var model = TranslationModels.Find(modelId);
        if (model == null) return;
        if (_translationDownloadCancel != null)
        {
            SetStatus("Another translation model is already downloading.", isError: true);
            return;
        }

        var cancel = new CancellationTokenSource();
        _translationDownloadCancel = cancel;
        var progress = new Progress<TranslationModelProgress>(PublishTranslationProgress);
        try
        {
            await TranslationModels.DownloadAsync(modelId, progress, cancel.Token);
            TranslationModelProbe.Clear();
            if (string.IsNullOrEmpty(TranslationModels.Resolve(_settings.TranslatorModel)))
            {
                _settings.TranslatorModel = modelId;
                _settings.Save();
            }

            foreach (var entry in _nodes.Values.Where(entry =>
                         entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true &&
                         (string.IsNullOrEmpty(entry.TranslatorModel) ||
                          string.Equals(entry.TranslatorModel, modelId, StringComparison.OrdinalIgnoreCase))))
            {
                ApplyTranslatorSettings(entry, modelId, entry.TranslatorTarget);
            }

            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{model.Name} installed.");
        }
        catch (OperationCanceledException)
        {
            SetStatus($"{model.Name} download cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"{model.Name} download failed: {ex.Message}", isError: true);
        }
        finally
        {
            _translationDownloadCancel = null;
            cancel.Dispose();
            PublishSettings();
        }
    }

    private async void DownloadOpusTranslationModel(string modelId)
    {
        var model = OpusTranslationModels.Find(modelId);
        if (model == null) return;
        if (_translationDownloadCancel != null)
        {
            SetStatus("Another translation model is already downloading.", isError: true);
            return;
        }

        var cancel = new CancellationTokenSource();
        _translationDownloadCancel = cancel;
        var progress = new Progress<TranslationModelProgress>(PublishTranslationProgress);
        try
        {
            await OpusTranslationModels.DownloadAsync(modelId, progress, cancel.Token);
            RestartTranslationNodes();
            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{model.Name} installed.");
        }
        catch (OperationCanceledException)
        {
            SetStatus($"{model.Name} download cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"{model.Name} download failed: {ex.Message}", isError: true);
        }
        finally
        {
            _translationDownloadCancel = null;
            cancel.Dispose();
            PublishSettings();
        }
    }

    private async void DeleteOpusTranslationModel(string modelId)
    {
        var model = OpusTranslationModels.Find(modelId);
        if (model == null) return;
        try
        {
            if (_translationDownload is { } download &&
                string.Equals(download.ModelId, "opus:" + modelId, StringComparison.OrdinalIgnoreCase))
            {
                _translationDownloadCancel?.Cancel();
            }

            OpusMtEngine.Drop(modelId);
            await OpusTranslationModels.DeleteAsync(modelId).ConfigureAwait(true);
            RestartTranslationNodes();
            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{model.Name} removed.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not remove {model.Name}: {ex.Message}", isError: true);
            AppLog.Error($"Could not delete OPUS-MT model '{modelId}'.", ex);
        }
    }

    private void RestartTranslationNodes()
    {
        foreach (var entry in _nodes.Values.Where(entry =>
                     entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true))
        {
            ApplyTranslatorSettings(entry, entry.TranslatorModel, entry.TranslatorTarget);
        }
    }

    private void CancelTranslationDownload()
    {
        _translationDownloadCancel?.Cancel();
    }

    private void PublishTranslationProgress(TranslationModelProgress progress)
    {
        _translationDownload = progress;
        long now = Environment.TickCount64;
        if (progress.Phase is "done" or "error" or "cancelled" || now - _lastTranslationPublish >= 150)
        {
            _lastTranslationPublish = now;
            PublishSettings();
        }

        if (progress.Phase is "done" or "error" or "cancelled")
        {
            SetStatus(progress.Message, isError: progress.Phase == "error");
        }
        else if (now - _lastTranslationStatus >= 1000)
        {
            _lastTranslationStatus = now;
            SetStatus(progress.Message);
        }
    }

    private async void DeleteTranslationModel(string modelId)
    {
        var model = TranslationModels.Find(modelId);
        if (model == null) return;

        try
        {
            if (_translationDownload is { } download &&
                string.Equals(download.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
            {
                _translationDownloadCancel?.Cancel();
            }

            Task stopped = TranslationRegistry.StopTranslationModel(modelId);
            // Let cancelled workers release the native model before deleting it.
            await Task.WhenAny(stopped, Task.Delay(5000)).ConfigureAwait(true);
            TranslationModelCache.Drop(modelId);
            await TranslationModels.DeleteAsync(modelId).ConfigureAwait(true);
            TranslationModelProbe.Clear();

            string fallback = TranslationModels.Resolve(
                string.Equals(_settings.TranslatorModel, modelId, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : _settings.TranslatorModel);
            if (string.Equals(_settings.TranslatorModel, modelId, StringComparison.OrdinalIgnoreCase))
            {
                _settings.TranslatorModel = fallback;
                _settings.Save();
            }

            foreach (var entry in _nodes.Values.Where(entry =>
                         entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true &&
                         string.Equals(entry.TranslatorModel, modelId, StringComparison.OrdinalIgnoreCase)))
            {
                ApplyTranslatorSettings(entry, fallback, entry.TranslatorTarget);
            }

            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{model.Name} removed.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not remove {model.Name}: {ex.Message}", isError: true);
            AppLog.Error($"Could not delete translation model '{modelId}'.", ex);
        }
    }

    private void ClearTranslation(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
        {
            TranslationRegistry.Clear(translator.TapId);
        }

        SetStatus($"{entry.Title}: translation cleared.");
        PublishTelemetry(force: true);
    }

    private void RestartTranslation(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        string speechModel = TranscriptionModels.ResolveMultilingual(
            string.IsNullOrEmpty(entry.TranscriberModel)
                ? _settings.TranscriberModel
                : entry.TranscriberModel);
        string translationModel = string.IsNullOrEmpty(entry.TranslatorModel)
            ? TranslationModels.Resolve(_settings.TranslatorModel)
            : entry.TranslatorModel;
        string target = TranslationLanguages.Normalize(entry.TranslatorTarget);

        if (string.IsNullOrEmpty(speechModel))
        {
            SetStatus("Install a multilingual speech model before retrying.", isError: true);
            return;
        }

        if (TranslationLanguages.NeedsModel(target) &&
            _settings.TranslationProvider != "opus" &&
            string.IsNullOrEmpty(translationModel))
        {
            SetStatus("Install a translation model before retrying.", isError: true);
            return;
        }

        entry.TranscriberModel = speechModel;
        entry.TranslatorModel = TranslationLanguages.NeedsModel(target) ? translationModel : null;
        ModelProbe.Invalidate(TranscriptionModels.GetInstalledPath(speechModel));
        TranslationModelProbe.Invalidate(TranslationModels.GetInstalledPath(translationModel));
        foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
        {
            TranslationRegistry.Restart(
                translator.TapId,
                speechModel,
                entry.TranslatorModel ?? "",
                target,
                _settings.TranslationProvider);
        }

        SetStatus($"{entry.Title}: translation restarted.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ExportTranslation(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        var translator = entry.Modifier.Processors.OfType<TranslatorProcessor>().FirstOrDefault();
        if (translator == null) return;

        var snapshot = TranslationRegistry.Snapshot(translator.TapId, includeCues: true);
        string source = snapshot?.SourceText?.Trim() ?? "";
        string translated = snapshot?.TranslatedText?.Trim() ?? "";
        if (source.Length == 0 && translated.Length == 0)
        {
            SetStatus("There is no translation to export yet.", isError: true);
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export translation",
            Filter = "SubRip subtitles (*.srt)|*.srt|WebVTT subtitles (*.vtt)|*.vtt|Text file (*.txt)|*.txt|All files (*.*)|*.*",
            FileName = SanitizeFileName(entry.Title) + ".srt",
            DefaultExt = "srt",
            AddExtension = true,
            FilterIndex = 1,
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Exports),
        };
        if (dialog.ShowDialog(_window) != true) return;

        int filter = dialog.FilterIndex;
        string extension = filter switch
        {
            1 => ".srt",
            2 => ".vtt",
            3 => ".txt",
            _ => Path.GetExtension(dialog.FileName).ToLowerInvariant(),
        };
        string path = filter is 1 or 2 or 3
            ? Path.ChangeExtension(dialog.FileName, extension)
            : dialog.FileName;
        if (extension is ".srt" or ".vtt")
        {
            if (translated.Length == 0)
            {
                SetStatus("There is no translated text to export yet.", isError: true);
                return;
            }

            var cues = snapshot?.TranslatedSegments is { Count: > 0 } segments
                ? segments
                : new[] { new SubtitleCue(0, 1, translated) };
            File.WriteAllText(path,
                extension == ".vtt" ? SubtitleExporter.Vtt(cues) : SubtitleExporter.Srt(cues));
        }
        else
        {
            string targetLabel = TranslationLanguages.Find(entry.TranslatorTarget)?.Label ?? entry.TranslatorTarget ?? "";
            File.WriteAllText(path,
                $"{entry.Title}{Environment.NewLine}" +
                $"{DateTime.Now:yyyy-MM-dd HH:mm}{Environment.NewLine}{Environment.NewLine}" +
                $"Original{Environment.NewLine}{source}{Environment.NewLine}{Environment.NewLine}" +
                $"{targetLabel}{Environment.NewLine}{translated}{Environment.NewLine}");
        }

        SetStatus($"Translation saved: {Path.GetFileName(path)}");
    }

    private void OpenTranslationModelsFolder()
    {
        try
        {
            Directory.CreateDirectory(TranslationModels.Root);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = TranslationModels.Root,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetStatus("Could not open the translation models folder: " + ex.Message, isError: true);
        }
    }

}
