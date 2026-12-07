using System.IO;
using System.Windows;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void OpenTimeline()
    {
        EnsureTimeline();
        PublishTimeline(false);
    }

    private TimelineTrack AddTimelineTrack(string? name = null)
    {
        EnsureTimeline();
        var track = _timeline!.AddTrack(name);
        var source = new SourceNode(track.Name, SourceKind.Timeline);
        var position = FindFreeNodePosition(80, 160 + _timeline.Project.Tracks.Count * 120, 220, 160);
        var entry = RegisterSource(source, position.X, position.Y);
        _timeline.AttachSource(track.Id, source);

        var output = _nodes.Values.FirstOrDefault(item =>
            item.Output is { IsFileRecorder: false, IsNetworkOutput: false });
        if (output != null)
        {
            ConnectNodes(entry.Id, output.Id, "direct");
            SetStatus($"{track.Name}: connected to {output.Title}. Add effects on the route as usual.");
        }
        else
        {
            SetStatus($"{track.Name}: add an output and connect it before pressing play.", isError: true);
        }

        PublishTimeline(false);
        PublishGraph();
        return track;
    }

    private void AddTimelineClip(string trackId)
    {
        EnsureTimeline();
        if (string.IsNullOrWhiteSpace(trackId))
        {
            trackId = _timeline!.Project.Tracks.FirstOrDefault()?.Id ?? "";
        }

        if (string.IsNullOrWhiteSpace(trackId))
        {
            AddTimelineTrack();
            trackId = _timeline!.Project.Tracks.Last().Id;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import timeline clip",
            Filter = "Audio files (*.wav;*.mp3;*.flac;*.m4a;*.aac;*.ogg)|*.wav;*.mp3;*.flac;*.m4a;*.aac;*.ogg|All files (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Samples),
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        AddTimelineClipPath(trackId, dialog.FileName, null);
    }

    private void UpdateTimelineTrack(string trackId, float gain, bool muted, bool solo)
    {
        if (_timeline == null)
        {
            return;
        }

        var track = _timeline.Project.Tracks.FirstOrDefault(item =>
            string.Equals(item.Id, trackId, StringComparison.Ordinal));
        bool gainOnly = track != null && track.Muted == muted && track.Solo == solo;
        long now = Environment.TickCount64;
        bool coalesce = gainOnly &&
            string.Equals(_timelineGainEditTrackId, trackId, StringComparison.Ordinal) &&
            now - _timelineGainEditTicks < TimelineGainEditCoalesceMs;
        if (!_timeline.UpdateTrack(trackId, gain, muted, solo, remember: !coalesce))
        {
            return;
        }

        if (gainOnly)
        {
            _timelineGainEditTrackId = trackId;
            _timelineGainEditTicks = now;
        }
        else
        {
            _timelineGainEditTrackId = null;
        }

        var updated = _timeline.Project.Tracks.FirstOrDefault(item =>
            string.Equals(item.Id, trackId, StringComparison.Ordinal));
        Post("timeline-track", new
        {
            trackId,
            gain = updated?.Gain ?? Math.Clamp(gain, 0f, 2f),
            muted = updated?.Muted ?? muted,
            solo = updated?.Solo ?? solo,
            canUndo = _timeline.CanUndo,
            canRedo = _timeline.CanRedo,
        });
    }

    private void UpdateTimelineClip(BridgeMessage message)
    {
        if (_timeline == null)
        {
            return;
        }

        string trackId = String(message, "trackId");
        string clipId = String(message, "clipId");
        if (_timeline.UpdateClip(trackId, clipId,
            OptionalLong(message, "startSample"),
            OptionalLong(message, "lengthSamples"),
            OptionalLong(message, "sourceOffsetSamples"),
            OptionalFloat(message, "gain"),
            OptionalInt(message, "fadeInSamples"),
            OptionalInt(message, "fadeOutSamples"),
            OptionalFloat(message, "pitchSemitones")))
        {
            PublishTimeline(false);
        }
    }

    private async void StretchTimelineClip(BridgeMessage message)
    {
        if (_timeline == null)
        {
            return;
        }

        string trackId = String(message, "trackId");
        string clipId = String(message, "clipId");
        long lengthSamples = (long)Number(message, "lengthSamples");
        if (lengthSamples <= 0)
        {
            return;
        }

        string path = NextRecordingPath(AudioFileFormat.Wav24);
        SetStatus("Stretching timeline clip...");
        bool ok;
        string error;
        try
        {
            TimelineService timeline = _timeline;
            (ok, error) = await Task.Run(() =>
            {
                bool success = timeline.StretchClip(trackId, clipId, lengthSamples, path, out string message);
                return (success, message);
            });
        }
        catch (Exception ex)
        {
            ok = false;
            error = ex.Message;
        }

        if (ok)
        {
            RegisterGeneratedTimelineFile(path);
            string stretched = $"Stretched clip to {lengthSamples / (double)AudioEngineConfig.SampleRate:0.00}s.";
            SetStatus(stretched);
            ShowToast(stretched);
            PublishTimeline(false);
        }
        else
        {
            SetStatus(error, isError: true);
            ShowToast(error, isError: true);
        }
    }

    private void AddTimelineAutomationLane(BridgeMessage message)
    {
        EnsureTimeline();
        try
        {
            _timeline!.AddAutomationLane(
                String(message, "trackId"),
                String(message, "nodeId"),
                (int)Number(message, "processorIndex"),
                (int)Number(message, "parameterIndex"),
                (float)Number(message, "value"));
            PublishTimeline(false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
    }

    private void SetTimelineAutomationPoints(BridgeMessage message)
    {
        if (_timeline == null)
        {
            return;
        }

        var payload = Payload<TimelineAutomationPointsPayload>(message);
        if (payload == null || !_timeline.SetAutomationPoints(payload.TrackId, payload.LaneId, payload.Points))
        {
            return;
        }

        PublishTimeline(false);
    }

    private void RemoveTimelineAutomationLane(string trackId, string laneId)
    {
        if (_timeline != null && _timeline.RemoveAutomationLane(trackId, laneId))
        {
            PublishTimeline(false);
        }
    }

    private void TimelineUndo()
    {
        if (_timeline != null && _timeline.Undo())
        {
            SyncTimelineMetronome();
            SyncTimelineTrackNames();
            PublishTimeline(true);
            PublishGraph();
            PruneGeneratedTimelineFiles();
        }
    }

    private void TimelineRedo()
    {
        if (_timeline != null && _timeline.Redo())
        {
            SyncTimelineMetronome();
            SyncTimelineTrackNames();
            PublishTimeline(true);
            PublishGraph();
            PruneGeneratedTimelineFiles();
        }
    }

    private static long? OptionalLong(BridgeMessage message, string name)
    {
        return message.Payload.TryGetProperty(name, out var value) && value.TryGetDouble(out double number)
            ? (long)number
            : null;
    }

    private static int? OptionalInt(BridgeMessage message, string name)
    {
        return message.Payload.TryGetProperty(name, out var value) && value.TryGetDouble(out double number)
            ? (int)number
            : null;
    }

    private static float? OptionalFloat(BridgeMessage message, string name)
    {
        return message.Payload.TryGetProperty(name, out var value) && value.TryGetDouble(out double number)
            ? (float)number
            : null;
    }

    private void RemoveTimelineClip(string trackId, string clipId)
    {
        if (_timeline == null)
        {
            return;
        }

        if (_timeline.RemoveClip(trackId, clipId))
        {
            PublishTimeline(false);
            PruneGeneratedTimelineFiles();
        }
    }

    private void SplitTimelineClip(string trackId, string clipId, long sample)
    {
        if (_timeline?.SplitClip(trackId, clipId, sample) == true)
        {
            PublishTimeline(false);
        }
        else
        {
            SetStatus("Place the playhead inside the clip before splitting.", isError: true);
        }
    }

    private void DuplicateTimelineClip(string trackId, string clipId)
    {
        if (_timeline?.DuplicateClip(trackId, clipId) == true)
        {
            PublishTimeline(false);
        }
    }

    private void CrossfadeTimelineClip(string trackId, string clipId)
    {
        if (_timeline?.CrossfadeClip(trackId, clipId) == true)
        {
            PublishTimeline(false);
        }
    }

    private void MoveTimelineClip(string trackId, string clipId, long startSample)
    {
        if (_timeline == null)
        {
            return;
        }

        if (_timeline.MoveClip(trackId, clipId, startSample))
        {
            PublishTimeline(false);
        }
    }

    private void MoveTimelineClipToTrack(string fromTrackId, string toTrackId,
        string clipId, long startSample)
    {
        if (_timeline == null)
        {
            return;
        }

        if (_timeline.MoveClipToTrack(fromTrackId, toTrackId, clipId, startSample))
        {
            PublishTimeline(false);
        }
    }

    private void AddTimelineGenerator(string nodeId, string trackId, long startSample)
    {
        if (!_nodes.TryGetValue(nodeId, out var entry))
        {
            SetStatus("Drop a generator or VST3 instrument node on the timeline.", isError: true);
            return;
        }

        bool isInstrument = entry.Modifier?.Processors
            .OfType<IVst3Processor>()
            .Any(processor => processor.IsInstrument) == true;
        bool isGeneratorSource = entry.Source is { } sourceNode &&
            (sourceNode.IsMetronome || sourceNode.Kind is SourceKind.Tone or SourceKind.Synth);
        if (!isInstrument && !isGeneratorSource)
        {
            SetStatus("Drag a tone, synth, metronome, or VST3 instrument node to the timeline.", isError: true);
            return;
        }

        string title = entry.Source?.Title ?? entry.Title;
        EnsureTimeline();
        if (_timeline == null) return;
        var track = _timeline.Project.Tracks.FirstOrDefault(item => item.GeneratorNodeId == nodeId);
        if (track == null)
        {
            track = _timeline.AddGeneratorTrack(nodeId, title);
        }

        if (!_timeline.AddGeneratorClip(track.Id, startSample, AudioEngineConfig.SampleRate * 4, title, out string error))
        {
            SetStatus(error, isError: true);
            return;
        }

        if (entry.Source != null)
        {
            entry.Source.TimelineGate = 0f;
        }

        if (entry.Modifier != null)
        {
            entry.Modifier.TimelineGate = 0f;
        }

        if (!_links.Any(link => link.From == nodeId && link.Enabled))
        {
            var output = _nodes.Values.FirstOrDefault(item =>
                item.Output is { IsFileRecorder: false, IsNetworkOutput: false });
            if (output != null)
            {
                ConnectEntries(entry, output, publish: false);
            }
        }

        if (entry.Source is { IsRunning: false } source && !isInstrument)
        {
            source.Start();
        }

        PublishTimeline(true);
        PublishGraph();
        SetStatus(isInstrument
            ? $"{title}: on the timeline. Press Record take, then play your MIDI controller."
            : $"Added {title} to the timeline. Drag the right edge or edit Length (ms) to set its duration.");
    }

}
