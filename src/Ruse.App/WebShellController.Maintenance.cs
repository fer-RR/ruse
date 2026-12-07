using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void CopyDiagnostics()
    {
        try
        {
            bool full = _settings.ShowDiagnostics;
            System.Windows.Clipboard.SetText(full ? BuildDiagnosticsReport() : BuildBasicDiagnosticsReport());
            SetStatus(full ? "Full diagnostics copied to the clipboard." : "Basic diagnostics copied to the clipboard.");
        }
        catch (Exception ex)
        {
            SetStatus("Could not copy diagnostics: " + ex.Message, isError: true);
        }
    }

    private void OpenSoundSettings()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ms-settings:sound",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetStatus("Could not open Windows sound settings: " + ex.Message, isError: true);
        }
    }

    private void OpenTranscriberModelsFolder()
    {
        Directory.CreateDirectory(TranscriptionModels.Root);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = TranscriptionModels.Root,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetStatus("Could not open the models folder: " + ex.Message, isError: true);
        }
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '-');
        }

        return string.IsNullOrWhiteSpace(name) ? "transcript" : name.Trim();
    }

    private static long TimelineAudioBudgetBytes()
    {
        long available = SystemMemory.AvailablePhysicalBytes;
        if (available <= 0)
        {
            return 0;
        }

        const long step = 128L * 1024 * 1024;
        long half = Math.Max(0, available / 2);
        long stepped = half / step * step;
        return Math.Clamp(
            stepped > 0 ? stepped : half,
            16L * 1024 * 1024,
            16L * 1024 * 1024 * 1024);
    }

    private static long EstimateTimelineAudioBytes(TimelineProject? project)
    {
        if (project?.Tracks == null)
        {
            return 0;
        }

        long maxFrames = AudioEngineConfig.SampleRate * 60L * 10L;
        long total = 0;
        var countedArrays = new HashSet<float[]>();
        var pitchedClips = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in project.Tracks)
        {
            if (track?.Automation == null)
            {
                continue;
            }

            foreach (var lane in track.Automation)
            {
                if (lane?.TargetNodeId == null ||
                    !lane.TargetNodeId.StartsWith(
                        TimelineService.ClipPitchAutomationPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                pitchedClips.Add(lane.TargetNodeId[
                    TimelineService.ClipPitchAutomationPrefix.Length..]);
            }
        }

        var paths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in project.Tracks)
        {
            if (track?.Clips == null)
            {
                continue;
            }

            foreach (var clip in track.Clips)
            {
                if (clip == null)
                {
                    continue;
                }

                if (clip.Audio != null)
                {
                    if (countedArrays.Add(clip.Audio))
                    {
                        total += (long)clip.Audio.Length * sizeof(float);
                    }

                    continue;
                }

                if (string.IsNullOrWhiteSpace(clip.SourcePath) ||
                    !TrustedPath.IsLocalFile(clip.SourcePath))
                {
                    continue;
                }

                bool forceDecode = pitchedClips.Contains(clip.Id) ||
                    Math.Abs(clip.PitchSemitones) > 0.0001f;
                paths[clip.SourcePath] = forceDecode ||
                    (paths.TryGetValue(clip.SourcePath, out bool existing) && existing);
            }
        }

        foreach (var (path, forceDecode) in paths)
        {
            long frames;
            try
            {
                using var reader = new AudioFileDecoder(path);
                frames = (long)Math.Round(
                    reader.TotalSeconds * AudioEngineConfig.SampleRate);
            }
            catch
            {
                frames = 0;
            }

            frames = Math.Clamp(frames, 0, maxFrames);
            if (forceDecode || frames <= TimelineService.StreamingThresholdFrames)
            {
                total += frames * 2 * sizeof(float);
            }
        }

        return total;
    }
}
