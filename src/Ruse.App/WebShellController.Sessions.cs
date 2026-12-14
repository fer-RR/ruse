using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private string? _lastAutoSaveJson;
    private long _lastAutoSaveWarningTick;

    private void SaveSession()
    {
        if (App.DemoMode || App.LiveDemoMode || (_nodes.Count == 0 && _frames.Count == 0))
        {
            return;
        }

        try
        {
            var skipped = new List<string>();
            string json = BuildPreset(skipped: skipped).ToJson();
            if (!AtomicFile.TryWriteAllText(AppSettings.SessionPath, json, out string error))
            {
                AppLog.Warning("Could not save the session: " + error);
                SetStatus("Could not save the session: " + error, isError: true);
                return;
            }

            _lastAutoSaveJson = json;
            MarkGeneratedTimelineFilesSaved();
            AppLog.Info("Session saved.");
            if (skipped.Count > 0)
            {
                ShowToast($"Session saved without {skipped.Count} unavailable device node(s): {DescribeSkippedNodes(skipped)}.");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not save the session: " + ex.Message);
            SetStatus("Could not save the session: " + ex.Message, isError: true);
        }
    }

    /// <summary>
    /// Persists the current graph before the window hides to the tray or the
    /// tray menu exits. Neither path should rely on the normal close handler
    /// being the only save point.
    /// </summary>
    public void SaveSessionNow()
    {
        if (App.DemoMode || App.LiveDemoMode)
        {
            return;
        }

        SaveSession();
    }

    /// <summary>
    /// Periodic crash guard. It only writes when the serialized graph changed,
    /// and it never overwrites a good session with a version that lost a
    /// temporarily unavailable source or device.
    /// </summary>
    private void TryAutoSaveSession()
    {
        if (App.DemoMode || App.LiveDemoMode || _disposed ||
            (_nodes.Count == 0 && _frames.Count == 0))
        {
            return;
        }

        var skipped = new List<string>();
        string json;
        try
        {
            json = BuildPreset(skipped: skipped).ToJson();
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not autosave the session: " + ex.Message);
            return;
        }

        if (skipped.Count > 0)
        {
            long now = Environment.TickCount64;
            if (now - _lastAutoSaveWarningTick >= 60_000)
            {
                _lastAutoSaveWarningTick = now;
                AppLog.Warning(
                    $"Session autosave skipped because {skipped.Count} node(s) are " +
                    $"temporarily unavailable: {DescribeSkippedNodes(skipped)}.");
            }

            return;
        }

        if (string.Equals(json, _lastAutoSaveJson, StringComparison.Ordinal))
        {
            return;
        }

        if (!AtomicFile.TryWriteAllText(AppSettings.SessionPath, json, out string error))
        {
            AppLog.Warning("Could not autosave the session: " + error);
            return;
        }

        _lastAutoSaveJson = json;
        MarkGeneratedTimelineFilesSaved();
        AppLog.Info("Session autosaved.");
    }

    private bool _applyingGraphRate;

    private async Task ReloadGraphForSampleRateAsync()
    {
        if (_applyingGraphRate)
        {
            return;
        }

        _applyingGraphRate = true;
        bool wasRunning = _running;
        int previousRate = AudioEngineConfig.SampleRate;
        try
        {
            var targets = _graph.Outputs
                .Select(output => new GraphRateTarget(
                    output.Title,
                    output.PreferredSampleRate,
                    IsFileRecorder: output.IsFileRecorder,
                    IsNetwork: output.IsNetworkOutput))
                .ToList();
            var primary = targets.FirstOrDefault(target =>
                !target.IsFileRecorder && !target.IsNetwork);
            bool timelineHasClips = _timeline?.Project.Tracks
                ?.Any(track => track is { Clips: { Count: > 0 } }) == true;
            var decision = GraphSampleRatePolicy.Resolve(
                _settings.GraphSampleRate,
                primary.PreferredSampleRate,
                _timeline?.Project.SampleRate ?? 0,
                timelineHasClips,
                targets);

            if (decision.Error != null)
            {
                AppLog.Warning(decision.Error);
                SetStatus(decision.Error, isError: true);
                return;
            }

            int requested = GraphSampleRatePolicy.Parse(_settings.GraphSampleRate);
            bool lockConflicts =
                decision.TimelineLocked &&
                requested > 0 &&
                requested != decision.SampleRate;
            int target = decision.SampleRate;
            if (target == previousRate)
            {
                SetStatus(lockConflicts
                    ? $"Graph rate follows the active timeline at {target} Hz. " +
                      "Remove the timeline clips or start a new project to change it."
                    : decision.Note ??
                      (decision.TimelineLocked
                          ? $"Graph rate follows the active timeline at {target} Hz."
                          : $"Graph rate is already {target} Hz."));
                return;
            }

            if (lockConflicts)
            {
                AppLog.Info(
                    $"Graph rate follows the timeline project at {target} Hz " +
                    $"(requested {requested} Hz).");
            }
            else if (decision.Note != null)
            {
                AppLog.Info(decision.Note);
            }

            var preset = _nodes.Count > 0 ? BuildPreset() : null;
            await StopRoutingAsync();
            _applyingGraphRate = false;

            if (preset == null)
            {
                if (!AudioEngineConfig.SetSampleRate(target))
                {
                    SetStatus($"Ruse cannot use {target} Hz for the graph.", isError: true);
                    return;
                }

                _timeline?.RescaleForSampleRate(previousRate, target);
                SetStatus($"Graph rate is {target} Hz. Start routing to use it.");
                return;
            }

            if (!ApplyPreset(preset, autoRun: false, trustRecorderPaths: true))
            {
                AudioEngineConfig.SetSampleRate(previousRate);
                SetStatus(
                    "Could not apply the graph sample rate; the previous rate was kept. " +
                    "Routing is stopped.",
                    isError: true);
                return;
            }

            SetStatus(
                $"Graph rate is {AudioEngineConfig.SampleRate} Hz. " +
                (wasRunning ? "Routing restarted." : "Routing is idle."));
            if (wasRunning)
            {
                StartRouting();
            }
        }
        catch (Exception ex)
        {
            AudioEngineConfig.SetSampleRate(previousRate);
            ShowError("Could not apply the graph sample rate: " + ex.Message, ex);
        }
        finally
        {
            _applyingGraphRate = false;
        }
    }

    private bool ApplyPresetGraphSampleRate(Preset preset)
    {
        var targets = new List<GraphRateTarget>();
        foreach (var output in preset.Outputs)
        {
            if (output.IsFile)
            {
                targets.Add(new GraphRateTarget(
                    output.Title,
                    PreferredSampleRate: 0,
                    IsFileRecorder: true));
            }
            else if (output.IsNetwork || output.IsCombinedNetwork)
            {
                targets.Add(new GraphRateTarget(
                    output.Title,
                    NetworkPcm.SampleRate,
                    IsNetwork: true));
            }
            else
            {
                targets.Add(new GraphRateTarget(
                    output.Title,
                    ResolvePresetOutputRate(output.DeviceId)));
            }
        }

        var primary = targets.FirstOrDefault(target =>
            !target.IsFileRecorder && !target.IsNetwork);
        bool timelineHasClips = preset.Timeline is { } timeline &&
            timeline.Tracks?.Any(track => track is { Clips: { Count: > 0 } }) == true;
        var decision = GraphSampleRatePolicy.Resolve(
            _settings.GraphSampleRate,
            primary.PreferredSampleRate,
            preset.Timeline?.SampleRate ?? 0,
            timelineHasClips,
            targets);

        if (decision.Error != null)
        {
            AppLog.Warning(decision.Error);
            ShowError(decision.Error);
            return false;
        }

        if (preset.Timeline is { } project && !timelineHasClips)
        {
            TimelineProjectScaling.TryRescale(
                project,
                project.SampleRate,
                decision.SampleRate);
        }

        if (preset.Timeline != null)
        {
            preset.Timeline.SampleRate = decision.SampleRate;
        }

        if (!AudioEngineConfig.SetSampleRate(decision.SampleRate))
        {
            ShowError($"Ruse cannot use {decision.SampleRate} Hz for the graph.");
            return false;
        }

        if (decision.Note != null)
        {
            AppLog.Info(decision.Note);
        }
        else if (decision.TimelineLocked)
        {
            int requested = GraphSampleRatePolicy.Parse(_settings.GraphSampleRate);
            if (requested > 0 && requested != decision.SampleRate)
            {
                AppLog.Info(
                    $"Graph rate follows the timeline project at {decision.SampleRate} Hz " +
                    $"(requested {requested} Hz).");
            }
        }

        return true;
    }

    private static int ResolvePresetOutputRate(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return 0;
        }

        if (AsioIds.IsAsio(deviceId))
        {
            return AsioCatalog.Find(AsioIds.NameFromId(deviceId))?.SampleRate ?? 0;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(deviceId);
            using var client = device.CreateAudioClient();
            return client.MixFormat.SampleRate;
        }
        catch
        {
            return 0;
        }
    }

    private void TryLoadSession()
    {
        try
        {
            string path = AppSettings.SessionPath;
            string backup = path + ".bak";
            if (!File.Exists(path) && !File.Exists(backup))
            {
                PublishGraph();
                return;
            }

            Preset preset;
            try
            {
                preset = Preset.FromJson(File.ReadAllText(File.Exists(path) ? path : backup));
            }
            catch (Exception primary) when (File.Exists(backup))
            {
                AppLog.Warning($"Could not read the last session, trying the backup: {primary.Message}");
                preset = Preset.FromJson(File.ReadAllText(backup));
            }

            if (!ApplyPreset(preset, autoRun: false, trustRecorderPaths: true))
            {
                PublishGraph();
                return;
            }

            SetStatus("Restored last session — routing is idle.");
        }
        catch (Exception ex)
        {
            PublishGraph();
            ShowError("Could not restore the last session: " + ex.Message, ex);
        }
    }

    private void DeleteSession()
    {
        if (App.DemoMode)
        {
            return;
        }

        try
        {
            if (File.Exists(AppSettings.SessionPath))
            {
                File.Delete(AppSettings.SessionPath);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not clear the saved session: " + ex.Message);
        }
    }

    private void SavePresetDialog()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save routing preset",
            Filter = "Ruse preset (*.ruse.json)|*.ruse.json|JSON (*.json)|*.json|All files (*.*)|*.*",
            FileName = "routing.ruse.json",
            DefaultExt = "json",
            AddExtension = true,
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Presets),
        };
        if (dialog.ShowDialog(_window) != true) return;

        var skipped = new List<string>();
        if (!AtomicFile.TryWriteAllText(dialog.FileName, BuildPreset(skipped: skipped).ToJson(), out string saveError))
        {
            SetStatus("Could not save the preset: " + saveError, isError: true);
            return;
        }

        MarkGeneratedTimelineFilesSaved();
        SetStatus(skipped.Count == 0
            ? $"Preset saved: {Path.GetFileName(dialog.FileName)}"
            : $"Preset saved without {skipped.Count} unavailable device node(s).");
        if (skipped.Count > 0)
        {
            ShowToast($"Preset saved without {skipped.Count} unavailable device node(s): {DescribeSkippedNodes(skipped)}.");
        }
    }

    private void LoadPresetDialog() => _ = LoadPresetDialogAsync();

    private async Task LoadPresetDialogAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load routing preset",
            Filter = "Ruse preset (*.ruse.json)|*.ruse.json|JSON (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Presets),
        };
        if (dialog.ShowDialog(_window) != true) return;

        Preset preset;
        try
        {
            preset = Preset.FromJson(File.ReadAllText(dialog.FileName));
        }
        catch (Exception ex)
        {
            ShowError("Could not read the preset: " + ex.Message, ex);
            return;
        }

        // A preset can change the graph rate and replaces the whole graph.
        // Stop first so no processor observes a rate change mid-block.
        bool wasRunning = _running;
        if (wasRunning)
        {
            await StopRoutingAsync();
        }

        if (!ApplyPreset(preset, autoRun: false))
        {
            if (wasRunning)
            {
                StartRouting();
            }

            return;
        }

        ClearHistory();
        SetStatus($"Preset loaded: {Path.GetFileName(dialog.FileName)}. Press Start routing to run it.");
    }

}
