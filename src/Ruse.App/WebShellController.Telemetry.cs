using System.Windows;
using Ruse.App.Audio;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void PublishTelemetry(bool force = false)
    {
        bool active = _graph.Outputs.Any(output => output.IsRunning) ||
                      _graph.Sources.Any(source => source.IsRunning) ||
                      _nodes.Values.Any(entry => entry.Output?.IsRecording == true);
        long now = Environment.TickCount64;
        if (!force && !active && now - _lastTelemetryPublish < 1000)
        {
            return;
        }

        // The WebView is invisible while minimized or hidden in the tray; keep
        // the engine alive but stop serializing full telemetry at 10 Hz.
        bool hidden = !_window.IsVisible || _window.WindowState == WindowState.Minimized;
        ApplyWebViewMemoryLevel(hidden);
        if (!force && hidden && now - _lastTelemetryPublish < SpeechLatencySettings.TtsPollMs)
        {
            return;
        }

        _lastTelemetryPublish = now;
        PollTtsSources();
        long telemetryStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        TelemetryDto telemetry = _telemetry;
        telemetry.Running = _running;
        telemetry.Clipping = false;
        telemetry.MasterGain = Finite(OutputNode.MasterGain);
        telemetry.MasterMuted = OutputNode.MasterMuted;
        telemetry.MicMuted = _micMuted;
        telemetry.Diagnostics = null;

        var sourceLevels = _telemetrySourceLevels;
        var sourceClipping = _telemetrySourceClipping;
        var outputClipping = _telemetryOutputClipping;
        var modifierLevels = _telemetryModifierLevels;
        var visiting = _telemetryVisiting;
        var clippingUpstream = _telemetryClippingUpstream;
        var clippingDownstream = _telemetryClippingDownstream;
        var seen = _telemetrySeenIds;
        sourceLevels.Clear();
        sourceClipping.Clear();
        outputClipping.Clear();
        modifierLevels.Clear();
        seen.Clear();
        LinkIndex? linkIndex = null;

        foreach (var entry in _nodes.Values)
        {
            if (entry.Source is { } source)
            {
                sourceLevels[entry.Id] = Meter(source.MeterLevel);
                sourceClipping[entry.Id] = source.Clipping;
            }
            else if (entry.Output is { } output)
            {
                outputClipping[entry.Id] = output.Clipping;
            }
        }

        foreach (var entry in _nodes.Values)
        {
            if (!telemetry.Meters.TryGetValue(entry.Id, out var meter))
            {
                meter = new NodeTelemetryDto();
                telemetry.Meters[entry.Id] = meter;
            }
            else
            {
                meter.Reset();
            }

            seen.Add(entry.Id);
            if (entry.Source != null)
            {
                meter.Level = entry.Source.Muted ? 0 : Meter(entry.Source.MeterLevel);
                meter.LevelLeft = entry.Source.Muted ? 0 : Meter(entry.Source.MeterLevelLeft);
                meter.LevelRight = entry.Source.Muted ? 0 : Meter(entry.Source.MeterLevelRight);
                meter.MeterDbLeft = entry.Source.Muted ? -60f : entry.Source.MeterDbLeft;
                meter.MeterDbRight = entry.Source.Muted ? -60f : entry.Source.MeterDbRight;
                meter.Clipping = !entry.Source.Muted && entry.Source.Clipping;
                meter.FilePlaying = entry.Source.Kind == SourceKind.File &&
                                    entry.Source.IsRunning &&
                                    !entry.Source.FilePaused;
                meter.FilePaused = entry.Source.Kind == SourceKind.File && entry.Source.FilePaused;
                meter.FilePositionSeconds = entry.Source.Kind == SourceKind.File ? entry.Source.FilePositionSeconds : 0;
                meter.FileDurationSeconds = entry.Source.Kind == SourceKind.File ? entry.Source.FileDurationSeconds : 0;
                meter.InputSampleRate = entry.Source.SampleRate;
                meter.InputResampling = entry.Source.IsResampling;
                if (entry.Source.Kind == SourceKind.Network)
                {
                    meter.NetworkPackets = entry.Source.NetworkPackets;
                    meter.NetworkLostPackets = entry.Source.NetworkLostPackets;
                    meter.NetworkUnderruns = entry.Source.NetworkUnderruns;
                    meter.NetworkStreamResets = entry.Source.NetworkStreamResets;
                }
                if (_settings.ShowDiagnostics)
                {
                    double captureMs = Finite(entry.Source.CaptureLatencyMs);
                    double bufferMs = Finite(entry.Source.BufferedMs);
                    meter.InputCaptureLatencyMs = captureMs;
                    meter.InputBufferLatencyMs = bufferMs;
                    meter.InputLatencyMs = captureMs + bufferMs;
                    meter.InputResamplerLatencyMs = Finite(entry.Source.ResamplerLatencyMs);
                }
            }
            else if (entry.Output != null)
            {
                meter.Level = Meter(entry.Output.MeterLevel);
                meter.LevelLeft = Meter(entry.Output.MeterLevelLeft);
                meter.LevelRight = Meter(entry.Output.MeterLevelRight);
                meter.MeterDbLeft = entry.Output.MeterDbLeft;
                meter.MeterDbRight = entry.Output.MeterDbRight;
                meter.Clipping = entry.Output.Clipping;
                meter.ClipGuardActive = entry.Output.ClipGuardActive;
                if (entry.Output.IsFileRecorder)
                {
                    meter.RecordingStatus = RecorderStatus(entry.Output);
                    meter.RecordingSeconds = Finite(entry.Output.RecordedSeconds);
                    meter.RecordingError = entry.Output.RecordingError;
                }
                meter.OutputSampleRate = entry.Output.EndpointSampleRate;
                meter.OutputResampling = entry.Output.IsEndpointResampling;
                if (_settings.ShowDiagnostics)
                {
                    meter.OutputLatencyMs = Finite(entry.Output.EstimatedLatencyMs);
                }
            }
            else
            {
                linkIndex ??= GetLinkIndex();
                visiting.Clear();
                clippingUpstream.Clear();
                clippingDownstream.Clear();
                meter.Level = Meter(ModifierLevel(
                    entry.Id, sourceLevels, modifierLevels, visiting, linkIndex));
                meter.LevelLeft = meter.Level;
                meter.LevelRight = meter.Level;
                meter.Clipping = ModifierClipping(entry.Id, sourceClipping, outputClipping,
                    clippingUpstream, clippingDownstream, linkIndex);
                if (entry.Modifier is { IsMixer: true } mixerMeter)
                {
                    float dbLeft = Finite(mixerMeter.MixerMeterDbLeft);
                    float dbRight = Finite(mixerMeter.MixerMeterDbRight);
                    meter.DbLeft = dbLeft;
                    meter.DbRight = dbRight;
                    meter.Db = Math.Max(dbLeft, dbRight);
                    meter.PeakDbLeft = Finite(mixerMeter.MixerMeterPeakDbLeft);
                    meter.PeakDbRight = Finite(mixerMeter.MixerMeterPeakDbRight);
                    meter.PeakDb = Math.Max(meter.PeakDbLeft.Value, meter.PeakDbRight.Value);
                    meter.LevelLeft = Math.Clamp(MathF.Pow(10f, dbLeft / 20f), 0f, 1f);
                    meter.LevelRight = Math.Clamp(MathF.Pow(10f, dbRight / 20f), 0f, 1f);
                    meter.Level = Math.Max(meter.LevelLeft, meter.LevelRight);
                    meter.Clipping = mixerMeter.MixerMeterClipping;
                }

                if (entry.Modifier is { } modifier)
                {
                    DbMeterProcessor? dbMeter = null;
                    SpectrumProcessor? spectrum = null;
                    SpectrogramProcessor? spectrogram = null;
                    WaveformProcessor? waveform = null;
                    LoudnessProcessor? loudness = null;
                    NoteDetectorProcessor? noteDetector = null;
                    TranslatorProcessor? translator = null;
                    TranscriptionProcessor? transcriber = null;

                    var processors = modifier.Processors;
                    for (int index = 0; index < processors.Count; index++)
                    {
                        var processor = processors[index];
                        dbMeter ??= processor as DbMeterProcessor;
                        spectrum ??= processor as SpectrumProcessor;
                        spectrogram ??= processor as SpectrogramProcessor;
                        waveform ??= processor as WaveformProcessor;
                        loudness ??= processor as LoudnessProcessor;
                        noteDetector ??= processor as NoteDetectorProcessor;
                        translator ??= processor as TranslatorProcessor;
                        transcriber ??= processor as TranscriptionProcessor;
                    }

                    if (dbMeter != null)
                    {
                        meter.DbMeterVertical = dbMeter.IsVertical;
                    }

                    if (modifier.Enabled && spectrum != null)
                    {
                        meter.Spectrum = SpectrumProcessor.GetBands(spectrum.TapId);
                        meter.SpectrumPeakHz = SpectrumProcessor.GetPeakHz(spectrum.TapId);
                    }

                    if (modifier.Enabled && spectrogram != null)
                    {
                        long cursor = _spectrogramCursors.TryGetValue(entry.Id, out var value) ? value : -1;
                        var update = SpectrogramProcessor.GetUpdate(spectrogram.TapId, cursor);
                        if (update is { } next)
                        {
                            meter.Spectrogram = next.Data;
                            meter.SpectrogramNewColumns = next.Count;
                            meter.SpectrogramTotalColumns = next.Total;
                            meter.SpectrogramFull = next.Full;
                            meter.SpectrogramBands = next.Bands;
                            _spectrogramCursors[entry.Id] = next.Total;
                        }
                        else
                        {
                            meter.SpectrogramBands =
                                SpectrogramProcessor.GetBands(spectrogram.TapId);
                        }

                        meter.SpectrogramPeakHz = SpectrogramProcessor.GetPeakHz(spectrogram.TapId);
                        meter.SpectrogramColumns = SpectrogramProcessor.GetCapacity(spectrogram.TapId);
                        meter.SpectrogramWindowSeconds =
                            SpectrogramProcessor.GetWindowSeconds(spectrogram.TapId);
                    }

                    if (modifier.Enabled && waveform != null &&
                        WaveformProcessor.GetReading(waveform.TapId, waveform.Trigger) is { } reading)
                    {
                        meter.Waveform = reading.Samples;
                        meter.WaveformPeak = reading.Peak;
                    }

                    if (modifier.Enabled && dbMeter != null)
                    {
                        meter.Db = DbMeterProcessor.GetDb(dbMeter.TapId);
                        meter.PeakDb = DbMeterProcessor.GetPeakDb(dbMeter.TapId);
                        meter.DbLeft = DbMeterProcessor.GetDbLeft(dbMeter.TapId);
                        meter.DbRight = DbMeterProcessor.GetDbRight(dbMeter.TapId);
                        meter.PeakDbLeft = DbMeterProcessor.GetPeakDbLeft(dbMeter.TapId);
                        meter.PeakDbRight = DbMeterProcessor.GetPeakDbRight(dbMeter.TapId);
                    }

                    if (modifier.Enabled && loudness != null)
                    {
                        meter.LoudnessIntegrated = LoudnessProcessor.GetIntegratedLufs(loudness.TapId);
                        meter.LoudnessShortTerm = LoudnessProcessor.GetShortTermLufs(loudness.TapId);
                        meter.LoudnessRange = LoudnessProcessor.GetLoudnessRange(loudness.TapId);
                        meter.LoudnessTruePeak = LoudnessProcessor.GetTruePeakDb(loudness.TapId);
                    }

                    if (modifier.Enabled && noteDetector != null &&
                        NoteDetectorProcessor.TryGetReading(noteDetector.TapId, out var note))
                    {
                        meter.NoteName = note.Name;
                        meter.NoteMidi = note.Midi;
                        meter.NoteCents = Finite(note.Cents);
                        meter.NoteHz = Finite(note.Hz);
                        meter.NoteConfidence = Finite(note.Confidence);
                        meter.NoteActive = true;
                    }

                    if (modifier.Enabled && translator != null)
                    {
                        if (!_telemetryText.TryGetValue(entry.Id, out var textCache))
                        {
                            textCache = new TelemetryTextCache();
                            _telemetryText[entry.Id] = textCache;
                        }

                        NetworkTextTranslationSnapshot? textSnapshot =
                            !string.IsNullOrWhiteSpace(entry.TranslatorTextSourceId)
                                ? entry.TranslatorText?.Snapshot()
                                : null;
                        if (textSnapshot != null)
                        {
                            meter.TranscriptionLevel = 0;
                            meter.TranscriptionHasAudio = false;
                            meter.TranscriptionStatus = textSnapshot.Status;
                            if (!string.Equals(textCache.Transcript, textSnapshot.SourceText, StringComparison.Ordinal))
                            {
                                textCache.Transcript = textSnapshot.SourceText;
                                meter.Transcript = textSnapshot.SourceText;
                            }
                            if (!string.Equals(textCache.TranslatedTranscript, textSnapshot.TranslatedText, StringComparison.Ordinal))
                            {
                                textCache.TranslatedTranscript = textSnapshot.TranslatedText;
                                meter.TranslatedTranscript = textSnapshot.TranslatedText;
                            }
                            if (textCache.PartialTranscript != null) { textCache.PartialTranscript = ""; meter.PartialTranscript = ""; }
                            if (textCache.TranslatedPartial != null) { textCache.TranslatedPartial = ""; meter.TranslatedPartial = ""; }
                            meter.TranscriptionError = textSnapshot.Error;
                            meter.TranscriptionElapsed = 0;
                            meter.UsesGpu = false;
                        }
                        else
                        {
                            meter.TranscriptionLevel = Meter(TranscriptionProcessor.GetLevel(translator.TapId));
                            long lastAudio = TranscriptionProcessor.GetLastAudioTick(translator.TapId);
                            meter.TranscriptionHasAudio = lastAudio > 0 && now - lastAudio < 2500;

                            if (string.IsNullOrEmpty(entry.TranscriberModel))
                            {
                                meter.TranscriptionStatus = "No speech model installed";
                            }
                            else
                            {
                                var snapshot = TranslationRegistry.Snapshot(translator.TapId);
                                meter.TranscriptionStatus = snapshot?.Status ?? "Starting";
                                if (snapshot != null)
                                {
                                    if (!string.Equals(textCache.Transcript, snapshot.SourceText, StringComparison.Ordinal))
                                    {
                                        textCache.Transcript = snapshot.SourceText;
                                        meter.Transcript = snapshot.SourceText;
                                    }
                                    if (!string.Equals(textCache.PartialTranscript, snapshot.SourcePartial, StringComparison.Ordinal))
                                    {
                                        textCache.PartialTranscript = snapshot.SourcePartial;
                                        meter.PartialTranscript = snapshot.SourcePartial;
                                    }
                                    if (!string.Equals(textCache.TranslatedTranscript, snapshot.TranslatedText, StringComparison.Ordinal))
                                    {
                                        textCache.TranslatedTranscript = snapshot.TranslatedText;
                                        meter.TranslatedTranscript = snapshot.TranslatedText;
                                    }
                                    if (!string.Equals(textCache.TranslatedPartial, snapshot.TranslatedPartial, StringComparison.Ordinal))
                                    {
                                        textCache.TranslatedPartial = snapshot.TranslatedPartial;
                                        meter.TranslatedPartial = snapshot.TranslatedPartial;
                                    }
                                }
                                else
                                {
                                    if (textCache.Transcript != null) { textCache.Transcript = ""; meter.Transcript = ""; }
                                    if (textCache.PartialTranscript != null) { textCache.PartialTranscript = ""; meter.PartialTranscript = ""; }
                                    if (textCache.TranslatedTranscript != null) { textCache.TranslatedTranscript = ""; meter.TranslatedTranscript = ""; }
                                    if (textCache.TranslatedPartial != null) { textCache.TranslatedPartial = ""; meter.TranslatedPartial = ""; }
                                }
                                meter.DetectedLanguage = snapshot?.DetectedLanguage;
                                meter.TranscriptionError = snapshot?.Error;
                                meter.TranscriptionElapsed = snapshot?.ElapsedSeconds;
                                meter.UsesGpu = snapshot?.GpuActive;
                            }
                        }
                    }
                    else if (modifier.Enabled && transcriber != null)
                    {
                        meter.TranscriptionLevel = Meter(TranscriptionProcessor.GetLevel(transcriber.TapId));
                        long lastAudio = TranscriptionProcessor.GetLastAudioTick(transcriber.TapId);
                        meter.TranscriptionHasAudio = lastAudio > 0 && now - lastAudio < 2500;

                        if (string.IsNullOrEmpty(entry.TranscriberModel))
                        {
                            meter.TranscriptionStatus = "No speech model installed";
                        }
                        else
                        {
                            var snapshot = TranscriptionRegistry.Snapshot(transcriber.TapId);
                            if (!_telemetryText.TryGetValue(entry.Id, out var textCache))
                            {
                                textCache = new TelemetryTextCache();
                                _telemetryText[entry.Id] = textCache;
                            }

                            meter.TranscriptionStatus = snapshot?.Status ?? "Starting";
                            if (snapshot != null)
                            {
                                if (!string.Equals(textCache.Transcript, snapshot.Transcript, StringComparison.Ordinal))
                                {
                                    textCache.Transcript = snapshot.Transcript;
                                    meter.Transcript = snapshot.Transcript;
                                }
                                if (!string.Equals(textCache.PartialTranscript, snapshot.Partial, StringComparison.Ordinal))
                                {
                                    textCache.PartialTranscript = snapshot.Partial;
                                    meter.PartialTranscript = snapshot.Partial;
                                }
                            }
                            else
                            {
                                if (textCache.Transcript != null) { textCache.Transcript = ""; meter.Transcript = ""; }
                                if (textCache.PartialTranscript != null) { textCache.PartialTranscript = ""; meter.PartialTranscript = ""; }
                            }
                            meter.TranscriptionError = snapshot?.Error;
                            meter.TranscriptionElapsed = snapshot?.ElapsedSeconds;
                            meter.UsesGpu = snapshot?.GpuActive;
                            meter.DetectedLanguage = snapshot?.DetectedLanguage;
                        }
                    }
                }
            }

            if (meter.Clipping) _nodeClipHoldUntil[entry.Id] = now + ClipHoldMs;
            meter.Clipping = meter.Clipping ||
                             (_nodeClipHoldUntil.TryGetValue(entry.Id, out long until) && now < until);
            telemetry.Clipping |= meter.Clipping;
            telemetry.Meters[entry.Id] = meter;
        }

        bool faultChanged = false;
        foreach (var entry in _nodes.Values)
        {
            if (entry.Modifier is not { } modifier)
            {
                continue;
            }

            bool faulted = modifier.Faulted;
            if (entry.LastFaulted == faulted)
            {
                continue;
            }

            entry.LastFaulted = faulted;
            faultChanged = true;
        }

        if (faultChanged)
        {
            PublishGraph();
        }

        var stale = _telemetryStaleIds;
        stale.Clear();
        foreach (var id in telemetry.Meters.Keys)
        {
            if (!seen.Contains(id))
            {
                stale.Add(id);
            }
        }

        foreach (var id in stale)
        {
            telemetry.Meters.Remove(id);
            _telemetryText.Remove(id);
        }

        _running = telemetry.Running;
        if (_settings.ShowDiagnostics)
        {
            telemetry.Diagnostics = BuildDiagnostics(now);
        }
        else
        {
            ResetDiagnosticsSession();
        }

        if (!string.Equals(_lastGpuFallbackReason, ModelRuntime.GpuFallbackReason, StringComparison.Ordinal))
        {
            _lastGpuFallbackReason = ModelRuntime.GpuFallbackReason;
            PublishSettings();
        }

        Post("telemetry", telemetry);
        _lastTelemetryMs = (System.Diagnostics.Stopwatch.GetTimestamp() - telemetryStarted)
            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    private static float Finite(float value, float fallback = 0f) =>
        float.IsFinite(value) ? value : fallback;

    private static double Finite(double value, double fallback = 0) =>
        double.IsFinite(value) ? value : fallback;

    private static float Meter(float value) => Math.Clamp(Finite(value), 0f, 1f);

    /// <summary>Modifier activity is the hottest upstream source.</summary>
    private float ModifierLevel(
        string id,
        Dictionary<string, float> sourceLevels,
        Dictionary<string, float> cache,
        HashSet<string> visiting,
        LinkIndex linkIndex)
    {
        if (cache.TryGetValue(id, out float cached)) return cached;
        if (!visiting.Add(id)) return 0;

        // Instruments and VST3 chains can generate audio without an upstream
        // source; include their own rendered output when propagating activity.
        float level = _nodes.TryGetValue(id, out var self)
            ? self.Modifier?.OutputLevel ?? 0f
            : 0f;
        if (linkIndex.Incoming.TryGetValue(id, out var incoming))
        {
            foreach (var link in incoming)
            {
                if (link.Kind == "source-modifier" &&
                    sourceLevels.TryGetValue(link.From, out float sourceLevel))
                {
                    level = Math.Max(level, sourceLevel);
                }
                else if (link.Kind == "modifier-modifier")
                {
                    level = Math.Max(level,
                        ModifierLevel(link.From, sourceLevels, cache, visiting, linkIndex));
                }
            }
        }

        visiting.Remove(id);
        cache[id] = level;
        return level;
    }

    private bool ModifierClipping(
        string id,
        Dictionary<string, bool> sourceClipping,
        Dictionary<string, bool> outputClipping,
        HashSet<string> upstream,
        HashSet<string> downstream,
        LinkIndex linkIndex)
    {
        if (ReachesClippingOutput(id, outputClipping, downstream, linkIndex)) return true;
        if (!upstream.Add(id)) return false;

        if (linkIndex.Incoming.TryGetValue(id, out var incoming))
        {
            foreach (var link in incoming)
            {
                if (link.Kind == "source-modifier" &&
                    sourceClipping.TryGetValue(link.From, out bool clipped) && clipped)
                {
                    return true;
                }

                if (link.Kind == "modifier-modifier" &&
                    ModifierClipping(link.From, sourceClipping, outputClipping,
                        upstream, downstream, linkIndex))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool ReachesClippingOutput(
        string id,
        Dictionary<string, bool> outputClipping,
        HashSet<string> visited,
        LinkIndex linkIndex)
    {
        if (!visited.Add(id)) return false;

        if (linkIndex.Outgoing.TryGetValue(id, out var outgoing))
        {
            foreach (var link in outgoing)
            {
                if (link.Kind == "modifier-output" &&
                    outputClipping.TryGetValue(link.To, out bool clipped) && clipped)
                {
                    return true;
                }

                if (link.Kind == "modifier-modifier" &&
                    ReachesClippingOutput(link.To, outputClipping, visited, linkIndex))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private LinkIndex GetLinkIndex() => _cachedLinkIndex ??= BuildLinkIndex();

    private void InvalidateLinkIndex() => _cachedLinkIndex = null;

    private LinkIndex BuildLinkIndex()
    {
        var index = new LinkIndex();
        foreach (var link in _links)
        {
            if (!index.Incoming.TryGetValue(link.To, out var incoming))
            {
                incoming = new List<LinkEntry>();
                index.Incoming[link.To] = incoming;
            }

            incoming.Add(link);

            if (!index.Outgoing.TryGetValue(link.From, out var outgoing))
            {
                outgoing = new List<LinkEntry>();
                index.Outgoing[link.From] = outgoing;
            }

            outgoing.Add(link);
        }

        return index;
    }

    private sealed class LinkIndex
    {
        public Dictionary<string, List<LinkEntry>> Incoming { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<LinkEntry>> Outgoing { get; } = new(StringComparer.Ordinal);
    }

    private static string RecorderStatus(OutputNode output)
    {
        if (!string.IsNullOrEmpty(output.RecordingError)) return "ERR";
        if (output.IsRecording) return "REC";
        if (output.RecorderMode == RecorderMode.Off) return "OFF";
        if (!output.AutoSave && !output.HasRecordingPath) return "NO FILE";
        if (output.RecorderMode == RecorderMode.Armed) return "ARMED";
        if (output.RecordedSeconds > 0) return "SAVED";
        return "ON";
    }
}
