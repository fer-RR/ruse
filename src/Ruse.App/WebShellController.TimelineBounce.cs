using System.IO;
using System.Windows;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private async void BounceTimeline() => await BounceTimelineCore(rangeOnly: false);

    private async void BounceTimelineRange() => await BounceTimelineCore(rangeOnly: true);

    private async Task BounceTimelineCore(bool rangeOnly)
    {
        EnsureTimeline();
        if (_timeline == null)
        {
            return;
        }

        if (_timelineBounceActive)
        {
            SetStatus("A timeline bounce is already running.", isError: true);
            return;
        }

        if (_timelineRecordingActive)
        {
            SetStatus("Stop timeline recording before bouncing.", isError: true);
            return;
        }

        if (_midiBakeActive)
        {
            SetStatus("Wait for the MIDI bake to finish before bouncing.", isError: true);
            return;
        }

        if (_instrumentTakeActive || _midiRecordActive)
        {
            SetStatus("Stop the current recording before bouncing.", isError: true);
            return;
        }

        if (_timeline.TotalLengthSamples() <= 0)
        {
            SetStatus("The timeline has no audio to bounce.", isError: true);
            return;
        }

        long rangeStart = 0;
        long rangeEnd = -1;
        if (rangeOnly)
        {
            rangeStart = _timeline.Project.LoopStartSample;
            rangeEnd = _timeline.Project.LoopEndSample;
            if (rangeStart < 0 || rangeEnd <= rangeStart)
            {
                SetStatus("Set a loop range before bouncing the timeline.", isError: true);
                return;
            }
        }

        string recordingDirectory = RuseFolders.Ensure(RuseFolders.Exports);
        Directory.CreateDirectory(recordingDirectory);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = rangeOnly ? "Bounce timeline range" : "Bounce timeline mix",
            Filter = "WAV audio (*.wav)|*.wav",
            DefaultExt = "wav",
            AddExtension = true,
            FileName = rangeOnly ? "ruse-timeline-range.wav" : "ruse-timeline-bounce.wav",
            InitialDirectory = recordingDirectory,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        string path = dialog.FileName;
        long bounceSamples = rangeOnly ? rangeEnd - rangeStart : _timeline.TotalLengthSamples();
        double bounceSeconds = bounceSamples / (double)Math.Max(1, _timeline.SampleRate) +
            Math.Clamp(_settings.TimelineBounceTailSeconds, 0, 30);
        long requiredBytes = DiskSpace.PcmBytes(AudioEngineConfig.SampleRate, 2, 24, bounceSeconds) +
            (32L * 1024 * 1024);
        if (!DiskSpace.Ensure(path, requiredBytes, out string spaceError))
        {
            SetStatus("Not enough disk space to bounce the timeline: " + spaceError, isError: true);
            return;
        }

        _timelineBounceActive = true;
        SetStatus(rangeOnly ? "Bouncing timeline range..." : "Bouncing timeline...");
        bool ok;
        string error;
        OfflineTimelineBounce? bounce;
        Interlocked.Increment(ref _offlinePrepareCount);
        try
        {
            bounce = await Task.Run(BuildTimelineBounceGraph).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            EndTimelineBounce();
            SetStatus("Could not prepare the timeline bounce: " + ex.Message, isError: true);
            return;
        }
        finally
        {
            Interlocked.Decrement(ref _offlinePrepareCount);
        }

        if (bounce == null)
        {
        EndTimelineBounce();
            SetStatus("Add an output device before bouncing the timeline.", isError: true);
            return;
        }

        bounce.StartSample = rangeStart;
        var bounceCancel = new CancellationTokenSource();
        _timelineBounceCancel = bounceCancel;
        bounce.Progress = progress => Post("timeline-bounce-progress", new { active = true, progress });
        bounce.CancelToken = bounceCancel.Token;
        Post("timeline-bounce-progress", new { active = true, progress = 0.0 });

        bounce.EndSample = rangeEnd;
        using (bounce)
        {
            try
            {
                (ok, error) = await Task.Run(() =>
                {
                    bool success = bounce.Render(path, out string message);
                    return (success, message);
                });
            }
            catch (Exception ex)
            {
                ok = false;
                error = ex.Message;
            }
        }

        EndTimelineBounce();
        if (_disposed)
        {
            return;
        }

        if (ok)
        {
            string midiWarning = bounce.SkippedVst3 && TimelineHasMidiClips()
                ? " MIDI on skipped instruments was not rendered."
                : "";
            string message = $"{(rangeOnly ? "Timeline range" : "Timeline")} bounced to {path}." +
                (bounce.SkippedVst3 ? " Some VST3 plugins were skipped in the offline bounce." : "") +
                (bounce.SkippedProcessor ? " Some effects could not be cloned and were skipped." : "") +
                midiWarning;
            SetStatus(message);
            ShowToast(message);
        }
        else
        {
            SetStatus(error, isError: true);
            ShowToast(error, isError: true);
        }
    }

    private async void FreezeTimeline()
    {
        EnsureTimeline();
        if (_timelineBounceActive)
        {
            SetStatus("A timeline bounce is already running.", isError: true);
            return;
        }

        if (_timelineRecordingActive)
        {
            SetStatus("Stop timeline recording before freezing.", isError: true);
            return;
        }

        if (_instrumentTakeActive || _midiRecordActive || _midiBakeActive)
        {
            SetStatus("Stop the current recording or MIDI bake before freezing.", isError: true);
            return;
        }

        if (_timeline == null || _timeline.TotalLengthSamples() <= 0)
        {
            SetStatus("The timeline has no audio to freeze.", isError: true);
            return;
        }

        _timelineBounceActive = true;
        string path = NextRecordingPath(AudioFileFormat.Wav24);
        SetStatus("Freezing timeline...");
        bool ok;
        string error;
        OfflineTimelineBounce? bounce;
        Interlocked.Increment(ref _offlinePrepareCount);
        try
        {
            bounce = await Task.Run(BuildTimelineBounceGraph).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            EndTimelineBounce();
            SetStatus("Could not prepare the timeline freeze: " + ex.Message, isError: true);
            return;
        }
        finally
        {
            Interlocked.Decrement(ref _offlinePrepareCount);
        }

        if (bounce == null)
        {
        EndTimelineBounce();
            SetStatus("Add an output device before freezing the timeline.", isError: true);
            return;
        }

        var freezeCancel = new CancellationTokenSource();
        _timelineBounceCancel = freezeCancel;
        bounce.Progress = progress => Post("timeline-bounce-progress", new { active = true, progress });
        bounce.CancelToken = freezeCancel.Token;
        Post("timeline-bounce-progress", new { active = true, progress = 0.0 });

        using (bounce)
        {
            try
            {
                (ok, error) = await Task.Run(() =>
                {
                    bool success = bounce.Render(path, out string message);
                    return (success, message);
                });
            }
            catch (Exception ex)
            {
                ok = false;
                error = ex.Message;
            }
        }

        if (!ok)
        {
        EndTimelineBounce();
            SetStatus(error, isError: true);
            return;
        }

        if (_disposed)
        if (_disposed)
        {
        EndTimelineBounce();
            return;
        }

        TimelineTrack track;
        try
        {
            track = AddTimelineTrack("Freeze");
        }
        catch (Exception ex)
        {
        EndTimelineBounce();
            SetStatus("Could not create the freeze track: " + ex.Message, isError: true);
            return;
        }

        if (!_timeline.AddClip(track.Id, path, out string importError))
        {
        EndTimelineBounce();
            TryDeleteTimelineFile(path);
            SetStatus(importError, isError: true);
            return;
        }

        RegisterGeneratedTimelineFile(path);
        _timeline.SetTrackSolo(track.Id, true);
        PublishTimeline(true);
        PublishGraph();
        EndTimelineBounce();
        string frozen = $"Timeline frozen to {Path.GetFileName(path)}. Original tracks are preserved but muted by solo." +
            (bounce.SkippedVst3 ? " Some VST3 plugins were skipped in the offline freeze." : "") +
            (bounce.SkippedProcessor ? " Some effects could not be cloned and were skipped." : "") +
            (bounce.SkippedVst3 && TimelineHasMidiClips() ? " MIDI on skipped instruments was not rendered." : "");
        SetStatus(frozen);
        ShowToast(frozen);
    }

}
