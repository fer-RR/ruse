using System.IO;
using System.Windows;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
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
                    ApplyDirectOutputPolicy();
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

}
