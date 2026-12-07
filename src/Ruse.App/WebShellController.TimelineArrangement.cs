using System.IO;
using System.Windows;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private bool TimelineHasMidiClips() =>
        _timeline?.Project.Tracks.Any(track => track.Clips.Any(clip => clip.IsMidi)) == true;

    private float TimelineMetronomeTempo()
    {
        if (_timeline == null)
        {
            return 120f;
        }

        double tempo = _timeline.Project.Tempo > 0 ? _timeline.Project.Tempo : 120;
        int denominator = _timeline.Project.TimeSignatureDenominator is 1 or 2 or 4 or 8 or 16
            ? _timeline.Project.TimeSignatureDenominator
            : 4;
        return (float)(tempo * denominator / 4.0);
    }

    private void SyncTimelineMetronome()
    {
        if (_timeline == null || _timelineMetronomeSource == null)
        {
            return;
        }

        _timelineMetronomeSource.SetMetronome(
            TimelineMetronomeTempo(),
            _timeline.Project.TimeSignatureNumerator);
    }

    private void TimelineSetTempo(double tempo, bool remember = true, bool publish = true)
    {
        if (_timeline != null && _timeline.SetTempo(tempo, remember))
        {
            _timelineMetronomeSource?.SetMetronome(
                TimelineMetronomeTempo(),
                _timeline.Project.TimeSignatureNumerator);
            SyncTempoToProcessors();
            SyncTimelineVst3Transport(reset: false);
            if (publish)
            {
                PublishTimeline(false);
            }
        }
    }

    private void TimelineSetTimeSignature(int numerator, int denominator)
    {
        if (_timeline == null || !_timeline.SetTimeSignature(numerator, denominator))
        {
            return;
        }

        _timelineMetronomeSource?.SetMetronome(
            TimelineMetronomeTempo(),
            _timeline.Project.TimeSignatureNumerator);
        PublishTimeline(false);
    }

    private void AddTimelineMarker(BridgeMessage message)
    {
        if (_timeline == null)
        {
            return;
        }

        long start = (long)Number(message, "startSample", _timeline.PlayheadSample);
        long? end = OptionalLong(message, "endSample");
        if (end.HasValue && end.Value <= start)
        {
            end = null;
        }

        _timeline.AddMarker(start, end, String(message, "name", ""));
        PublishTimeline(false);
    }

    private void UpdateTimelineMarker(BridgeMessage message)
    {
        if (_timeline == null)
        {
            return;
        }

        string id = String(message, "id");
        long? start = message.Payload.TryGetProperty("startSample", out var startValue) && startValue.TryGetDouble(out double startNumber)
            ? (long)startNumber
            : null;
        long? end = message.Payload.TryGetProperty("endSample", out var endValue) && endValue.TryGetDouble(out double endNumber)
            ? (long)endNumber
            : null;
        string? name = message.Payload.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == System.Text.Json.JsonValueKind.String
            ? nameValue.GetString()
            : null;
        if (_timeline.UpdateMarker(id, start, end, name))
        {
            PublishTimeline(false);
        }
    }

    private void RemoveTimelineMarker(string id)
    {
        if (_timeline?.RemoveMarker(id) == true)
        {
            PublishTimeline(false);
        }
    }

    private void SnapshotTimelineClips(BridgeMessage message)
    {
        if (_timeline == null ||
            !message.Payload.TryGetProperty("clips", out var clips) ||
            clips.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return;
        }

        var items = new List<(string TrackId, string ClipId)>();
        foreach (var item in clips.EnumerateArray())
        {
            if (item.TryGetProperty("trackId", out var trackValue) &&
                item.TryGetProperty("clipId", out var clipValue) &&
                trackValue.GetString() is { } trackId &&
                clipValue.GetString() is { } clipId)
            {
                items.Add((trackId, clipId));
            }
        }

        _timeline.SnapshotClips(items);
    }

    private void PasteTimelineClips(BridgeMessage message)
    {
        if (_timeline == null ||
            !message.Payload.TryGetProperty("placements", out var placements) ||
            placements.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return;
        }

        var target = new List<(string TrackId, long StartSample)>();
        foreach (var item in placements.EnumerateArray())
        {
            if (item.TryGetProperty("trackId", out var trackValue) &&
                item.TryGetProperty("startSample", out var startValue) &&
                trackValue.GetString() is { } trackId &&
                startValue.TryGetDouble(out double start))
            {
                target.Add((trackId, (long)start));
            }
        }

        if (_timeline.PasteClipboard(target))
        {
            PublishTimeline(false);
        }
    }

    private async void NormalizeTimelineClip(string trackId, string clipId)
    {
        if (_timeline == null)
        {
            return;
        }

        TimelineService timeline = _timeline;
        bool ok;
        float gain;
        string error;
        try
        {
            (ok, gain, error) = await Task.Run(() =>
                timeline.NormalizeClip(trackId, clipId, out float value, out string message)
                    ? (true, value, "")
                    : (false, 1f, message));
        }
        catch (Exception ex)
        {
            ok = false;
            gain = 1f;
            error = ex.Message;
        }

        if (ok)
        {
            PublishTimeline(false);
            string message = $"Normalized clip to {20.0 * Math.Log10(Math.Max(0.0001f, gain)):0.0} dB gain.";
            SetStatus(message);
            ShowToast(message);
        }
        else
        {
            SetStatus(error, isError: true);
        }
    }

    private async void ReverseTimelineClip(string trackId, string clipId)
    {
        if (_timeline == null)
        {
            return;
        }

        string path = NextRecordingPath(AudioFileFormat.Wav24);
        SetStatus("Reversing timeline clip...");
        bool ok;
        string error;
        try
        {
            TimelineService timeline = _timeline;
            (ok, error) = await Task.Run(() => timeline.ReverseClip(trackId, clipId, path, out string message)
                ? (true, "")
                : (false, message));
        }
        catch (Exception ex)
        {
            ok = false;
            error = ex.Message;
        }

        if (ok)
        {
            RegisterGeneratedTimelineFile(path);
            PublishTimeline(false);
            SetStatus($"Reversed clip to {Path.GetFileName(path)}.");
            ShowToast("Clip reversed.");
        }
        else
        {
            SetStatus(error, isError: true);
        }
    }

    private async void ConsolidateTimeline(BridgeMessage message)
    {
        if (_timeline == null)
        {
            return;
        }

        var selections = new List<(string TrackId, string ClipId)>();
        if (message.Payload.TryGetProperty("clips", out var clips) &&
            clips.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in clips.EnumerateArray())
            {
                if (item.TryGetProperty("trackId", out var trackValue) &&
                    item.TryGetProperty("clipId", out var clipValue) &&
                    trackValue.GetString() is { } trackId &&
                    clipValue.GetString() is { } clipId)
                {
                    selections.Add((trackId, clipId));
                }
            }
        }

        long startSample = 0;
        long rangeStart = (long)Number(message, "startSample", -1);
        long rangeEnd = (long)Number(message, "endSample", -1);
        string path = NextRecordingPath(AudioFileFormat.Wav24);
        SetStatus("Consolidating timeline selection...");
        bool ok;
        float[] audio;
        string error;
        try
        {
            TimelineService timeline = _timeline;
            (ok, audio, startSample, _, error) = await Task.Run(() =>
            {
                if (selections.Count > 0)
                {
                    bool success = timeline.ConsolidateClips(
                        selections, path, out long start, out long length,
                        out float[] rendered, out string message);
                    return (success, rendered, start, length, success ? "" : message);
                }

                bool rangeSuccess = timeline.ConsolidateRange(
                    rangeStart, rangeEnd, path, out float[] rangeAudio, out string rangeError);
                return (rangeSuccess, rangeAudio, rangeStart, rangeEnd - rangeStart,
                    rangeSuccess ? "" : rangeError);
            });
        }
        catch (Exception ex)
        {
            ok = false;
            audio = Array.Empty<float>();
            error = ex.Message;
        }

        if (!ok)
        {
            SetStatus(error, isError: true);
            return;
        }

        bool clipAdded = false;
        try
        {
            var track = AddTimelineTrack("Consolidated");
            _timeline.SetTrackMuted(track.Id, true);
            if (!_timeline.AddClipFromAudio(track.Id, path, audio, out string importError,
                    Math.Max(0, startSample)))
            {
                RemoveTimelineTrack(track.Id);
                TryDeleteTimelineFile(path);
                SetStatus(importError, isError: true);
                return;
            }

            clipAdded = true;
            RegisterGeneratedTimelineFile(path);
            PublishTimeline(true);
            PublishGraph();
            SetStatus("Consolidated clip created on a muted track. Unmute it to use the render.");
            ShowToast("Consolidated clip created on a muted track.");
        }
        catch (Exception ex)
        {
            if (!clipAdded)
            {
                TryDeleteTimelineFile(path);
            }

            SetStatus("Could not add the consolidated clip: " + ex.Message, isError: true);
        }
    }

    private void TimelineSetLoop(long? startSample, long? endSample)
    {
        _timeline?.SetLoop(startSample, endSample);
        ApplyTimelineMidiPanic();
        PublishTimeline(false);
    }

    private void PublishTimeline(bool includePeaks = true)
    {
        RefreshTimelineAutomationTargets();
        if (_timeline == null)
        {
            Post("timeline", new
            {
                project = new TimelineProject(),
                playheadSample = 0L,
                playing = false,
                sampleRate = AudioEngineConfig.SampleRate,
                canUndo = false,
                canRedo = false,
                recording = false,
                metronome = false,
                countInBeats = _timelineCountInBeats,
                countInOnRecord = _timelineCountInOnRecord,
            });
            UpdateMidiTransportFeedback();
            return;
        }

        Post("timeline", new
        {
            project = _timeline.SnapshotProject(includePeaks),
            playheadSample = _timeline.PlayheadSample,
            playing = _timeline.IsPlaying,
            sampleRate = _timeline.SampleRate,
            canUndo = _timeline.CanUndo,
            canRedo = _timeline.CanRedo,
            recording = _timelineRecordingActive,
            metronome = _timelineMetronome,
            countInBeats = _timelineCountInBeats,
        });
        UpdateMidiTransportFeedback();
    }

    /// <summary>
    /// Playback should end when the last clip has played. Effects keep their
    /// tails because only the transport stops; the graph keeps rendering.
    /// </summary>
    private bool ShouldStopTimelineAtEnd(long sample)
    {
        if (_timeline == null || _timeline.HasLoop || _timelineMetronome ||
            _timelineRecordingActive || _timelineRecordingStarting ||
            _midiRecordActive || _midiRecordStarting ||
            _instrumentTakeActive || _instrumentTakeStarting)
        {
            return false;
        }

        long end = _timeline.ContentEndSample;
        return end > 0 && sample >= end;
    }

    private void PublishTimelinePlayhead()
    {
        if (_timeline == null)
        {
            return;
        }

        long sample = _timeline.PlayheadSample;
        bool playing = _timeline.IsPlaying;
        if (playing && ShouldStopTimelineAtEnd(sample))
        {
            long end = _timeline.ContentEndSample;
            if (sample > end)
            {
                _timeline.Seek(end);
                sample = end;
            }

            TimelinePause();
            playing = false;
        }

        if (!playing && sample == _lastPlayheadSample && !_lastPlayheadPlaying)
        {
            return;
        }

        _lastPlayheadSample = sample;
        _lastPlayheadPlaying = playing;
        if (playing)
        {
            _timeline.PrefetchAhead(sample);
        }

        Post("timeline-playhead", new
        {
            playheadSample = sample,
            playing,
        });
    }
}
