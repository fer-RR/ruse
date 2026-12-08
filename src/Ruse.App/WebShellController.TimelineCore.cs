using System.IO;
using System.Windows;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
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
            parameter.Request(Math.Clamp(write.Value, parameter.Min, parameter.Max));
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

}
