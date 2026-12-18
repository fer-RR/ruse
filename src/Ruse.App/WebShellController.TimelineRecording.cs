using System.IO;
using System.Windows;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void ToggleTimelineRecording()
    {
        if (_timelineRecordingActive)
        {
            StopTimelineRecording();
            _timeline?.Stop();
        }
        else if (_timelineRecordingStarting)
        {
            CancelTimelineCountIn();
            SetStatus("Timeline recording cancelled.");
        }
        else
        {
            _ = StartTimelineRecordingAsync();
        }

        PublishTimeline(false);
    }

    private void TimelineSeek(long sample)
    {
        _timeline?.Seek(sample);
        SyncTimelineVst3Transport(reset: sample == 0);
        ApplyTimelineMidiPanic();
        PublishTimelinePlayhead();
    }

    private async Task StartTimelineRecordingAsync()
    {
        try
        {
            EnsureTimeline();
            if (_timeline == null || _timelineRecordingActive || _timelineRecordingStarting)
            {
                return;
            }

            if (_instrumentTakeActive || _instrumentTakeStarting)
            {
                SetStatus("Stop the instrument take before recording the timeline mix.", isError: true);
                return;
            }

            if (_midiRecordActive || _midiRecordStarting)
            {
                SetStatus("Stop the MIDI take before recording the timeline mix.", isError: true);
                return;
            }

            if (_midiBakeActive)
            {
                SetStatus("Wait for the MIDI bake to finish before recording the timeline mix.", isError: true);
                return;
            }

            var output = _nodes.Values.FirstOrDefault(item =>
                item.Output is { IsFileRecorder: false, IsNetworkOutput: false });
            if (output?.Output == null)
            {
                SetStatus("Add an output before recording into the timeline.", isError: true);
                return;
            }

            if (!_graph.Outputs.Any(item => item.IsRunning))
            {
                StartRouting();
            }

            string path = NextRecordingPath(AudioFileFormat.Wav24);
            if (!DiskSpace.Ensure(path, DiskSpace.RecordingReserveBytes, out string spaceError))
            {
                SetStatus("Not enough disk space to record the timeline: " + spaceError, isError: true);
                return;
            }

            if (_timelineCountInOnRecord && !_timeline.IsPlaying)
            {
                PrepareTimelinePlayback();
                _timelineRecordingStarting = true;
                bool counted;
                try
                {
                    counted = await RunTimelineCountInAsync().ConfigureAwait(true);
                }
                finally
                {
                    _timelineRecordingStarting = false;
                }

                if (!counted)
                {
                    if (!_disposed)
                    {
                        SetStatus("Timeline recording cancelled.");
                    }

                    return;
                }

                if (_disposed || _timeline == null || _timelineRecordingActive)
                {
                    return;
                }

                output = _nodes.Values.FirstOrDefault(item =>
                    item.Output is { IsFileRecorder: false, IsNetworkOutput: false });
                if (output?.Output == null)
                {
                    SetStatus("Add an output before recording into the timeline.", isError: true);
                    return;
                }
            }

            try
            {
                _timelineRecorder = new AudioFileRecorder(
                    path, AudioFileFormat.Wav24, AudioEngineConfig.SampleRate, 2);
            }
            catch (Exception ex)
            {
                SetStatus("Could not start timeline recording: " + ex.Message, isError: true);
                return;
            }

            _timelineRecordingPath = path;
            _timelineRecordingOutput = output.Output;
            _timelineRecordingStartSample = _timeline.PlayheadSample;
            _timelineRecordingLatencyFrames = Math.Clamp(
                (int)Math.Round(output.Output.EstimatedLatencyMs * AudioEngineConfig.SampleRate / 1000.0),
                0,
                AudioEngineConfig.SampleRate / 10);
            _timelineRecordingActive = true;
            _timelineRecordingOutput.MixObserver = OnTimelineRecordMix;
            TimelinePlay();
            SetStatus("Recording output into a new timeline track...");
            PublishTimeline(false);
        }
        catch (Exception ex)
        {
            SetStatus("Could not start timeline recording: " + ex.Message, isError: true);
        }
    }

    private void OnTimelineRecordMix(float[] mix, int channels)
    {
        if (!_timelineRecordingActive || channels != 2 || mix.Length == 0)
        {
            return;
        }

        var recorder = _timelineRecorder;
        if (recorder == null)
        {
            return;
        }

        // OutputNode mixes stereo at the graph rate and the recorder is created
        // at the same rate, so the audio thread can write the ring directly. No
        // converter or list growth belongs in this callback.
        try
        {
            recorder.Write(mix.AsSpan());
        }
        catch
        {
        }
    }

    private void AbortTimelineRecording()
    {
        if (!_timelineRecordingActive)
        {
            return;
        }

        _timelineRecordingActive = false;
        if (_timelineRecordingOutput != null)
        {
            _timelineRecordingOutput.MixObserver = null;
        }

        _timelineRecorder?.Stop();
        _timelineRecorder = null;
        _timelineRecordingPath = null;
        _timelineRecordingOutput = null;
        _timelineRecordingLatencyFrames = 0;
    }

    private void StopTimelineRecording()
    {
        if (!_timelineRecordingActive)
        {
            return;
        }

        _timelineRecordingActive = false;
        if (_timelineRecordingOutput != null)
        {
            _timelineRecordingOutput.MixObserver = null;
        }

        var recorder = _timelineRecorder;
        recorder?.Stop(TimeSpan.FromSeconds(10));
        _timelineRecorder = null;

        string path = _timelineRecordingPath ?? "";
        long start = _timelineRecordingStartSample;
        _timelineRecordingPath = null;
        _timelineRecordingOutput = null;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
            new FileInfo(path).Length <= 44)
        {
            SetStatus(recorder?.LastError ?? "The timeline recording could not be saved.", isError: true);
            return;
        }

        if (recorder?.LastError != null)
        {
            SetStatus($"Recording saved with a warning: {recorder.LastError}");
        }

        if (_timeline == null)
        {
            return;
        }

        var track = AddTimelineTrack("Take");
        if (!_timeline.AddClip(track.Id, path, out string error))
        {
            SetStatus(error, isError: true);
            return;
        }

        var clip = _timeline.Project.Tracks.FirstOrDefault(item => item.Id == track.Id)?.Clips.LastOrDefault();
        if (clip != null)
        {
            int trim = Math.Min(_timelineRecordingLatencyFrames,
                (int)Math.Max(0, clip.LengthSamples - 2));
            if (trim > 0)
            {
                _timeline.UpdateClip(track.Id, clip.Id, null,
                    clip.LengthSamples - trim, trim, null, null, null);
            }

            _timeline.MoveClip(track.Id, clip.Id, start);
        }

        _timelineRecordingLatencyFrames = 0;

        _timeline.SetTrackSolo(track.Id, true);
        PublishTimeline(true);
        PublishGraph();
        SetStatus($"Recorded {Path.GetFileName(path)} into a new timeline track.");
    }

    private void EndTimelineBounce()
    {
        _timelineBounceActive = false;
        _timelineBounceCancel?.Dispose();
        _timelineBounceCancel = null;
        Post("timeline-bounce-progress", new { active = false, progress = 1.0 });
    }

    private void CancelTimelineBounce()
    {
        if (!_timelineBounceActive) return;
        _timelineBounceCancel?.Cancel();
        SetStatus("Canceling timeline render...");
    }

}
