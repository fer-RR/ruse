using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    /// <summary>Reopens speech sessions so a backend change takes effect immediately.</summary>
    private void RestartSpeechSessions()
    {
        foreach (var entry in _nodes.Values)
        {
            if (entry.Modifier == null)
            {
                continue;
            }

            foreach (var transcriber in entry.Modifier.Processors.OfType<TranscriptionProcessor>())
            {
                if (!string.IsNullOrEmpty(entry.TranscriberModel))
                {
                    TranscriptionRegistry.Restart(transcriber.TapId, entry.TranscriberModel);
                }
                else
                {
                    TranscriptionRegistry.Stop(transcriber.TapId);
                }
            }

            foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
            {
                if (!string.IsNullOrEmpty(entry.TranscriberModel))
                {
                    TranslationRegistry.Restart(
                        translator.TapId,
                        entry.TranscriberModel,
                        entry.TranslatorModel ?? "",
                        entry.TranslatorTarget ?? TranslationLanguages.DefaultCode,
                        _settings.TranslationProvider);
                }
                else
                {
                    TranslationRegistry.Stop(translator.TapId);
                }
            }
        }
    }

    private void ApplyTranscriberModel(NodeEntry entry, string? modelId)
    {
        if (entry.Modifier == null)
        {
            return;
        }

        bool hasTranslator = entry.Modifier.Processors.OfType<TranslatorProcessor>().Any();
        string? translatorSpeechModel = hasTranslator
            ? TranscriptionModels.ResolveMultilingual(modelId)
            : null;
        entry.TranscriberModel = hasTranslator ? translatorSpeechModel : modelId;
        foreach (var transcriber in entry.Modifier.Processors.OfType<TranscriptionProcessor>())
        {
            if (!string.IsNullOrEmpty(modelId))
            {
                TranscriptionRegistry.Restart(transcriber.TapId, modelId);
            }
            else
            {
                TranscriptionRegistry.Stop(transcriber.TapId);
            }
        }

        foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
        {
            if (!string.IsNullOrEmpty(translatorSpeechModel))
            {
                TranslationRegistry.Restart(
                    translator.TapId,
                    translatorSpeechModel,
                    entry.TranslatorModel ?? "",
                    entry.TranslatorTarget ?? TranslationLanguages.DefaultCode,
                    _settings.TranslationProvider);
            }
            else
            {
                TranslationRegistry.Stop(translator.TapId);
            }
        }
    }

    private void ApplyTranslatorSettings(NodeEntry entry, string? translationModel, string? target)
    {
        if (entry.Modifier == null)
        {
            return;
        }

        entry.TranslatorTarget = TranslationLanguages.Normalize(target);
        entry.TranslatorModel = TranslationLanguages.NeedsModel(entry.TranslatorTarget)
            ? TranslationModels.Resolve(translationModel)
            : null;
        string speechModel = TranscriptionModels.ResolveMultilingual(entry.TranscriberModel);
        entry.TranscriberModel = string.IsNullOrEmpty(speechModel) ? null : speechModel;

        foreach (var translator in entry.Modifier.Processors.OfType<TranslatorProcessor>())
        {
            if (!string.IsNullOrEmpty(speechModel))
            {
                TranslationRegistry.Restart(
                    translator.TapId,
                    speechModel,
                    entry.TranslatorModel ?? "",
                    entry.TranslatorTarget,
                    _settings.TranslationProvider);
            }
            else
            {
                TranslationRegistry.Stop(translator.TapId);
            }
        }

        RestartTranslatorText(entry);
    }

    private void SetTranscriberModel(string id, string modelId)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<TranscriptionProcessor>().Any() != true)
        {
            return;
        }

        if (!TranscriptionModels.IsInstalled(modelId))
        {
            SetStatus("That speech model is not installed.", isError: true);
            return;
        }

        ApplyTranscriberModel(entry, modelId);
        SetStatus($"{entry.Title}: using {TranscriptionModels.Find(modelId)?.Name ?? modelId}.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private async void DownloadTranscriberModel(string modelId)
    {
        var model = TranscriptionModels.Find(modelId);
        if (model == null) return;
        if (_modelDownloadCancel != null)
        {
            SetStatus("Another speech model is already downloading.", isError: true);
            return;
        }

        var cancel = new CancellationTokenSource();
        _modelDownloadCancel = cancel;
        var progress = new Progress<TranscriberModelProgress>(PublishModelProgress);
        try
        {
            await TranscriptionModels.DownloadAsync(modelId, progress, cancel.Token);
            ModelProbe.Clear();
            if (string.IsNullOrEmpty(TranscriptionModels.Resolve(_settings.TranscriberModel)))
            {
                _settings.TranscriberModel = modelId;
                _settings.Save();
            }

            foreach (var entry in _nodes.Values.Where(entry =>
                         (entry.Modifier?.Processors.OfType<TranscriptionProcessor>().Any() == true ||
                          entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true) &&
                         (string.IsNullOrEmpty(entry.TranscriberModel) ||
                          string.Equals(entry.TranscriberModel, modelId, StringComparison.OrdinalIgnoreCase))))
            {
                ApplyTranscriberModel(entry, modelId);
            }

            bool otherNodes = _nodes.Values.Any(entry =>
                entry.Modifier?.Processors.OfType<TranscriptionProcessor>().Any() == true &&
                !string.Equals(entry.TranscriberModel, modelId, StringComparison.OrdinalIgnoreCase));

            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus(otherNodes
                ? $"{model.Name} installed. Select it in the Transcriber node to use it."
                : $"{model.Name} installed.");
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
            _modelDownloadCancel = null;
            cancel.Dispose();
            PublishSettings();
        }
    }

    private void CancelTranscriberDownload()
    {
        _modelDownloadCancel?.Cancel();
    }

    private void PublishModelProgress(TranscriberModelProgress progress)
    {
        _modelDownload = progress;
        long now = Environment.TickCount64;
        if (progress.Phase is "done" or "error" or "cancelled" || now - _lastModelPublish >= 150)
        {
            _lastModelPublish = now;
            PublishSettings();
        }

        if (progress.Phase is "done" or "error" or "cancelled")
        {
            SetStatus(progress.Message, isError: progress.Phase == "error");
        }
        else if (now - _lastModelStatus >= 1000)
        {
            _lastModelStatus = now;
            SetStatus(progress.Message);
        }
    }

    private async void DeleteTranscriberModel(string modelId)
    {
        var model = TranscriptionModels.Find(modelId);
        if (model == null) return;

        try
        {
            if (_modelDownload is { } download &&
                string.Equals(download.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
            {
                _modelDownloadCancel?.Cancel();
            }

            Task transcriberStopped = TranscriptionRegistry.StopModel(modelId);
            Task translatorStopped = TranslationRegistry.StopSpeechModel(modelId);
            // Let cancelled workers release the native model before deleting it.
            await Task.WhenAny(
                Task.WhenAll(transcriberStopped, translatorStopped),
                Task.Delay(5000)).ConfigureAwait(true);
            SpeechModelCache.Drop(modelId);
            await TranscriptionModels.DeleteAsync(modelId).ConfigureAwait(true);
            ModelProbe.Clear();

            string fallback = TranscriptionModels.Resolve(
                string.Equals(_settings.TranscriberModel, modelId, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : _settings.TranscriberModel);
            if (string.Equals(_settings.TranscriberModel, modelId, StringComparison.OrdinalIgnoreCase))
            {
                _settings.TranscriberModel = fallback;
                _settings.Save();
            }

            foreach (var entry in _nodes.Values.Where(entry =>
                         (entry.Modifier?.Processors.OfType<TranscriptionProcessor>().Any() == true ||
                          entry.Modifier?.Processors.OfType<TranslatorProcessor>().Any() == true) &&
                         string.Equals(entry.TranscriberModel, modelId, StringComparison.OrdinalIgnoreCase)))
            {
                ApplyTranscriberModel(entry, fallback);
            }

            PublishSettings();
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{model.Name} removed.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not remove {model.Name}: {ex.Message}", isError: true);
            AppLog.Error($"Could not delete speech model '{modelId}'.", ex);
        }
    }

    private void ClearTranscription(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        foreach (var transcriber in entry.Modifier.Processors.OfType<TranscriptionProcessor>())
        {
            TranscriptionRegistry.Clear(transcriber.TapId);
        }

        SetStatus($"{entry.Title}: transcript cleared.");
        PublishTelemetry(force: true);
    }

    private void RestartTranscription(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        string modelId = string.IsNullOrEmpty(entry.TranscriberModel)
            ? TranscriptionModels.Resolve(_settings.TranscriberModel)
            : entry.TranscriberModel;
        if (string.IsNullOrEmpty(modelId))
        {
            SetStatus("Install a speech model before retrying.", isError: true);
            return;
        }

        entry.TranscriberModel = modelId;
        ModelProbe.Invalidate(TranscriptionModels.GetInstalledPath(modelId));
        foreach (var transcriber in entry.Modifier.Processors.OfType<TranscriptionProcessor>())
        {
            TranscriptionRegistry.Restart(transcriber.TapId, modelId);
        }

        SetStatus($"{entry.Title}: transcription restarted.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ExportTranscription(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        var transcriber = entry.Modifier.Processors.OfType<TranscriptionProcessor>().FirstOrDefault();
        if (transcriber == null) return;

        var snapshot = TranscriptionRegistry.Snapshot(transcriber.TapId, includeCues: true);
        string text = snapshot?.Transcript?.Trim() ?? "";
        if (text.Length == 0)
        {
            SetStatus("There is no transcript to export yet.", isError: true);
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export transcript",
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
            var cues = snapshot?.Segments is { Count: > 0 } segments
                ? segments
                : new[] { new SubtitleCue(0, 1, text) };
            File.WriteAllText(path,
                extension == ".vtt" ? SubtitleExporter.Vtt(cues) : SubtitleExporter.Srt(cues));
        }
        else
        {
            File.WriteAllText(path,
                $"{entry.Title}{Environment.NewLine}" +
                $"{DateTime.Now:yyyy-MM-dd HH:mm}{Environment.NewLine}{Environment.NewLine}" +
                text + Environment.NewLine);
        }

        SetStatus($"Transcript saved: {Path.GetFileName(path)}");
    }

}
