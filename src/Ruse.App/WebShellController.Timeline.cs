using System.IO;
using System.Windows;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private TimelineService? _timeline;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        (string NodeId, int ProcessorIndex, int ParameterIndex), byte> _timelineParameterChanges = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string NodeId, int ProcessorIndex, int ParameterIndex), AudioParameter> _timelineAutomationTargets = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SourceNode> _generatorSources = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ModifierNode> _modifierNodes = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IVst3Processor[]> _timelineInstruments = new();
    private IVst3Processor[][] _timelineInstrumentSnapshot = Array.Empty<IVst3Processor[]>();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _timelineMidiChannels = new();
    private const int TimelineAutomationRingSize = 512;
    private readonly TimelineAutomationWrite[] _timelineAutomationRing =
        new TimelineAutomationWrite[TimelineAutomationRingSize];
    private int _timelineAutomationWrite;
    private int _timelineAutomationRead;
    private long _timelineAutomationDropped;
    private CancellationTokenSource? _timelineAutomationCancel;
    private Task? _timelineAutomationWorker;
    private volatile AudioFileRecorder? _timelineRecorder;
    private string? _timelineRecordingPath;
    private volatile OutputNode? _timelineRecordingOutput;
    private long _timelineRecordingStartSample;
    private int _timelineRecordingLatencyFrames;
    private volatile bool _timelineRecordingActive;
    private bool _timelineRecordingStarting;
    private volatile AudioFileRecorder? _instrumentTakeRecorder;
    private string? _instrumentTakePath;
    private volatile string? _instrumentTakeNodeId;
    private volatile ModifierNode? _instrumentTakeModifier;
    private long _instrumentTakeStartSample;
    private float _instrumentTakeGate = 1f;
    private int _instrumentTakeLatencyFrames;
    private volatile bool _instrumentTakeActive;
    private volatile bool _midiRecordActive;
    private volatile bool _midiBakeActive;
    private volatile string? _midiRecordNodeId;
    private long _midiRecordStartTick;
    private long _midiRecordStartSample;
    private long _midiRecordLimitSample = -1;
    private long _midiRecordEndOverride;
    private long _midiRecordLastPlayhead;
    private int _midiRecordStopRequested;
    private float _midiRecordGate = 1f;
    private int _midiRecordChannelFilter = -1;
    private volatile string? _previewNodeId;
    private float _previewGate = 1f;
    private long _previewUntilTicks;
    private bool _previewRoutingHintShown;
    private readonly object _midiRecordLock = new();
    private readonly List<TimelineMidiNote> _midiRecordNotes = new();
    private readonly Dictionary<(int Channel, int Note), (long StartSample, int Velocity)> _midiRecordHeld = new();
    private readonly List<TimelineMidiControllerEvent> _midiRecordControllers = new();
    private readonly List<TimelineMidiPitchBendEvent> _midiRecordPitchBends = new();
    private readonly Dictionary<(int Channel, int Controller), (int Value, long Tick)> _midiRecordLastController = new();
    private readonly Dictionary<int, (int Value, long Tick)> _midiRecordLastPitchBend = new();
    private const int MaxRecordedMidiNotes = 20000;
    private const int MaxRecordedMidiEvents = 20000;
    private const int MidiControllerThrottleMs = 8;
    private const int TimelineGainEditCoalesceMs = 500;
    private string? _timelineGainEditTrackId;
    private long _timelineGainEditTicks;
    private bool _timelineBounceActive;
    private int _offlinePrepareCount;

    private bool OfflinePrepareActive => Volatile.Read(ref _offlinePrepareCount) > 0;
    private CancellationTokenSource? _timelineBounceCancel;
    private SourceNode? _timelineMetronomeSource;
    private bool _timelineMetronome;
    private bool _timelineCountInActive;
    private bool _timelineCountInWasMetronome;
    private int _timelineCountInBeats = 4;
    private bool _timelineCountInOnRecord;
    private CancellationTokenSource? _timelineCountInCancel;
    private long _lastPlayheadSample = long.MinValue;
    private bool _lastPlayheadPlaying;

    private readonly record struct TimelineAutomationWrite(
        string NodeId, int ProcessorIndex, int ParameterIndex, float Value);

    private TimelineService CreateTimeline()
    {
        var timeline = new TimelineService();
        timeline.SetHistoryLimits(_timelineUndoSteps, _timelineUndoBytes);
        timeline.DecodedAudioBudgetBytes = TimelineAudioBudgetBytes();
        timeline.HistoryTrimmed = () =>
        {
            try
            {
                _window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_disposed)
                    {
                        PruneGeneratedTimelineFiles();
                    }
                }));
            }
            catch
            {
            }
        };
        timeline.ApplyAutomation = ApplyTimelineAutomation;
        timeline.ApplyGeneratorGate = ApplyGeneratorGate;
        timeline.SendTimelineMidi = ApplyTimelineMidi;
        timeline.MidiPanic = ApplyTimelineMidiPanicRealtime;
        timeline.MidiTrackPanic = ApplyTimelineMidiTrackPanicRealtime;
        return timeline;
    }

    private void AttachTimeline(TimelineService timeline)
    {
        _timeline = timeline;
        _timelineGainEditTrackId = null;
        _graph.Timeline = timeline;
        StartTimelineAutomationWorker();
    }

    private void EnsureTimeline()
    {
        if (_timeline != null)
        {
            return;
        }

        AttachTimeline(CreateTimeline());
    }

    private void StartTimelineAutomationWorker()
    {
        if (_timelineAutomationWorker != null)
        {
            return;
        }

        _timelineAutomationCancel = new CancellationTokenSource();
        CancellationToken token = _timelineAutomationCancel.Token;
        _timelineAutomationWorker = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    int read = Volatile.Read(ref _timelineAutomationRead);
                    int write = Volatile.Read(ref _timelineAutomationWrite);
                    int processed = 0;
                    while (read != write && processed < 256)
                    {
                        ApplyTimelineAutomationNow(_timelineAutomationRing[read]);
                        read = (read + 1) % TimelineAutomationRingSize;
                        processed++;
                    }

                    Volatile.Write(ref _timelineAutomationRead, read);
                    if (processed == 0)
                    {
                        await Task.Delay(2, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await Task.Yield();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLog.Warning("Timeline automation worker stopped: " + ex.Message);
            }
        });
    }

    private void StopTimelineAutomationWorker()
    {
        _timelineAutomationCancel?.Cancel();
        _timelineAutomationCancel?.Dispose();
        _timelineAutomationCancel = null;
        _timelineAutomationWorker = null;
    }

    private void ApplyGeneratorGate(string nodeId, float gain)
    {
        // An instrument is a live node when the timeline is stopped: it should
        // still respond to the controller even if it owns timeline tracks.
        if (!(_timeline?.IsPlayingNow ?? false) &&
            _timelineInstruments.TryGetValue(nodeId, out var instruments))
        {
            for (int index = 0; index < instruments.Length; index++)
            {
                if (instruments[index].IsInstrument)
                {
                    gain = 1f;
                    break;
                }
            }
        }

        // An instrument take needs the node open regardless of clip boundaries,
        // so the performance is captured even if it starts outside a clip. Keep
        // the track fader so the baked clip matches the monitored level.
        if (_instrumentTakeActive &&
            string.Equals(_instrumentTakeNodeId, nodeId, StringComparison.Ordinal))
        {
            gain = _instrumentTakeGate;
        }

        if (_midiRecordActive &&
            string.Equals(_midiRecordNodeId, nodeId, StringComparison.Ordinal))
        {
            gain = _midiRecordGate;
        }

        if (Volatile.Read(ref _previewUntilTicks) > Environment.TickCount64 &&
            string.Equals(_previewNodeId, nodeId, StringComparison.Ordinal))
        {
            gain = _previewGate;
        }

        if (_generatorSources.TryGetValue(nodeId, out var source))
        {
            source.TimelineGate = Math.Clamp(gain, 0f, 1f);
            return;
        }

        if (_modifierNodes.TryGetValue(nodeId, out var modifier))
        {
            modifier.TimelineGate = Math.Clamp(gain, 0f, 1f);
        }
    }

    private void ApplyTimelineMidi(
        string nodeId, TimelineService.TimelineMidiEvent[] events, int count)
    {
        if (!_timelineInstruments.TryGetValue(nodeId, out var instruments))
        {
            return;
        }

        int channelFilter = _timelineMidiChannels.TryGetValue(nodeId, out var channel)
            ? channel
            : -1;
        for (int i = 0; i < count; i++)
        {
            var message = events[i];
            if (channelFilter >= 0 && (message.Status & 0x0F) != channelFilter)
            {
                continue;
            }

            foreach (var instrument in instruments)
            {
                instrument.EnqueueMidiRealtime(
                    message.Status, message.Data1, message.Data2, message.SampleOffset);
            }
        }
    }

    private void ApplyTimelineMidiTrackPanic(string nodeId)
    {
        if (_timelineInstruments.TryGetValue(nodeId, out var instruments))
        {
            foreach (var instrument in instruments)
            {
                SendAllNotesOff(instrument);
            }
        }
    }

    private void ApplyTimelineMidiTrackPanicRealtime(string nodeId)
    {
        if (_timelineInstruments.TryGetValue(nodeId, out var instruments))
        {
            foreach (var instrument in instruments)
            {
                SendAllNotesOff(instrument, realtime: true);
            }
        }
    }

    private void ApplyTimelineMidiPanic()
    {
        foreach (var entry in _timelineInstruments)
        {
            foreach (var instrument in entry.Value)
            {
                SendAllNotesOff(instrument);
            }
        }
    }

    private void RefreshTimelineInstrumentSnapshot()
    {
        Volatile.Write(ref _timelineInstrumentSnapshot, _timelineInstruments.Values.ToArray());
    }

    private void ApplyTimelineMidiPanicRealtime()
    {
        var instruments = Volatile.Read(ref _timelineInstrumentSnapshot);
        for (int i = 0; i < instruments.Length; i++)
        {
            var group = instruments[i];
            for (int j = 0; j < group.Length; j++)
            {
                SendAllNotesOff(group[j], realtime: true);
            }
        }
    }

    private void ApplyTimelineAutomation(string nodeId, int processorIndex, int parameterIndex, float value)
    {
        // Called from the graph render thread. A bounded lock-free ring keeps
        // the audio thread free of Channel locks and allocations.
        int write = _timelineAutomationWrite;
        int next = (write + 1) % TimelineAutomationRingSize;
        if (next == Volatile.Read(ref _timelineAutomationRead))
        {
            Interlocked.Increment(ref _timelineAutomationDropped);
            return;
        }

        _timelineAutomationRing[write] =
            new TimelineAutomationWrite(nodeId, processorIndex, parameterIndex, value);
        Volatile.Write(ref _timelineAutomationWrite, next);
    }

    private void ApplyTimelineAutomationNow(TimelineAutomationWrite write)
    {
        if (!_timelineAutomationTargets.TryGetValue(
                (write.NodeId, write.ProcessorIndex, write.ParameterIndex), out var parameter))
        {
            return;
        }

        try
        {
            parameter.Set(Math.Clamp(write.Value, parameter.Min, parameter.Max));
            _timelineParameterChanges[
                (write.NodeId, write.ProcessorIndex, write.ParameterIndex)] = 0;
        }
        catch
        {
        }
    }

    private void PublishSourceState(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { } source)
        {
            return;
        }

        Post("source-state", new SourceStateDto
        {
            Id = id,
            ToneFrequency = source.ToneFrequency,
            ToneWaveform = source.ToneWave.ToString(),
            ToneLevelDb = source.ToneLevelDb,
            MetronomeBpm = source.MetronomeBpm,
            MetronomeBeatsPerBar = source.MetronomeBeatsPerBar,
            SynthFrequency = source.Synth.Frequency,
            SynthWaveform = source.Synth.Waveform.ToString(),
            SynthLevelDb = source.Synth.LevelDb,
            SynthHarmonics = source.Synth.Harmonics,
            SynthDetuneCents = source.Synth.DetuneCents,
            SynthNoise = source.Synth.Noise,
            SynthCutoffHz = source.Synth.CutoffHz,
            SynthResonance = source.Synth.Resonance,
            SynthMovement = source.Synth.Movement,
            SynthLfoRateHz = source.Synth.LfoRateHz,
            SynthStereoWidth = source.Synth.StereoWidth,
        });
    }

    private void FlushTimelineParameterChanges()
    {
        if (_timelineParameterChanges.IsEmpty)
        {
            return;
        }

        var changes = _timelineParameterChanges.Keys.ToArray();
        foreach (var change in changes)
        {
            _timelineParameterChanges.TryRemove(change, out _);
            PublishParameterChange(change.NodeId, change.ProcessorIndex, change.ParameterIndex);
            if (change.ProcessorIndex == -1)
            {
                PublishSourceState(change.NodeId);
            }
        }
    }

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

    private void TimelinePlay()
    {
        EnsureTimeline();
        if (_timeline == null)
        {
            return;
        }

        // Playback stops itself at the last clip. Pressing play again from
        // there starts the timeline over instead of immediately stopping.
        if (!_timeline.HasLoop && _timeline.ContentEndSample > 0 &&
            _timeline.PlayheadSample >= _timeline.ContentEndSample)
        {
            _timeline.Seek(0);
        }

        PrepareTimelinePlayback();
        // A streamed clip can miss its first block if the prefetch worker is
        // still filling the cache. Wait briefly so Play never starts silent.
        _timeline.WaitForStreamingReady(_timeline.PlayheadSample, 100);
        _timeline.Play();
        SyncTimelineVst3Transport(reset: _timeline.PlayheadSample == 0);
        PublishTimeline(false);
    }

    private void TimelineToggle()
    {
        if (_timeline?.IsPlaying == true)
        {
            TimelinePause();
        }
        else
        {
            TimelinePlay();
        }
    }

    /// <summary>
    /// Starts routing, timeline sources and generator sources without moving
    /// the transport. Called before a count-in so the final beat is not
    /// followed by a slow startup.
    /// </summary>
    private void PrepareTimelinePlayback()
    {
        if (_timeline == null)
        {
            return;
        }

        foreach (var output in _graph.Outputs)
        {
            DisableNativeOnSharedOutput(output);
        }

        _graph.Timeline = _timeline;
        if (!_graph.Outputs.Any(output => output.IsRunning))
        {
            StartRouting();
        }
        else
        {
            _graph.StartEngine();
        }

        var timelineSources = _graph.Sources.Where(source => source.Kind == SourceKind.Timeline).ToArray();
        foreach (var source in timelineSources)
        {
            EnsureTimelineSourceRoute(source);
        }

        foreach (var output in _graph.Outputs)
        {
            if (!output.IsRunning &&
                output.Inputs.Any(route => route.Source is { Kind: SourceKind.Timeline }))
            {
                try
                {
                    output.Start();
                }
                catch (Exception ex)
                {
                    SetStatus($"Could not start timeline output '{output.Title}': {ex.Message}", isError: true);
                }
            }
        }

        foreach (var source in timelineSources)
        {
            if (!source.IsRunning)
            {
                source.Start();
            }
        }

        foreach (var track in _timeline.Project.Tracks.Where(track => !string.IsNullOrWhiteSpace(track.GeneratorNodeId)))
        {
            if (_nodes.TryGetValue(track.GeneratorNodeId!, out var generator) &&
                generator.Source != null && !generator.Source.IsRunning)
            {
                generator.Source.Start();
            }
        }

        Ruse.App.Diagnostics.AppLog.Info(
            $"Timeline prepared: sources={timelineSources.Length}, running={timelineSources.Count(source => source.IsRunning)}.");
    }

    private void SyncTimelineVst3Transport(bool reset)
    {
        if (_disposed || _timeline == null)
        {
            return;
        }

        double bpm = Math.Clamp(_timeline.Project.Tempo, 20.0, 300.0);
        bool playing = _timeline.IsPlaying;
        foreach (var entry in _nodes.Values)
        {
            if (entry.Modifier == null || !entry.Vst3TransportEnabled)
            {
                continue;
            }

            foreach (var processor in entry.Modifier.Processors.OfType<IVst3Processor>())
            {
                try
                {
                    processor.SetTempo(bpm);
                    if (reset)
                    {
                        processor.ResetTransportPosition();
                    }

                    processor.SetTransportState(playing);
                }
                catch
                {
                }
            }
        }
    }

    private void TimelinePause()
    {
        if (_timeline == null)
        {
            return;
        }

        CancelTimelineCountIn();
        StopInstrumentTake();
        StopMidiRecord();
        ApplyTimelineMidiPanic();

        foreach (var track in _timeline.Project.Tracks.Where(track => !string.IsNullOrWhiteSpace(track.GeneratorNodeId)))
        {
            ApplyGeneratorGate(track.GeneratorNodeId!, 0f);
        }

        _timeline.Stop();
        SyncTimelineVst3Transport(reset: false);
        PublishTimeline(false);
    }

    private void TimelineStop()
    {
        CancelTimelineCountIn();
        StopInstrumentTake();
        StopMidiRecord();
        StopTimelineRecording();
        ApplyTimelineMidiPanic();
        if (_timeline != null)
        {
            foreach (var track in _timeline.Project.Tracks.Where(track => !string.IsNullOrWhiteSpace(track.GeneratorNodeId)))
            {
                ApplyGeneratorGate(track.GeneratorNodeId!, 0f);
            }

            _timeline.Stop();
            _timeline.Seek(0);
            SyncTimelineVst3Transport(reset: true);
        }

        PublishTimeline(false);
    }

    private void SetTimelineMetronome(bool enabled)
    {
        if (enabled == _timelineMetronome)
        {
            PublishTimeline(false);
            return;
        }

        if (!enabled)
        {
            StopTimelineMetronome();
            PublishTimeline(false);
            return;
        }

        if (_timeline == null)
        {
            return;
        }

        var outputs = _graph.Outputs
            .Where(output => !output.IsFileRecorder && !output.IsNetworkOutput)
            .ToArray();
        if (outputs.Length == 0)
        {
            SetStatus("Add an output before enabling the metronome.", isError: true);
            return;
        }

        var source = new SourceNode("Metronome", SourceKind.Tone);
        source.SetMetronome(
            TimelineMetronomeTempo(),
            _timeline.Project.TimeSignatureNumerator);
        _graph.AddSource(source);
        foreach (var output in outputs)
        {
            _graph.Connect(source, output, 1f);
        }

        source.Start();
        _timelineMetronomeSource = source;
        _timelineMetronome = true;
        PublishTimeline(false);
    }

    private void StopTimelineMetronome()
    {
        var source = _timelineMetronomeSource;
        _timelineMetronomeSource = null;
        _timelineMetronome = false;
        if (source == null)
        {
            return;
        }

        foreach (var output in _graph.Outputs)
        {
            _graph.Disconnect(source, output);
        }

        source.Stop();
        source.Dispose();
        _graph.RemoveSource(source, invalidateEngine: true);
    }

    private void CancelTimelineCountIn()
    {
        if (!_timelineCountInActive)
        {
            return;
        }

        _timelineCountInCancel?.Cancel();
        _timelineCountInActive = false;
        if (!_timelineCountInWasMetronome)
        {
            StopTimelineMetronome();
        }
    }

    private void SetTimelineCountInBeats(int beats)
    {
        _timelineCountInBeats = Math.Clamp(beats, 1, 16);
        PublishTimeline(false);
    }

    private void SetTimelineCountInOnRecord(bool enabled)
    {
        _timelineCountInOnRecord = enabled;
        PublishTimeline(false);
    }

    private async void TimelineCountIn()
    {
        if (_timeline == null || _timeline.IsPlaying || _timelineCountInActive)
        {
            return;
        }

        try
        {
            if (await RunTimelineCountInAsync().ConfigureAwait(true))
            {
                TimelinePlay();
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                SetStatus("Count-in failed: " + ex.Message, isError: true);
            }
        }
    }

    /// <summary>
    /// Runs the metronome count-in and returns true when it finished without
    /// being cancelled. Callers decide what to start afterwards.
    /// </summary>
    private async Task<bool> RunTimelineCountInAsync()
    {
        EnsureTimeline();
        if (_timeline == null || _timelineCountInActive)
        {
            return false;
        }

        bool wasMetronome = _timelineMetronome;
        if (!wasMetronome)
        {
            SetTimelineMetronome(true);
            if (!_timelineMetronome)
            {
                return false;
            }
        }

        _timelineCountInActive = true;
        _timelineCountInWasMetronome = wasMetronome;
        var cancel = new CancellationTokenSource();
        _timelineCountInCancel = cancel;
        double bpm = TimelineMetronomeTempo();
        int beats = Math.Clamp(_timelineCountInBeats, 1, 16);
        int denominator = _timeline?.Project.TimeSignatureDenominator ?? 4;
        double beatMs = 60_000.0 / bpm * (4.0 / Math.Max(1, denominator));
        SetStatus($"Count-in: {beats} beats...");
        PublishTimeline(false);
        bool completed = false;
        try
        {
            await Task.Delay((int)Math.Round(beats * beatMs), cancel.Token)
                .ConfigureAwait(true);
            completed = true;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_timelineCountInCancel, cancel))
            {
                _timelineCountInCancel = null;
            }

            cancel.Dispose();
        }

        if (!completed || !_timelineCountInActive)
        {
            _timelineCountInActive = false;
            if (!wasMetronome)
            {
                StopTimelineMetronome();
            }

            PublishTimeline(false);
            return false;
        }

        _timelineCountInActive = false;
        if (!_timelineMetronome)
        {
            return false;
        }

        if (!wasMetronome)
        {
            StopTimelineMetronome();
        }

        PublishTimeline(false);
        return true;
    }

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

        // OutputNode mixes 48 kHz stereo and the recorder is created at the
        // same rate, so the audio thread can write the ring directly. No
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






internal sealed class TimelineAutomationPointsPayload
{
    public string TrackId { get; set; } = "";
    public string LaneId { get; set; } = "";
    public List<TimelineAutomationPoint> Points { get; set; } = new();
}
