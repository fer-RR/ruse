using System.IO;
using System.Threading;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private bool _instrumentTakeStarting;
    private bool _midiRecordStarting;

    private void ToggleInstrumentTake(string id)
    {
        if (_instrumentTakeActive)
        {
            if (string.Equals(_instrumentTakeNodeId, id, StringComparison.Ordinal))
            {
                StopInstrumentTake();
            }
            else
            {
                SetStatus("Stop the current take before starting another.", isError: true);
            }
        }
        else if (_instrumentTakeStarting)
        {
            CancelTimelineCountIn();
            SetStatus("Take cancelled.");
        }
        else
        {
            _ = StartInstrumentTakeAsync(id);
        }

        PublishTimeline(false);
    }

    private async Task StartInstrumentTakeAsync(string id)
    {
        try
        {
            EnsureTimeline();
            if (_timeline == null || _instrumentTakeActive || _instrumentTakeStarting)
            {
                return;
            }

            if (_timelineRecordingActive || _timelineRecordingStarting)
            {
                SetStatus("Stop the timeline recording before recording an instrument take.", isError: true);
                return;
            }

            if (_midiRecordActive || _midiRecordStarting)
            {
                SetStatus("Stop the MIDI take before recording an audio take.", isError: true);
                return;
            }

            if (_timelineBounceActive || OfflinePrepareActive || _freezingSources.Count > 0 ||
                _midiBakeActive)
            {
                SetStatus("Wait for the offline render, freeze or MIDI bake to finish before recording a take.", isError: true);
                return;
            }

            if (!_nodes.TryGetValue(id, out var entry) ||
                entry.Modifier is not { } initialModifier ||
                !initialModifier.Processors.OfType<IVst3Processor>().Any(processor => processor.IsInstrument))
            {
                SetStatus("Record take is available for VST3 instrument nodes.", isError: true);
                return;
            }

            if (!initialModifier.Enabled)
            {
                SetStatus($"{entry.Title}: enable the instrument before recording a take.", isError: true);
                return;
            }

            if (!_settings.MidiEnabled || !_midi.IsOpen)
            {
                SetStatus("Enable MIDI input and select a device before recording an instrument take.", isError: true);
                return;
            }

            if (!entry.Vst3MidiEnabled)
            {
                entry.Vst3MidiEnabled = true;
                entry.Vst3MidiConfigured = true;
                RefreshVst3MidiTargets();
            }

            if (!_graph.Outputs.Any(output => output.IsRunning))
            {
                StartRouting();
            }

            if (!_links.Any(link => link.From == id && link.Enabled))
            {
                var output = _nodes.Values.FirstOrDefault(item =>
                    item.Output is { IsFileRecorder: false, IsNetworkOutput: false });
                if (output == null)
                {
                    SetStatus("Add a speakers or headphones output before recording a take.", isError: true);
                    return;
                }

                ConnectEntries(entry, output, publish: false);
            }

            var modifier = initialModifier;
            string path = NextRecordingPath(AudioFileFormat.Wav24);
            if (!DiskSpace.Ensure(path, DiskSpace.RecordingReserveBytes, out string spaceError))
            {
                SetStatus("Not enough disk space to record the take: " + spaceError, isError: true);
                return;
            }

            if (_timelineCountInOnRecord && !_timeline.IsPlaying)
            {
                PrepareTimelinePlayback();
                _instrumentTakeStarting = true;
                bool counted;
                try
                {
                    counted = await RunTimelineCountInAsync().ConfigureAwait(true);
                }
                finally
                {
                    _instrumentTakeStarting = false;
                }

                if (!counted)
                {
                    if (!_disposed)
                    {
                        SetStatus("Take cancelled.");
                    }

                    return;
                }

                if (_disposed || _instrumentTakeActive || _timeline == null)
                {
                    return;
                }

                if (!_nodes.TryGetValue(id, out entry) ||
                    entry.Modifier is not { } restoredModifier ||
                    !restoredModifier.Processors.OfType<IVst3Processor>().Any(
                        processor => processor.IsInstrument))
                {
                    return;
                }

                modifier = restoredModifier;
            }

            if (!_settings.MidiEnabled || !_midi.IsOpen)
            {
                SetStatus("MIDI input is no longer available. Take cancelled.", isError: true);
                return;
            }

            if (!modifier.Enabled)
            {
                SetStatus($"{entry.Title}: enable the instrument before recording a take.", isError: true);
                return;
            }

            AudioFileRecorder recorder;
            try
            {
                recorder = new AudioFileRecorder(
                    path, AudioFileFormat.Wav24, AudioEngineConfig.SampleRate, 2);
            }
            catch (Exception ex)
            {
                SetStatus("Could not start the take: " + ex.Message, isError: true);
                return;
            }

            int latencyFrames = 0;
            foreach (var processor in modifier.Snapshot())
            {
                latencyFrames += Math.Max(0, processor.LatencySamples);
            }

            _instrumentTakeRecorder = recorder;
            _instrumentTakePath = path;
            _instrumentTakeNodeId = id;
            _instrumentTakeModifier = modifier;
            _instrumentTakeStartSample = _timeline.PlayheadSample;
            _instrumentTakeGate = Math.Clamp(
                _timeline.Project.Tracks
                    .FirstOrDefault(track => string.Equals(
                        track.GeneratorNodeId, id, StringComparison.Ordinal))?.Gain ?? 1f,
                0f, 1f);
            _instrumentTakeLatencyFrames = Math.Clamp(
                latencyFrames, 0, AudioEngineConfig.SampleRate / 10);
            _instrumentTakeActive = true;
            modifier.MixObserver = OnInstrumentTakeMix;
            modifier.TimelineGate = 1f;
            TimelinePlay();
            SetStatus($"{entry.Title}: recording a take. Play your MIDI controller, then press Record take to stop.");
            PublishGraph();
        }
        catch (Exception ex)
        {
            SetStatus("Could not start the take: " + ex.Message, isError: true);
        }
    }

    private void OnInstrumentTakeMix(float[] block, int channels)
    {
        if (!_instrumentTakeActive || channels != 2)
        {
            return;
        }

        var recorder = _instrumentTakeRecorder;
        if (recorder == null || block.Length == 0)
        {
            return;
        }

        try
        {
            recorder.Write(block.AsSpan());
        }
        catch
        {
        }
    }

    private void StopInstrumentTake()
    {
        if (!_instrumentTakeActive)
        {
            return;
        }

        _instrumentTakeActive = false;
        var modifier = _instrumentTakeModifier;
        if (modifier != null)
        {
            modifier.MixObserver = null;
        }

        _instrumentTakeModifier = null;
        var recorder = _instrumentTakeRecorder;
        _instrumentTakeRecorder = null;
        recorder?.Stop(TimeSpan.FromSeconds(10));

        string path = _instrumentTakePath ?? "";
        string nodeId = _instrumentTakeNodeId ?? "";
        long start = _instrumentTakeStartSample;
        int latency = _instrumentTakeLatencyFrames;
        _instrumentTakePath = null;
        _instrumentTakeNodeId = null;
        _instrumentTakeLatencyFrames = 0;
        _instrumentTakeGate = 1f;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
            new FileInfo(path).Length <= 44)
        {
            SetStatus(recorder?.LastError ?? "The instrument take could not be saved.", isError: true);
            PublishGraph();
            return;
        }

        if (_timeline == null)
        {
            TryDeleteTimelineFile(path);
            return;
        }

        string title = _nodes.TryGetValue(nodeId, out var entry) ? entry.Title : "Instrument";
        TimelineTrack track;
        try
        {
            track = AddTimelineTrack($"{title} take");
        }
        catch (Exception ex)
        {
            SetStatus("Could not create the take track: " + ex.Message, isError: true);
            TryDeleteTimelineFile(path);
            PublishGraph();
            return;
        }

        if (!_timeline.AddClip(track.Id, path, out string error))
        {
            SetStatus(error, isError: true);
            TryDeleteTimelineFile(path);
            PublishGraph();
            return;
        }

        var clip = _timeline.Project.Tracks
            .FirstOrDefault(item => item.Id == track.Id)?.Clips.LastOrDefault();
        if (clip != null)
        {
            int trim = Math.Min(latency, (int)Math.Max(0, clip.LengthSamples - 2));
            if (trim > 0)
            {
                _timeline.UpdateClip(track.Id, clip.Id, null,
                    clip.LengthSamples - trim, trim, null, null, null);
            }

            _timeline.MoveClip(track.Id, clip.Id, start);
        }

        RegisterGeneratedTimelineFile(path);

        // Bake: the clip becomes the performance, so bypass the live instrument.
        if (_nodes.TryGetValue(nodeId, out var live) && live.Modifier != null)
        {
            SetEffectEnabled(nodeId, false);
        }

        PublishTimeline(true);
        PublishGraph();
        string baked = $"Take baked into {Path.GetFileName(path)} on '{track.Name}'. The live instrument is bypassed.";
        SetStatus(baked);
        ShowToast($"Take baked: {track.Name}");
    }

    private void AbortInstrumentTake()
    {
        if (!_instrumentTakeActive)
        {
            return;
        }

        _instrumentTakeActive = false;
        var modifier = _instrumentTakeModifier;
        if (modifier != null)
        {
            modifier.MixObserver = null;
        }

        _instrumentTakeModifier = null;
        var recorder = _instrumentTakeRecorder;
        _instrumentTakeRecorder = null;
        recorder?.Stop();
        _instrumentTakeNodeId = null;
        _instrumentTakeLatencyFrames = 0;
        _instrumentTakeGate = 1f;
        string path = _instrumentTakePath ?? "";
        _instrumentTakePath = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            TryDeleteTimelineFile(path);
        }
    }

    private void ToggleMidiRecord(string id)
    {
        if (_midiRecordActive)
        {
            if (string.Equals(_midiRecordNodeId, id, StringComparison.Ordinal))
            {
                StopMidiRecord();
            }
            else
            {
                SetStatus("Stop the current MIDI take before starting another.", isError: true);
            }
        }
        else if (_midiRecordStarting)
        {
            CancelTimelineCountIn();
            SetStatus("MIDI take cancelled.");
        }
        else
        {
            _ = StartMidiRecordAsync(id);
        }

        PublishTimeline(false);
    }

    private TimelineTrack? EnsureInstrumentTimelineTrack(string nodeId, NodeEntry entry)
    {
        if (_timeline == null)
        {
            return null;
        }

        var track = _timeline.Project.Tracks.FirstOrDefault(item =>
            string.Equals(item.GeneratorNodeId, nodeId, StringComparison.Ordinal));
        if (track == null)
        {
            track = _timeline.AddGeneratorTrack(nodeId, entry.Title);
        }

        entry.Modifier!.TimelineGate = 0f;
        if (!_links.Any(link => link.From == nodeId && link.Enabled))
        {
            var output = _nodes.Values.FirstOrDefault(item =>
                item.Output is { IsFileRecorder: false, IsNetworkOutput: false });
            if (output != null)
            {
                ConnectEntries(entry, output, publish: false);
            }
        }

        return track;
    }

    private async Task StartMidiRecordAsync(string id)
    {
        try
        {
            EnsureTimeline();
            if (_timeline == null || _midiRecordActive || _midiRecordStarting)
            {
                return;
            }

            if (_instrumentTakeActive || _instrumentTakeStarting || _timelineRecordingActive ||
                _timelineRecordingStarting)
            {
                SetStatus("Stop the audio recording before recording MIDI.", isError: true);
                return;
            }

            if (_timelineBounceActive || OfflinePrepareActive || _freezingSources.Count > 0 ||
                _midiBakeActive)
            {
                SetStatus("Wait for the offline render, freeze or MIDI bake to finish before recording MIDI.", isError: true);
                return;
            }

            if (!_nodes.TryGetValue(id, out var entry) ||
                entry.Modifier is not { } initialModifier ||
                !initialModifier.Processors.OfType<IVst3Processor>().Any(processor => processor.IsInstrument))
            {
                SetStatus("Record MIDI is available for VST3 instrument nodes.", isError: true);
                return;
            }

            if (!initialModifier.Enabled)
            {
                SetStatus($"{entry.Title}: enable the instrument before recording MIDI.", isError: true);
                return;
            }

            if (!entry.Vst3MidiEnabled)
            {
                entry.Vst3MidiEnabled = true;
                entry.Vst3MidiConfigured = true;
                RefreshVst3MidiTargets();
            }

            if (!_settings.MidiEnabled || !_midi.IsOpen)
            {
                SetStatus("Enable MIDI input and select a device before recording MIDI.", isError: true);
                return;
            }

            var track = EnsureInstrumentTimelineTrack(id, entry);
            if (track == null)
            {
                SetStatus("Could not create an instrument track for this MIDI clip.", isError: true);
                return;
            }

            if (!_graph.Outputs.Any(output => output.IsRunning))
            {
                StartRouting();
            }

            var modifier = initialModifier;
            if (_timelineCountInOnRecord && !_timeline.IsPlaying)
            {
                PrepareTimelinePlayback();
                _midiRecordStarting = true;
                bool counted;
                try
                {
                    counted = await RunTimelineCountInAsync().ConfigureAwait(true);
                }
                finally
                {
                    _midiRecordStarting = false;
                }

                if (!counted)
                {
                    if (!_disposed)
                    {
                        SetStatus("MIDI take cancelled.");
                    }

                    return;
                }

                if (_disposed || _midiRecordActive || _timeline == null)
                {
                    return;
                }

                if (!_nodes.TryGetValue(id, out entry) ||
                    entry.Modifier is not { } restoredModifier ||
                    !restoredModifier.Processors.OfType<IVst3Processor>().Any(
                        processor => processor.IsInstrument))
                {
                    return;
                }

                modifier = restoredModifier;
                track = EnsureInstrumentTimelineTrack(id, entry);
                if (track == null)
                {
                    SetStatus("Could not create an instrument track for this MIDI clip.", isError: true);
                    return;
                }
            }

            if (!_settings.MidiEnabled || !_midi.IsOpen)
            {
                SetStatus("MIDI input is no longer available. MIDI take cancelled.", isError: true);
                return;
            }

            if (!modifier.Enabled)
            {
                SetStatus($"{entry.Title}: enable the instrument before recording MIDI.", isError: true);
                return;
            }

            lock (_midiRecordLock)
            {
                _midiRecordNotes.Clear();
                _midiRecordHeld.Clear();
                _midiRecordControllers.Clear();
                _midiRecordPitchBends.Clear();
                _midiRecordLastController.Clear();
                _midiRecordLastPitchBend.Clear();
            }

            long playhead = _timeline.PlayheadSample;
            _midiRecordStartSample = playhead;
            _midiRecordStartTick = Environment.TickCount64;
            _midiRecordLastPlayhead = playhead;
            long loopStart = _timeline.Project.LoopStartSample;
            long loopEnd = _timeline.Project.LoopEndSample;
            _midiRecordLimitSample = loopEnd > loopStart && playhead < loopEnd
                ? loopEnd
                : -1;
            _midiRecordEndOverride = 0;
            Interlocked.Exchange(ref _midiRecordStopRequested, 0);
            _midiRecordGate = Math.Clamp(track.Gain, 0f, 1f);
            _midiRecordChannelFilter = entry.Vst3MidiChannel;
            _midiRecordNodeId = id;
            _midiRecordActive = true;
            modifier.TimelineGate = _midiRecordGate;
            TimelinePlay();
            SetStatus($"{entry.Title}: recording MIDI. Play your controller, then press Record MIDI again to stop.");
            PublishGraph();
        }
        catch (Exception ex)
        {
            SetStatus("Could not start MIDI recording: " + ex.Message, isError: true);
        }
    }

    private void CaptureMidiRecord(MidiInputEvent message)
    {
        if (!_midiRecordActive)
        {
            return;
        }

        if (!MidiRouting.AcceptsChannel(_midiRecordChannelFilter, message.Channel))
        {
            return;
        }

        long now = message.TimestampMs > 0 ? message.TimestampMs : Environment.TickCount64;
        int channel = Math.Clamp(message.Channel, 0, 15);
        lock (_midiRecordLock)
        {
            if (!_midiRecordActive)
            {
                return;
            }

            if (_midiRecordLimitSample > 0)
            {
                long limitPlayhead = _timeline?.PlayheadSample ?? 0;
                if (limitPlayhead >= _midiRecordLimitSample ||
                    limitPlayhead < _midiRecordLastPlayhead)
                {
                    RequestMidiRecordStop(
                        Math.Max(1, _midiRecordLimitSample - _midiRecordStartSample));
                    return;
                }

                _midiRecordLastPlayhead = limitPlayhead;
            }

            // MIDI messages carry a device timestamp. Map it from the record
            // anchor instead of quantizing every event to the audio block
            // playhead, which made recorded notes up to one block late. Re-anchor
            // when the playhead jumps (a seek or loop) so later events are not
            // shifted by the jump.
            long playhead = _timeline?.PlayheadSample ?? 0;
            if (_timeline?.IsPlayingNow == true)
            {
                double expectedMs = (playhead - _midiRecordStartSample) * 1000.0 /
                    AudioEngineConfig.SampleRate;
                double elapsedSinceAnchor = Math.Max(0, now - _midiRecordStartTick);
                if (Math.Abs(elapsedSinceAnchor - expectedMs) > 100)
                {
                    Volatile.Write(ref _midiRecordStartTick,
                        now - (long)Math.Round(expectedMs));
                }
            }

            double elapsedMs = Math.Max(0, now - Volatile.Read(ref _midiRecordStartTick));
            long relative = (long)Math.Round(
                elapsedMs * AudioEngineConfig.SampleRate / 1000.0);
            if (_midiRecordLimitSample > 0)
            {
                relative = Math.Min(relative,
                    Math.Max(1, _midiRecordLimitSample - _midiRecordStartSample));
            }

            switch (message.Kind)
            {
                case MidiInputKind.Note:
                {
                    int note = Math.Clamp(message.Number, 0, 127);
                    var key = (channel, note);
                    if (message.Value > 0)
                    {
                        if (_midiRecordHeld.TryGetValue(key, out var previous))
                        {
                            AddRecordedMidiNote(previous.StartSample, relative, channel, note, previous.Velocity);
                        }

                        _midiRecordHeld[key] = (relative, Math.Clamp(message.Value, 1, 127));
                    }
                    else if (_midiRecordHeld.Remove(key, out var held))
                    {
                        AddRecordedMidiNote(held.StartSample, relative, channel, note, held.Velocity);
                    }

                    break;
                }
                case MidiInputKind.ControlChange:
                {
                    int controller = Math.Clamp(message.Number, 0, 127);
                    int value = Math.Clamp(message.Value, 0, 127);
                    var key = (channel, controller);
                    if (_midiRecordLastController.TryGetValue(key, out var last) &&
                        (last.Value == value || now - last.Tick < MidiControllerThrottleMs))
                    {
                        break;
                    }

                    if (_midiRecordControllers.Count < MaxRecordedMidiEvents)
                    {
                        _midiRecordControllers.Add(new TimelineMidiControllerEvent
                        {
                            StartSample = relative,
                            Channel = channel,
                            Controller = controller,
                            Value = value,
                        });
                    }

                    _midiRecordLastController[key] = (value, now);
                    break;
                }
                case MidiInputKind.PitchBend:
                {
                    int value = Math.Clamp(message.Value, 0, 16383);
                    if (_midiRecordLastPitchBend.TryGetValue(channel, out var last) &&
                        (last.Value == value || now - last.Tick < MidiControllerThrottleMs))
                    {
                        break;
                    }

                    if (_midiRecordPitchBends.Count < MaxRecordedMidiEvents)
                    {
                        _midiRecordPitchBends.Add(new TimelineMidiPitchBendEvent
                        {
                            StartSample = relative,
                            Channel = channel,
                            Value = value,
                        });
                    }

                    _midiRecordLastPitchBend[channel] = (value, now);
                    break;
                }
            }
        }
    }

    private void AddRecordedMidiNote(
        long startSample, long endSample, int channel, int note, int velocity)
    {
        if (_midiRecordNotes.Count >= MaxRecordedMidiNotes)
        {
            return;
        }

        _midiRecordNotes.Add(new TimelineMidiNote
        {
            StartSample = Math.Max(0, startSample),
            LengthSamples = Math.Max(1, endSample - startSample),
            Channel = channel,
            Note = note,
            Velocity = velocity,
        });
    }

    private void RequestMidiRecordStop(long endRelative)
    {
        if (Interlocked.Exchange(ref _midiRecordStopRequested, 1) != 0)
        {
            return;
        }

        _midiRecordEndOverride = Math.Max(1, endRelative);
        try
        {
            _window.Dispatcher.BeginInvoke(new Action(StopMidiRecord));
        }
        catch
        {
            StopMidiRecord();
        }
    }

    private void StopMidiRecord()
    {
        if (!_midiRecordActive)
        {
            return;
        }

        _midiRecordActive = false;
        string nodeId = _midiRecordNodeId ?? "";
        long start = _midiRecordStartSample;
        long endOverride = _midiRecordEndOverride;
        _midiRecordNodeId = null;
        _midiRecordGate = 1f;
        _midiRecordChannelFilter = -1;
        _midiRecordLimitSample = -1;
        _midiRecordEndOverride = 0;
        _midiRecordLastPlayhead = 0;
        Interlocked.Exchange(ref _midiRecordStopRequested, 0);

        List<TimelineMidiNote> notes = new();
        List<TimelineMidiControllerEvent> controllers = new();
        List<TimelineMidiPitchBendEvent> pitchBends = new();
        lock (_midiRecordLock)
        {
            long end = endOverride > 0
                ? endOverride
                : Math.Max(0, (_timeline?.PlayheadSample ?? 0) - start);
            if (end <= 0)
            {
                end = Math.Max(0, Environment.TickCount64 - Volatile.Read(ref _midiRecordStartTick)) *
                    AudioEngineConfig.SampleRate / 1000;
            }

            foreach (var held in _midiRecordHeld)
            {
                AddRecordedMidiNote(
                    held.Value.StartSample, end, held.Key.Channel, held.Key.Note, held.Value.Velocity);
            }

            notes.AddRange(_midiRecordNotes);
            controllers.AddRange(_midiRecordControllers);
            pitchBends.AddRange(_midiRecordPitchBends);
            _midiRecordNotes.Clear();
            _midiRecordHeld.Clear();
            _midiRecordControllers.Clear();
            _midiRecordPitchBends.Clear();
            _midiRecordLastController.Clear();
            _midiRecordLastPitchBend.Clear();
        }

        if (notes.Count == 0 && controllers.Count == 0 && pitchBends.Count == 0)
        {
            SetStatus("No MIDI data was recorded.", isError: true);
            PublishGraph();
            return;
        }

        if (_timeline == null || !_nodes.TryGetValue(nodeId, out var entry) ||
            entry.Modifier == null)
        {
            PublishGraph();
            return;
        }

        var track = EnsureInstrumentTimelineTrack(nodeId, entry);
        if (track == null)
        {
            SetStatus("Could not create an instrument track for the MIDI clip.", isError: true);
            PublishGraph();
            return;
        }

        long length = notes.Count > 0
            ? notes.Max(note => note.StartSample + note.LengthSamples)
            : 1;
        if (controllers.Count > 0)
        {
            length = Math.Max(length, controllers.Max(item => item.StartSample + 1));
        }

        if (pitchBends.Count > 0)
        {
            length = Math.Max(length, pitchBends.Max(item => item.StartSample + 1));
        }

        long beat = Math.Max(1, (long)Math.Round(
            AudioEngineConfig.SampleRate * 60.0 / Math.Max(20.0, _timeline.Project.Tempo)));
        if (endOverride > 0)
        {
            length = Math.Max(1, Math.Max(length, endOverride));
        }
        else
        {
            length = Math.Max(beat, ((length + beat - 1) / beat) * beat);
        }
        if (!_timeline.AddMidiClip(
                track.Id, start, length, $"{entry.Title} MIDI", notes,
                controllers, pitchBends, out string error))
        {
            SetStatus(error, isError: true);
            PublishGraph();
            return;
        }

        PublishTimeline(true);
        PublishGraph();
        string detail = notes.Count > 0
            ? $"{notes.Count} note(s)"
            : $"{controllers.Count + pitchBends.Count} controller event(s)";
        SetStatus($"Recorded {detail} into a new MIDI clip. Double-click it to edit.");
        ShowToast("MIDI take recorded.");
    }

    private void AbortMidiRecord()
    {
        if (!_midiRecordActive)
        {
            return;
        }

        _midiRecordActive = false;
        _midiRecordNodeId = null;
        _midiRecordGate = 1f;
        _midiRecordChannelFilter = -1;
        lock (_midiRecordLock)
        {
            _midiRecordNotes.Clear();
            _midiRecordHeld.Clear();
            _midiRecordControllers.Clear();
            _midiRecordPitchBends.Clear();
            _midiRecordLastController.Clear();
            _midiRecordLastPitchBend.Clear();
        }
    }

    private void PreviewInstrumentNote(string id, int note, int velocity, int durationMs)
    {
        if (_disposed || !_timelineInstruments.TryGetValue(id, out var instruments))
        {
            return;
        }

        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier is not { } modifier)
        {
            return;
        }

        int clampedNote = Math.Clamp(note, 0, 127);
        int clampedVelocity = Math.Clamp(velocity, 1, 127);
        int clampedDuration = Math.Clamp(durationMs, 50, 5000);
        var track = _timeline?.Project.Tracks.FirstOrDefault(item =>
            string.Equals(item.GeneratorNodeId, id, StringComparison.Ordinal));
        _previewNodeId = id;
        _previewGate = Math.Clamp(track?.Gain ?? 1f, 0f, 1f);
        Volatile.Write(ref _previewUntilTicks,
            Environment.TickCount64 + clampedDuration + 1500);
        modifier.TimelineGate = _previewGate;
        if (_graph.Outputs.Any(output => output.IsRunning))
        {
            _previewRoutingHintShown = false;
        }
        else if (!_previewRoutingHintShown)
        {
            _previewRoutingHintShown = true;
            SetStatus("Preview needs routing. Press Start routing to hear notes.");
        }

        try
        {
            foreach (var instrument in instruments)
            {
                instrument.EnqueueMidi(0x90, (byte)clampedNote, (byte)clampedVelocity);
            }
        }
        catch
        {
        }

        _ = ReleasePreviewNoteAsync(instruments, clampedNote, clampedDuration);
    }

    private static async Task ReleasePreviewNoteAsync(
        IVst3Processor[] instruments, int note, int durationMs)
    {
        try
        {
            await Task.Delay(durationMs).ConfigureAwait(false);
            foreach (var instrument in instruments)
            {
                instrument.EnqueueMidi(0x80, (byte)note, 0);
            }
        }
        catch
        {
        }
    }

    private void AddTimelineMidiClip(string nodeId)
    {
        EnsureTimeline();
        if (_timeline == null)
        {
            return;
        }

        if (!_nodes.TryGetValue(nodeId, out var entry) ||
            entry.Modifier is not { } modifier ||
            !modifier.Processors.OfType<IVst3Processor>().Any(processor => processor.IsInstrument))
        {
            SetStatus("Add a MIDI clip on a VST3 instrument node.", isError: true);
            return;
        }

        var track = EnsureInstrumentTimelineTrack(nodeId, entry);
        if (track == null)
        {
            SetStatus("Could not create an instrument track.", isError: true);
            return;
        }

        long beat = Math.Max(1, (long)Math.Round(
            AudioEngineConfig.SampleRate * 60.0 / Math.Max(20.0, _timeline.Project.Tempo)));
        if (!_timeline.AddMidiClip(
                track.Id, _timeline.PlayheadSample, beat * 4, $"{entry.Title} MIDI",
                Array.Empty<TimelineMidiNote>(), out string error))
        {
            SetStatus(error, isError: true);
            return;
        }

        PublishTimeline(true);
        PublishGraph();
        SetStatus($"Added a MIDI clip for {entry.Title}. Double-click it to edit notes.");
    }

    private sealed class MidiNotesPayload
    {
        public List<TimelineMidiNote> Notes { get; set; } = new();
        public List<TimelineMidiControllerEvent> Controllers { get; set; } = new();
        public List<TimelineMidiPitchBendEvent> PitchBends { get; set; } = new();
    }

    private void SetTimelineMidiNotes(BridgeMessage message)
    {
        if (_timeline == null)
        {
            return;
        }

        string trackId = String(message, "trackId");
        string clipId = String(message, "clipId");
        var payload = Payload<MidiNotesPayload>(message);
        var notes = payload?.Notes ?? new List<TimelineMidiNote>();
        var controllers = payload?.Controllers ?? new List<TimelineMidiControllerEvent>();
        var pitchBends = payload?.PitchBends ?? new List<TimelineMidiPitchBendEvent>();
        bool hasControllerLanes =
            message.Payload.TryGetProperty("controllers", out _) ||
            message.Payload.TryGetProperty("pitchBends", out _);
        bool updated = hasControllerLanes
            ? _timeline.SetMidiEvents(trackId, clipId, notes, controllers, pitchBends, out string error)
            : _timeline.SetMidiNotes(trackId, clipId, notes, out error);
        if (!updated)
        {
            SetStatus(error, isError: true);
            return;
        }

        PublishTimeline(true);
        SetStatus($"Updated {notes.Count} MIDI note(s) and " +
            $"{controllers.Count + pitchBends.Count} controller event(s).");
    }

    private async Task BakeMidiClipAsync(string trackId, string clipId)
    {
        if (_timeline == null || _nodes.Count == 0)
        {
            return;
        }

        if (_instrumentTakeActive || _midiRecordActive || _timelineRecordingActive ||
            _timelineBounceActive || OfflinePrepareActive || _freezingSources.Count > 0)
        {
            SetStatus("Stop the current recording or render before baking MIDI.", isError: true);
            return;
        }

        if (_midiBakeActive)
        {
            SetStatus("A MIDI bake is already running.", isError: true);
            return;
        }

        var track = _timeline.Project.Tracks.FirstOrDefault(item =>
            string.Equals(item.Id, trackId, StringComparison.Ordinal));
        var clip = track?.Clips.FirstOrDefault(item =>
            string.Equals(item.Id, clipId, StringComparison.Ordinal));
        if (track == null || clip == null || !clip.IsMidi || clip.MidiNotes.Count == 0 ||
            string.IsNullOrWhiteSpace(track.GeneratorNodeId))
        {
            SetStatus("That MIDI clip has no notes to bake.", isError: true);
            return;
        }

        if (!_nodes.TryGetValue(track.GeneratorNodeId, out var entry) ||
            entry.Modifier?.Processors.OfType<IVst3Processor>().FirstOrDefault(
                processor => processor.IsInstrument) is not { } vst)
        {
            SetStatus("The MIDI clip is not connected to a VST3 instrument.", isError: true);
            return;
        }

        string identifier = vst.Identifier;
        string title = entry.Title;
        long clipStart = clip.StartSample;
        long clipLength = Math.Min(clip.LengthSamples, AudioEngineConfig.SampleRate * 60L * 10L);
        double tempo = _timeline.Project.Tempo;
        double tail = Math.Clamp(_settings.TimelineBounceTailSeconds, 0, 10);
        List<TimelineMidiNote> notes = clip.MidiNotes.Select(note => new TimelineMidiNote
        {
            StartSample = note.StartSample,
            LengthSamples = note.LengthSamples,
            Channel = note.Channel,
            Note = note.Note,
            Velocity = note.Velocity,
        }).ToList();
        List<TimelineMidiControllerEvent> controllers = (clip.MidiControllers ?? new())
            .Select(item => new TimelineMidiControllerEvent
            {
                StartSample = item.StartSample,
                Channel = item.Channel,
                Controller = item.Controller,
                Value = item.Value,
            }).ToList();
        List<TimelineMidiPitchBendEvent> pitchBends = (clip.MidiPitchBends ?? new())
            .Select(item => new TimelineMidiPitchBendEvent
            {
                StartSample = item.StartSample,
                Channel = item.Channel,
                Value = item.Value,
            }).ToList();

        string path = NextRecordingPath(AudioFileFormat.Wav24);
        if (!DiskSpace.Ensure(path, DiskSpace.RecordingReserveBytes, out string spaceError))
        {
            SetStatus("Not enough disk space to bake the MIDI clip: " + spaceError, isError: true);
            return;
        }

        _midiBakeActive = true;
        try
        {
        SetStatus("Baking MIDI through the instrument...");
        (bool ok, string error) result;
        try
        {
            result = await Task.Run(() =>
            {
                string? state = vst.CaptureStateBase64();
                return RenderMidiClipToWav(
                    identifier, state, notes, controllers, pitchBends, clipLength, tempo, tail, path,
                    fraction =>
                    {
                        try
                        {
                            _ = _window.Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (!_disposed)
                                {
                                    SetStatus($"Baking MIDI... {fraction * 100:0}%");
                                }
                            }));
                        }
                        catch
                        {
                        }
                    });
            });
        }
        catch (Exception ex)
        {
            result = (false, ex.GetBaseException().Message);
        }

        if (_disposed || _timeline == null)
        {
            TryDeleteTimelineFile(path);
            return;
        }

        if (!result.ok)
        {
            TryDeleteTimelineFile(path);
            SetStatus("MIDI bake failed: " + result.error, isError: true);
            return;
        }

        try
        {
            var bakeTrack = AddTimelineTrack($"{title} bake");
            if (!_timeline.AddClip(bakeTrack.Id, path, out string importError))
            {
                TryDeleteTimelineFile(path);
                SetStatus(importError, isError: true);
                return;
            }

            var baked = _timeline.Project.Tracks
                .FirstOrDefault(item => item.Id == bakeTrack.Id)?.Clips.LastOrDefault();
            if (baked != null)
            {
                _timeline.MoveClip(bakeTrack.Id, baked.Id, clipStart);
            }

            RegisterGeneratedTimelineFile(path);
            _timeline.SetTrackMuted(trackId, true);
            PublishTimeline(true);
            PublishGraph();
            SetStatus($"MIDI baked to '{bakeTrack.Name}'. The MIDI track is muted; unmute it to edit and rebake.");
            ShowToast("MIDI baked to audio.");
        }
        catch (Exception ex)
        {
            SetStatus("Could not add the baked clip: " + ex.Message, isError: true);
        }
        }
        finally
        {
            _midiBakeActive = false;
        }
    }

    private static (bool Ok, string Error) RenderMidiClipToWav(
        string identifier, string? state,
        IReadOnlyList<TimelineMidiNote> notes,
        IReadOnlyList<TimelineMidiControllerEvent> controllers,
        IReadOnlyList<TimelineMidiPitchBendEvent> pitchBends,
        long clipLength, double tempo, double tailSeconds, string path,
        Action<double>? progress = null)
    {
        try
        {
            if (!Vst3ProcessorFactory.IsTrustedIdentifier(identifier))
            {
                return (false, "The instrument is not in a trusted VST3 folder.");
            }

            using var renderer = new IsolatedVst3Processor(
                identifier, state, allowInstrument: true);
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (!renderer.IsReady && renderer.Error == null && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }

            if (!renderer.IsReady)
            {
                return (false, renderer.Error ?? "The instrument did not load in time.");
            }

            renderer.SetTempo(tempo);
            renderer.SetTransportState(true);
            renderer.ResetTransportPosition();

            int blockFrames = AudioEngineConfig.BlockFrames;
            int latencyFrames = Math.Clamp(
                renderer.OfflineLatencySamples, 0, AudioEngineConfig.SampleRate);
            long total = clipLength + (long)Math.Round(
                Math.Clamp(tailSeconds, 0, 10) * AudioEngineConfig.SampleRate) + latencyFrames;
            var buffer = new float[blockFrames * 2];
            var midi = new Vst3MidiEvent[IsolatedVst3Processor.MaxMidiEventsPerBlock];
            using var writer = new WaveFileWriter(
                path, new WaveFormat(AudioEngineConfig.SampleRate, 24, 2));
            int skip = latencyFrames;
            int lastPercent = -1;
            for (long position = 0; position < total; position += blockFrames)
            {
                int frames = (int)Math.Min(blockFrames, total - position);
                Array.Clear(buffer);
                int count = 0;
                foreach (var note in notes)
                {
                    if (note.LengthSamples <= 0)
                    {
                        continue;
                    }

                    long start = note.StartSample;
                    long end = start + note.LengthSamples;
                    byte channel = (byte)Math.Clamp(note.Channel, 0, 15);
                    int noteNumber = Math.Clamp(note.Note, 0, 127);
                    int velocity = Math.Clamp(note.Velocity, 1, 127);
                    if (start >= position && start < position + frames && count < midi.Length)
                    {
                        midi[count++] = new Vst3MidiEvent(
                            (byte)(0x90 | channel), (byte)noteNumber, (byte)velocity,
                            (int)(start - position));
                    }

                    if (end >= position && end < position + frames && count < midi.Length)
                    {
                        midi[count++] = new Vst3MidiEvent(
                            (byte)(0x80 | channel), (byte)noteNumber, 0,
                            (int)(end - position));
                    }
                }

                foreach (var controller in controllers)
                {
                    long start = controller.StartSample;
                    if (start < position || start >= position + frames || count >= midi.Length)
                    {
                        continue;
                    }

                    midi[count++] = new Vst3MidiEvent(
                        (byte)(0xB0 | (byte)Math.Clamp(controller.Channel, 0, 15)),
                        (byte)Math.Clamp(controller.Controller, 0, 127),
                        (byte)Math.Clamp(controller.Value, 0, 127),
                        (int)(start - position));
                }

                foreach (var bend in pitchBends)
                {
                    long start = bend.StartSample;
                    if (start < position || start >= position + frames || count >= midi.Length)
                    {
                        continue;
                    }

                    int value = Math.Clamp(bend.Value, 0, 16383);
                    midi[count++] = new Vst3MidiEvent(
                        (byte)(0xE0 | (byte)Math.Clamp(bend.Channel, 0, 15)),
                        (byte)(value & 0x7F),
                        (byte)((value >> 7) & 0x7F),
                        (int)(start - position));
                }

                for (int i = 1; i < count; i++)
                {
                    var item = midi[i];
                    int j = i - 1;
                    while (j >= 0 && midi[j].SampleOffset > item.SampleOffset)
                    {
                        midi[j + 1] = midi[j];
                        j--;
                    }

                    midi[j + 1] = item;
                }

                if (!renderer.ProcessOffline(buffer, frames, midi.AsSpan(0, count)))
                {
                    return (false, renderer.Error ?? "The instrument stopped rendering.");
                }

                int writeOffset = 0;
                int writeFrames = frames;
                if (skip > 0)
                {
                    int drop = Math.Min(skip, frames);
                    skip -= drop;
                    writeOffset = drop;
                    writeFrames = frames - drop;
                }

                if (writeFrames > 0)
                {
                    writer.WriteSamples(buffer, writeOffset * 2, writeFrames * 2);
                }

                int percent = (int)((position + frames) * 100 / Math.Max(1, total));                if (percent != lastPercent && percent % 5 == 0)
                {
                    lastPercent = percent;
                    progress?.Invoke(percent / 100.0);
                }
            }

            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.GetBaseException().Message);
        }
    }

}
