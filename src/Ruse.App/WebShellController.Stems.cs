using Microsoft.Win32;
using Ruse.App.Audio;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private readonly Queue<StemJob> _stemQueue = new();
    private bool _stemQueueRunning;
    private CancellationTokenSource? _stemCancel;
    private string? _stemNodeId;
    private bool _stemIsDownload;
    private long _lastStemPublish;
    private long _lastStemSettingsPublish;
    private string? _stemDownloadModelId;
    private StemProgress? _stemDownloadProgress;

    private sealed record StemJob(
        string NodeId,
        string ModelId,
        StemExportOptions Options);

    private async void DownloadStemModel(string id, string? requestedModelId)
    {
        if (_stemCancel != null || _stemQueueRunning || _stemQueue.Count > 0)
        {
            SetStatus("Wait for the stem queue to finish before downloading a model.", isError: true);
            return;
        }

        StemModel model = StemSeparationService.FindModel(
            string.IsNullOrWhiteSpace(requestedModelId) ? _settings.StemModel : requestedModelId);
        if (StemSeparationService.IsInstalled(model))
        {
            if (!string.IsNullOrEmpty(id))
            {
                PublishStem(id, new StemProgress("idle", 100));
            }

            PublishSettings();
            PublishGraph();
            return;
        }

        if (!StemSeparationService.HostAvailable)
        {
            const string message = "The stem separator is not installed in this build.";
            _stemDownloadModelId = model.Id;
            _stemDownloadProgress = new StemProgress("error", 0, message);
            PublishStem(id, new StemProgress("error", 0, message));
            SetStatus(message, isError: true);
            PublishSettings();
            PublishGraph();
            return;
        }

        var cancel = new CancellationTokenSource();
        _stemCancel = cancel;
        _stemNodeId = id;
        _stemIsDownload = true;
        _stemDownloadModelId = model.Id;
        _stemDownloadProgress = new StemProgress("downloading", 0);
        try
        {
            var progress = new Progress<StemProgress>(value =>
            {
                _stemDownloadProgress = value;
                if (!string.IsNullOrEmpty(id))
                {
                    PublishStem(id, value);
                }

                PublishStemSettingsProgress(value);
            });
            await StemSeparationService.DownloadModelAsync(model.Id, progress, cancel.Token)
                .ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }

            cancel.Token.ThrowIfCancellationRequested();

            if (!StemSeparationService.IsInstalled(_settings.StemModel))
            {
                _settings.StemModel = model.Id;
                _settings.Save();
            }

            _stemDownloadProgress = new StemProgress("idle", 100);
            if (!string.IsNullOrEmpty(id))
            {
                PublishStem(id, new StemProgress("idle", 100));
            }

            SetStatus($"{model.Name} installed.");
        }
        catch (OperationCanceledException)
        {
            _stemDownloadProgress = new StemProgress("idle", 0);
            if (!_disposed)
            {
                if (!string.IsNullOrEmpty(id))
                {
                    PublishStem(id, new StemProgress("idle", 0));
                }

                SetStatus("Stem model download cancelled.");
            }
        }
        catch (Exception ex)
        {
            _stemDownloadProgress = new StemProgress("error", 0, ex.Message);
            if (!_disposed)
            {
                if (!string.IsNullOrEmpty(id))
                {
                    PublishStem(id, new StemProgress("error", 0, ex.Message));
                }

                SetStatus("Stem model download failed: " + ex.Message, isError: true);
            }
        }
        finally
        {
            _stemCancel = null;
            _stemNodeId = null;
            _stemIsDownload = false;
            cancel.Dispose();
            if (!_disposed)
            {
                PublishSettings();
                PublishGraph();
            }
        }
    }

    private void SeparateStems(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.File } source ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            SetStatus("Load a file before separating stems.", isError: true);
            return;
        }

        if (_stemIsDownload)
        {
            SetStatus("Wait for the stem model download to finish.", isError: true);
            return;
        }

        if (HasStemJob(id))
        {
            SetStatus($"{entry.Title}: stems are already queued.", isError: true);
            return;
        }

        StemModel model = StemSeparationService.FindModel(_settings.StemModel);
        if (!StemSeparationService.HostAvailable)
        {
            PublishStem(id, new StemProgress("error", 0, "The stem separator is not installed in this build."));
            SetStatus("The stem separator is not installed in this build.", isError: true);
            return;
        }

        if (!StemSeparationService.IsInstalled(model))
        {
            PublishStem(id, new StemProgress("error", 0, "Download the stem model first."));
            SetStatus("Download the stem model before separating.", isError: true);
            return;
        }

        var options = new StemExportOptions(
            StemSeparationService.NormalizeSampleRate(_settings.StemSampleRate),
            StemSeparationService.ParseFormat(_settings.StemOutputFormat),
            _settings.StemKaraoke,
            _settings.StemOutputDirectory);
        _stemQueue.Enqueue(new StemJob(id, model.Id, options));
        int ahead = _stemQueue.Count - 1 + (_stemCancel != null ? 1 : 0);
        PublishStem(id, new StemProgress("queued", 0, "Waiting for another stem job."));
        SetStatus(ahead > 0
            ? $"{entry.Title}: stems queued ({ahead} ahead)."
            : $"{entry.Title}: stem separation starting.");
        _ = ProcessStemQueueAsync();
    }

    private async Task ProcessStemQueueAsync()
    {
        if (_stemQueueRunning || _disposed)
        {
            return;
        }

        _stemQueueRunning = true;
        try
        {
            while (_stemQueue.Count > 0 && !_disposed)
            {
                StemJob job = _stemQueue.Dequeue();
                if (!_nodes.TryGetValue(job.NodeId, out var entry) ||
                    entry.Source is not { Kind: SourceKind.File } source ||
                    string.IsNullOrWhiteSpace(source.FilePath))
                {
                    continue;
                }

                var cancel = new CancellationTokenSource();
                _stemCancel = cancel;
                _stemNodeId = job.NodeId;
                _stemIsDownload = false;
                try
                {
                    var progress = new Progress<StemProgress>(value => PublishStem(job.NodeId, value));
                    var result = await StemSeparationService
                        .SeparateAsync(
                            source.FilePath,
                            entry.Title,
                            job.ModelId,
                            job.Options,
                            progress,
                            cancel.Token)
                        .ConfigureAwait(true);
                    if (_disposed)
                    {
                        return;
                    }

                    cancel.Token.ThrowIfCancellationRequested();

                    if (_nodes.TryGetValue(job.NodeId, out var current))
                    {
                        AddStemPlayers(job.NodeId, current, result);
                    }
                    else
                    {
                        SetStatus($"Stems ready in {result.Directory}.");
                    }

                    PublishStem(job.NodeId, new StemProgress("done", 100));
                }
                catch (OperationCanceledException)
                {
                    if (!_disposed)
                    {
                        PublishStem(job.NodeId, new StemProgress("idle", 0));
                        SetStatus("Stem separation cancelled.");
                    }
                }
                catch (Exception ex)
                {
                    if (!_disposed)
                    {
                        PublishStem(job.NodeId, new StemProgress("error", 0, ex.Message));
                        SetStatus("Stem separation failed: " + ex.Message, isError: true);
                    }
                }
                finally
                {
                    _stemCancel = null;
                    _stemNodeId = null;
                    _stemIsDownload = false;
                    cancel.Dispose();
                    if (!_disposed)
                    {
                        PublishGraph();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                while (_stemQueue.Count > 0)
                {
                    PublishStem(_stemQueue.Dequeue().NodeId, new StemProgress("idle", 0));
                }

                SetStatus("Stem queue stopped: " + ex.Message, isError: true);
            }
        }
        finally
        {
            _stemQueueRunning = false;
        }
    }

    private bool HasStemJob(string id) =>
        string.Equals(_stemNodeId, id, StringComparison.Ordinal) ||
        _stemQueue.Any(job => string.Equals(job.NodeId, id, StringComparison.Ordinal));

    private bool RemoveQueuedStemJob(string id)
    {
        if (_stemQueue.Count == 0)
        {
            return false;
        }

        bool removed = false;
        int count = _stemQueue.Count;
        for (int index = 0; index < count; index++)
        {
            StemJob job = _stemQueue.Dequeue();
            if (string.Equals(job.NodeId, id, StringComparison.Ordinal))
            {
                removed = true;
                continue;
            }

            _stemQueue.Enqueue(job);
        }

        return removed;
    }

    private void CancelStemJob(string? id)
    {
        string wanted = (id ?? "").Trim();
        if (wanted.Length > 0)
        {
            if (RemoveQueuedStemJob(wanted))
            {
                PublishStem(wanted, new StemProgress("idle", 0));
                SetStatus("Queued stem job cancelled.");
            }

            if (!string.Equals(_stemNodeId, wanted, StringComparison.Ordinal))
            {
                return;
            }
        }

        if (_stemCancel == null)
        {
            return;
        }

        _stemCancel.Cancel();
        SetStatus("Cancelling stem job...");
    }

    private void DeleteStemModel(string modelId)
    {
        if (_stemCancel != null || _stemQueueRunning || _stemQueue.Count > 0)
        {
            SetStatus("Wait for the stem queue to finish before deleting a model.", isError: true);
            return;
        }

        StemModel model = StemSeparationService.FindModel(modelId);
        if (!StemSeparationService.DeleteModel(model.Id))
        {
            SetStatus(
                $"Could not delete {model.Name}. Close anything using the model and try again.",
                isError: true);
            PublishSettings();
            PublishGraph();
            return;
        }

        if (string.Equals(_stemDownloadModelId, model.Id, StringComparison.OrdinalIgnoreCase))
        {
            _stemDownloadModelId = null;
            _stemDownloadProgress = null;
        }

        if (string.Equals(_settings.StemModel, model.Id, StringComparison.OrdinalIgnoreCase))
        {
            _settings.StemModel = StemSeparationService.Models
                .FirstOrDefault(StemSeparationService.IsInstalled)?.Id ??
                StemSeparationService.DefaultModelId;
            _settings.Save();
        }

        PublishSettings();
        PublishGraph();
        SetStatus($"{model.Name} deleted.");
    }

    private void SetStemKaraoke(bool value)
    {
        if (_settings.StemKaraoke == value)
        {
            return;
        }

        _settings.StemKaraoke = value;
        _settings.Save();
        PublishSettings();
        PublishGraph();
    }

    private void OpenStemFolder()
    {
        RuseFolders.OpenFolder(
            StemSeparationService.ResolveOutputRoot(_settings.StemOutputDirectory));
    }

    private void ChooseStemFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose a stem output folder",
            InitialDirectory = RuseFolders.Ensure(
                StemSeparationService.ResolveOutputRoot(_settings.StemOutputDirectory)),
            Multiselect = false,
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        _settings.StemOutputDirectory = dialog.FolderName;
        _settings.Save();
        PublishSettings();
        PublishGraph();
        SetStatus("Stem output folder changed.");
    }

    private static string? NormalizeStemOutputDirectory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return System.IO.Path.GetFullPath(value.Trim());
        }
        catch
        {
            return null;
        }
    }

    private void PublishStemSettingsProgress(StemProgress progress)
    {
        long now = Environment.TickCount64;
        bool terminal = progress.Phase is "idle" or "error" or "done";
        if (!terminal && now - _lastStemSettingsPublish < 100)
        {
            return;
        }

        _lastStemSettingsPublish = now;
        PublishSettings();
    }

    private void PublishStem(string id, StemProgress progress)
    {
        if (string.IsNullOrEmpty(id))
        {
            return;
        }

        if (_nodes.TryGetValue(id, out var entry))
        {
            entry.StemPhase = progress.Phase;
            entry.StemProgress = Math.Clamp(progress.Percent, 0, 100);
            entry.StemError = progress.Phase == "error" ? progress.Message : null;
        }

        long now = Environment.TickCount64;
        bool terminal = progress.Phase is "done" or "error" or "idle" or "preparing" or "queued";
        if (!terminal && now - _lastStemPublish < 100)
        {
            return;
        }

        _lastStemPublish = now;
        Post("stem-progress", new
        {
            id,
            phase = progress.Phase,
            percent = Math.Clamp(progress.Percent, 0, 100),
            message = progress.Message,
            modelInstalled = StemSeparationService.IsInstalled(_settings.StemModel),
        });
    }

    private void AddStemPlayers(string originId, NodeEntry origin, StemResult result)
    {
        var targets = _links
            .Where(link => link.From == originId && link.Enabled &&
                           link.Kind is "direct" or "source-modifier")
            .Select(link => (
                link.To,
                link.Gain,
                link.Pan,
                link.DelayMs,
                link.Enabled,
                link.Solo,
                link.BusB,
                link.Inverted,
                link.Kind))
            .ToList();
        if (targets.Count == 0)
        {
            // Dictionary order is not a user preference. Prefer a physical
            // output, then fall back to a stable title order.
            var output = _nodes.Values
                .Where(item => item.Output is { IsFileRecorder: false, IsNetworkOutput: false })
                .OrderBy(item => item.MicHint != null)
                .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (output != null)
            {
                targets.Add((output.Id, 1f, 0f, 0f, true, false, false, false, "direct"));
            }
        }

        int count = result.Stems.Count;
        int columns = count <= 4 ? 2 : 3;
        int rows = (count + columns - 1) / columns;
        // File player nodes are 288-340 px wide and can grow to 529 px tall
        // when their stem panel is open; keep the cell large enough for both.
        const double nodeWidth = 344;
        const double nodeHeight = 560;
        const double gap = 18;
        const double padding = 24;
        const double header = 34;
        double frameWidth = columns * nodeWidth + (columns - 1) * gap + padding * 2;
        double frameHeight = rows * nodeHeight + (rows - 1) * gap + padding * 2 + header;
        // Keep a second separation of the same player from stacking its stems
        // on top of the first set; treat the whole frame as one occupied cell.
        (double frameX, double frameY) = FindFreeNodePosition(
            origin.X + 400, origin.Y, frameWidth, frameHeight);
        var frame = new FrameDto
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "Stems: " + origin.Title,
            X = frameX,
            Y = frameY,
            Width = frameWidth,
            Height = frameHeight,
        };
        _frames.Add(frame);

        bool oldMuted = origin.Source?.Muted ?? false;
        bool connected = false;
        var added = new List<(NodeEntry Entry, NodeSnapshot Snapshot, List<LinkEntry> Links)>();
        bool previousAutoplay = _graph.FileAutoplay;
        _graph.FileAutoplay = false;
        try
        {
            for (int index = 0; index < result.Stems.Count; index++)
            {
                StemOutput stem = result.Stems[index];
                double x = frameX + padding + (index % columns) * (nodeWidth + gap);
                double y = frameY + padding + header + (index / columns) * (nodeHeight + gap);
                var entry = AddFilePlayer(
                    x, y, stem.Path, detectNote: false, recordHistory: false);
                entry.Title = origin.Title + " - " + stem.Name;
                if (entry.Source != null)
                {
                    entry.Source.Title = entry.Title;
                }

                var links = new List<LinkEntry>();
                if (!string.Equals(stem.Name, "Karaoke", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var target in targets)
                    {
                        if (!_nodes.TryGetValue(target.To, out var targetEntry))
                        {
                            continue;
                        }

                        // RestoreLink applies the link settings through the same
                        // path as undo/redo, including mixer pan/delay/polarity.
                        var link = new LinkEntry
                        {
                            From = entry.Id,
                            To = targetEntry.Id,
                            Kind = target.Kind,
                            Gain = target.Gain,
                            Pan = target.Pan,
                            DelayMs = target.DelayMs,
                            Enabled = target.Enabled,
                            Solo = target.Solo,
                            BusB = target.BusB,
                            Inverted = target.Inverted,
                        };
                        RestoreLink(link);
                        if (_links.Any(item => item.Id == link.Id))
                        {
                            links.Add(CloneLink(link));
                            connected = true;
                        }
                    }
                }

                added.Add((entry, CaptureNode(entry), links));
            }
        }
        finally
        {
            _graph.FileAutoplay = previousAutoplay;
        }

        if (connected && origin.Source != null)
        {
            // The stems sum back to the source; leave the original in place but
            // muted so it does not double the signal.
            origin.Source.Muted = true;
        }

        PublishGraph();
        PublishTelemetry(force: true);

        // One history entry for the whole operation: undoing the stems must
        // also restore the original mute and remove the frame. Without this,
        // undoing the individual file players leaves the source muted.
        bool muteOriginal = connected;
        PushAction("Separate stems",
            undo: () =>
            {
                foreach (var item in added)
                {
                    foreach (var link in item.Links)
                    {
                        RemoveLinkInternal(link);
                    }
                }

                foreach (var item in added)
                {
                    RemoveEntryInternal(item.Entry.Id);
                }

                _frames.RemoveAll(candidate => candidate.Id == frame.Id);
                if (_nodes.TryGetValue(origin.Id, out var current) && current.Source != null)
                {
                    current.Source.Muted = oldMuted;
                }

                PublishGraph();
            },
            redo: () =>
            {
                if (!_frames.Any(candidate => candidate.Id == frame.Id))
                {
                    _frames.Add(frame);
                }

                foreach (var item in added)
                {
                    RestoreNodeSnapshot(item.Snapshot);
                }

                foreach (var item in added)
                {
                    foreach (var link in item.Links)
                    {
                        RestoreLink(link);
                    }
                }

                if (muteOriginal &&
                    _nodes.TryGetValue(origin.Id, out var current) &&
                    current.Source != null)
                {
                    current.Source.Muted = true;
                }

                PublishGraph();
            });

        SetStatus(connected
            ? $"Stems ready in {result.Directory}. The original player is muted to avoid doubling. Stem players are stopped; use the frame Play button."
            : $"Stems ready in {result.Directory}. No output was found to connect automatically. Stem players are stopped; use the frame Play button.");
    }
}
