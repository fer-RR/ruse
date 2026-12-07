using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void SaveSession()
    {
        if (App.DemoMode || App.LiveDemoMode || (_nodes.Count == 0 && _frames.Count == 0))
        {
            return;
        }

        var skipped = new List<string>();
        if (!AtomicFile.TryWriteAllText(AppSettings.SessionPath, BuildPreset(skipped: skipped).ToJson(), out string error))
        {
            AppLog.Warning("Could not save the session: " + error);
            SetStatus("Could not save the session: " + error, isError: true);
            return;
        }

        MarkGeneratedTimelineFilesSaved();
        if (skipped.Count > 0)
        {
            ShowToast($"Session saved without {skipped.Count} unavailable device node(s): {DescribeSkippedNodes(skipped)}.");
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

            SetStatus("Restored last session â€” routing is idle.");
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

    private void LoadPresetDialog()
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

        if (!ApplyPreset(preset, autoRun: false))
        {
            return;
        }

        ClearHistory();
        SetStatus($"Preset loaded: {Path.GetFileName(dialog.FileName)}. Press Start routing to run it.");
    }

}
