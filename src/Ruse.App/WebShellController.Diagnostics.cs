using Ruse.App.Audio;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private readonly System.Diagnostics.Process _process = System.Diagnostics.Process.GetCurrentProcess();
    private long _lastCpuTick;
    private TimeSpan _lastCpuTime;
    private double _lastCpuPercent;
    private double _lastCpuShare;
    private bool _cpuPrimed;
    private double _lastTelemetryMs;
    private readonly Dictionary<string, SourceMetricState> _sourceMetrics = new();
    private readonly HashSet<string> _diagnosticsActive = new(StringComparer.Ordinal);
    private readonly List<string> _diagnosticsStaleSources = new();
    private readonly double[] _latencyHistory = new double[120];
    private int _latencyHistoryCount;
    private int _latencyHistoryIndex;
    private long _rateLastTick;
    private long _rateLastSkipped;
    private long _rateLastUnderruns;
    private double _rateUnderrunsPerMinute;
    private double _rateSkippedPerMinute;
    private bool _diagnosticsSessionActive;
    private bool _diagnosticsPrimed;
    private long _diagnosticsSessionStart;
    private long _diagnosticsUnderrunBaseline;
    private long _diagnosticsShortReadBaseline;
    private long _diagnosticsSkippedBaseline;
    private long _diagnosticsEndpointStarvedBaseline;
    private long _diagnosticsEndpointReadsBaseline;
    private long _diagnosticsEndpointDroppedBaseline;
    private long _diagnosticsTapDroppedBaseline;

    private sealed class SourceMetricState
    {
        public long FirstTick { get; init; }
        public double FirstBufferedMs { get; init; }
        public long FirstFrames { get; init; }
    }

    /// <summary>Snapshots the engine, process and UI costs for the diagnostics overlay.</summary>
    private DiagnosticsDto BuildDiagnostics(long now)
    {
        if (!_diagnosticsSessionActive)
        {
            BeginDiagnosticsSession(now);
        }

        var diagnostics = new DiagnosticsDto
        {
            RenderTier = System.Windows.Media.RenderCapability.Tier >> 16,
            NodeCount = _nodes.Count,
            LinkCount = _links.Count,
            SourceCount = _graph.Sources.Count,
            OutputCount = _graph.Outputs.Count,
            TelemetryMs = _lastTelemetryMs,
            EngineBlockMs = AudioEngineConfig.BlockFrames * 1000.0 / AudioEngineConfig.SampleRate,
            AudioFormat = AudioFormatLabel(),
        };

        int sourcesRunning = 0;
        int outputsRunning = 0;

        double worstBacklog = 0;
        long skippedFrames = 0;
        long overflowedFrames = 0;
        long captureAllocated = 0;
        double captureBuffer = 0;
        double worstInputLatency = 0;
        foreach (var source in _graph.Sources)
        {
            if (source.IsRunning)
            {
                sourcesRunning++;
            }

            worstBacklog = Math.Max(worstBacklog, source.BufferedMs);
            captureBuffer = Math.Max(captureBuffer, source.CaptureBufferMs);
            // An idle source (for example a microphone that is open but not
            // routed) still has a capture latency, but it does not contribute
            // to the latency of what is actually being heard.
            if (source.HasConsumers)
            {
                worstInputLatency = Math.Max(worstInputLatency, source.CaptureLatencyMs);
            }

            skippedFrames += source.SkippedFrames;
            overflowedFrames += source.OverflowedFrames;
            captureAllocated += source.CaptureAllocatedBytes;
        }

        double worstLatency = 0;
        double chainLatency = 0;
        double outputTarget = 0;
        double outputBuffered = 0;
        double endpointLatency = 0;
        double engineQueue = 0;
        double elasticCushion = 0;
        double adaptiveTarget = 0;
        int elasticGrowths = 0;
        double outputRingFill = 0;
        long shortReads = 0;
        long outputUnderruns = 0;
        long endpointStarved = 0;
        long endpointStarvedReads = 0;
        long endpointDropped = 0;
        long directTrimEvents = 0;
        long directTrimmedFrames = 0;
        long tapDropped = _graph.TapDroppedFrames;
        long nativeSkipped = 0;
        long renderAllocated = 0;
        bool lowLatency = false;
        int directOutputs = 0;
        int asioBufferFrames = 0;
        bool outputModeSet = false;
        string outputMode = "—";
        foreach (var output in _graph.Outputs)
        {

            if (output.IsRunning)
            {
                outputsRunning++;
                worstLatency = Math.Max(worstLatency, output.EstimatedLatencyMs);
                chainLatency = Math.Max(chainLatency, output.ChainLatencyMs);
                if (output.IsDirectGraphOutput || output.IsAsioOutput)
                {
                    directOutputs++;
                }

                outputTarget = Math.Max(outputTarget, output.TargetCushionMs);

                outputBuffered = Math.Max(
                    outputBuffered,
                    output.IsAsioOutput ? output.EngineQueueMs : output.BufferedMs);
                endpointLatency = Math.Max(endpointLatency, output.EndpointLatencyMs);
                engineQueue = Math.Max(engineQueue, output.EngineQueueMs);
                elasticCushion = Math.Max(elasticCushion, output.ElasticCushionMs);
                outputRingFill = Math.Max(outputRingFill, output.EngineQueuePercent);
                asioBufferFrames = Math.Max(asioBufferFrames, output.AsioBufferFrames);
                lowLatency |= output.LowLatencyActive;
                adaptiveTarget = Math.Max(adaptiveTarget, output.AdaptiveCushionMs);
                if (!outputModeSet && !output.IsFileRecorder && !output.IsNetworkOutput)
                {
                    outputMode = output.IsAsioOutput
                        ? "ASIO"
                        : output.IsDirectGraphOutput
                            ? (output.IsExclusiveActive ? "Direct exclusive" : "Direct")
                            : output.IsExclusiveActive
                                ? "Exclusive"
                                : output.LowLatencyActive
                                    ? "Shared low latency"
                                    : "Shared";
                    outputModeSet = true;
                }
            }

            nativeSkipped += output.NativeSkippedFrames;
            renderAllocated += output.RenderAllocatedBytes;
            shortReads += output.ShortReadFrames;
            outputUnderruns += output.Underruns;
            endpointStarved += output.EndpointStarvedFrames;
            endpointStarvedReads += output.EndpointStarvedReads;
            endpointDropped += output.EndpointDroppedFrames;
            directTrimEvents += output.DirectTrimEvents;
            directTrimmedFrames += output.DirectTrimmedFrames;
            elasticGrowths += output.ElasticGrowths;
        }

        if (!_diagnosticsPrimed)
        {
            if (now - _diagnosticsSessionStart >= 2000)
            {
                _diagnosticsUnderrunBaseline = outputUnderruns;
                _diagnosticsShortReadBaseline = shortReads;
                _diagnosticsSkippedBaseline = skippedFrames;
                _diagnosticsEndpointStarvedBaseline = endpointStarved;
                _diagnosticsEndpointReadsBaseline = endpointStarvedReads;
                _diagnosticsEndpointDroppedBaseline = endpointDropped;
                _diagnosticsTapDroppedBaseline = tapDropped;
                _diagnosticsPrimed = true;
                _rateLastTick = now;
                _rateLastUnderruns = 0;
                _rateLastSkipped = 0;
                _rateUnderrunsPerMinute = 0;
                _rateSkippedPerMinute = 0;
                _latencyHistoryCount = 0;
                _latencyHistoryIndex = 0;
                _sourceMetrics.Clear();
            }

            skippedFrames = 0;
            shortReads = 0;
            outputUnderruns = 0;
            endpointStarved = 0;
            endpointStarvedReads = 0;
            endpointDropped = 0;
            tapDropped = 0;
        }
        else
        {
            skippedFrames = Math.Max(0, skippedFrames - _diagnosticsSkippedBaseline);
            shortReads = Math.Max(0, shortReads - _diagnosticsShortReadBaseline);
            outputUnderruns = Math.Max(0, outputUnderruns - _diagnosticsUnderrunBaseline);
            endpointStarved = Math.Max(0, endpointStarved - _diagnosticsEndpointStarvedBaseline);
            endpointStarvedReads = Math.Max(0, endpointStarvedReads - _diagnosticsEndpointReadsBaseline);
            endpointDropped = Math.Max(0, endpointDropped - _diagnosticsEndpointDroppedBaseline);
            tapDropped = Math.Max(0, tapDropped - _diagnosticsTapDroppedBaseline);
        }

        diagnostics.WorstBacklogMs = worstBacklog;
        diagnostics.SourcesRunning = sourcesRunning;
        diagnostics.OutputsRunning = outputsRunning;
        diagnostics.SkippedFrames = skippedFrames;
        diagnostics.OverflowedFrames = overflowedFrames;
        diagnostics.WorstLatencyMs = worstLatency;
        diagnostics.InputLatencyMs = worstInputLatency;
        diagnostics.RoundTripLatencyMs = worstInputLatency + worstLatency;
        diagnostics.ChainLatencyMs = chainLatency;
        diagnostics.OutputDirect =
            directOutputs > 0 && directOutputs == diagnostics.OutputsRunning;
        diagnostics.OutputTargetMs = outputTarget;
        diagnostics.OutputBufferedMs = outputBuffered;
        diagnostics.EndpointLatencyMs = endpointLatency;
        diagnostics.EngineQueueMs = engineQueue;
        diagnostics.ElasticCushionMs = elasticCushion;
        diagnostics.ElasticGrowths = elasticGrowths;
        diagnostics.GraphRenderMs = _graph.GraphRenderMs;
        diagnostics.AdaptiveTargetMs = adaptiveTarget;
        diagnostics.DirectTrimEvents = directTrimEvents;
        diagnostics.DirectTrimmedFrames = directTrimmedFrames;
        diagnostics.OutputMode = outputMode;
        diagnostics.AsioBufferFrames = asioBufferFrames;
        diagnostics.AsioBufferMs = asioBufferFrames * 1000.0 / 48000;
        diagnostics.CaptureBufferMs = captureBuffer;
        diagnostics.ShortReadFrames = shortReads;
        diagnostics.OutputUnderruns = outputUnderruns;
        diagnostics.EndpointStarvedFrames = endpointStarved;
        diagnostics.EndpointStarvedReads = endpointStarvedReads;
        diagnostics.EndpointDroppedFrames = endpointDropped;
        diagnostics.TapDroppedFrames = tapDropped;
        diagnostics.NativeSkippedFrames = nativeSkipped;
        diagnostics.RenderAllocatedBytes = renderAllocated;
        diagnostics.CaptureAllocatedBytes = captureAllocated;
        diagnostics.LowLatency = lowLatency;
        UpdateMeasurementStats(now, skippedFrames, outputUnderruns, outputRingFill, worstLatency, diagnostics);
        diagnostics.GpuAvailable = ModelRuntime.GpuAvailable;
        diagnostics.GpuDeviceName = ModelRuntime.GpuDeviceName;
        diagnostics.GpuStatusError = ModelRuntime.GpuStatusError;
        diagnostics.GpuFallbackReason = ModelRuntime.GpuFallbackReason;

        SampleProcess(now, diagnostics);
        diagnostics.GpuPercent = GpuUsage.Sample();
        return diagnostics;
    }

    private void BeginDiagnosticsSession(long now)
    {
        _diagnosticsSessionActive = true;
        _diagnosticsPrimed = false;
        _diagnosticsSessionStart = now;
        _diagnosticsUnderrunBaseline = 0;
        _diagnosticsShortReadBaseline = 0;
        _diagnosticsSkippedBaseline = 0;
        _diagnosticsEndpointStarvedBaseline = 0;
        _diagnosticsEndpointReadsBaseline = 0;
        _diagnosticsEndpointDroppedBaseline = 0;
        _diagnosticsTapDroppedBaseline = 0;
        _rateLastTick = 0;
        _rateLastUnderruns = 0;
        _rateLastSkipped = 0;
        _rateUnderrunsPerMinute = 0;
        _rateSkippedPerMinute = 0;
        _latencyHistoryCount = 0;
        _latencyHistoryIndex = 0;
        _sourceMetrics.Clear();
    }

    private void ResetDiagnosticsSession()
    {
        _diagnosticsSessionActive = false;
        _diagnosticsPrimed = false;
        _diagnosticsSessionStart = 0;
        _rateLastTick = 0;
        _rateLastUnderruns = 0;
        _rateLastSkipped = 0;
        _rateUnderrunsPerMinute = 0;
        _rateSkippedPerMinute = 0;
        _sourceMetrics.Clear();
    }

    private void UpdateMeasurementStats(
        long now,
        long skippedFrames,
        long outputUnderruns,
        double outputRingFill,
        double worstLatency,
        DiagnosticsDto diagnostics)
    {
        double worstFill = 0;
        double worstDrift = 0;
        var active = _diagnosticsActive;
        active.Clear();
        foreach (var source in _graph.Sources)
        {
            if (source.Kind == SourceKind.File || !source.IsRunning || !source.HasConsumers)
            {
                continue;
            }

            active.Add(source.Id);
            if (!_sourceMetrics.TryGetValue(source.Id, out var state))
            {
                _sourceMetrics[source.Id] = new SourceMetricState
                {
                    FirstTick = now,
                    FirstBufferedMs = source.BufferedMs,
                    FirstFrames = source.SourceFrames,
                };
                continue;
            }

            double seconds = (now - state.FirstTick) / 1000.0;
            if (seconds < 1.0)
            {
                continue;
            }

            double fill = (source.BufferedMs - state.FirstBufferedMs) / seconds;
            if (Math.Abs(fill) > Math.Abs(worstFill))
            {
                worstFill = fill;
            }

            if (source.SampleRate > 0)
            {
                // Prefer the packet-timestamp estimate. The raw frame-rate
                // estimator below is only a fallback: it reads a short window
                // and reports hundreds of ppm of noise on jittery endpoints.
                double ppm = source.SourceDriftPpm;
                if (!double.IsFinite(ppm))
                {
                    long frames = source.SourceFrames - state.FirstFrames;
                    if (frames >= 0)
                    {
                        ppm = ((frames / seconds) / source.SampleRate - 1.0) * 1_000_000.0;
                    }
                }

                if (Math.Abs(ppm) > Math.Abs(worstDrift))
                {
                    worstDrift = ppm;
                }
            }
        }

        var staleSources = _diagnosticsStaleSources;
        staleSources.Clear();
        foreach (string key in _sourceMetrics.Keys)
        {
            if (!active.Contains(key))
            {
                staleSources.Add(key);
            }
        }

        for (int i = 0; i < staleSources.Count; i++)
        {
            _sourceMetrics.Remove(staleSources[i]);
        }

        diagnostics.SourceFillRateMsPerSec = worstFill;
        diagnostics.EstimatedDriftPpm = worstDrift;
        diagnostics.OutputRingFillPercent = outputRingFill;

        if (_rateLastTick > 0)
        {
            double minutes = (now - _rateLastTick) / 60_000.0;
            if (minutes > 0.0)
            {
                long skippedDelta = skippedFrames - _rateLastSkipped;
                long underrunDelta = outputUnderruns - _rateLastUnderruns;
                if (skippedDelta < 0) skippedDelta = 0;
                if (underrunDelta < 0) underrunDelta = 0;
                double skippedRate = skippedDelta / minutes;
                double underrunRate = underrunDelta / minutes;
                _rateSkippedPerMinute = _rateSkippedPerMinute * 0.7 + skippedRate * 0.3;
                _rateUnderrunsPerMinute = _rateUnderrunsPerMinute * 0.7 + underrunRate * 0.3;
            }
        }

        _rateLastTick = now;
        _rateLastSkipped = skippedFrames;
        _rateLastUnderruns = outputUnderruns;
        diagnostics.SkippedFramesPerMinute = _rateSkippedPerMinute;
        diagnostics.UnderrunsPerMinute = _rateUnderrunsPerMinute;

        if (worstLatency > 0)
        {
            _latencyHistory[_latencyHistoryIndex] = worstLatency;
            _latencyHistoryIndex = (_latencyHistoryIndex + 1) % _latencyHistory.Length;
            _latencyHistoryCount = Math.Min(_latencyHistoryCount + 1, _latencyHistory.Length);
        }

        if (_latencyHistoryCount == 0)
        {
            return;
        }

        double sum = 0;
        for (int i = 0; i < _latencyHistoryCount; i++)
        {
            sum += _latencyHistory[i];
        }

        double mean = sum / _latencyHistoryCount;
        double variance = 0;
        for (int i = 0; i < _latencyHistoryCount; i++)
        {
            double delta = _latencyHistory[i] - mean;
            variance += delta * delta;
        }

        diagnostics.LatencyMeanMs = mean;
        diagnostics.LatencyStdDevMs = Math.Sqrt(variance / _latencyHistoryCount);
    }

    private void SampleProcess(long now, DiagnosticsDto diagnostics)
    {
        try
        {
            TimeSpan cpu = _process.TotalProcessorTime;
            if (!_cpuPrimed)
            {
                _cpuPrimed = true;
                _lastCpuTick = now;
                _lastCpuTime = cpu;
            }
            else if (now - _lastCpuTick >= 250)
            {
                double wallMs = now - _lastCpuTick;
                double usedMs = (cpu - _lastCpuTime).TotalMilliseconds;
                _lastCpuPercent = Math.Clamp(usedMs / wallMs * 100.0, 0, Environment.ProcessorCount * 100.0);
                _lastCpuShare = _lastCpuPercent / Environment.ProcessorCount;
                _lastCpuTick = now;
                _lastCpuTime = cpu;
            }

            diagnostics.CpuPercent = _lastCpuPercent;
            diagnostics.CpuShare = _lastCpuShare;
            diagnostics.WorkingSetMb = _process.WorkingSet64 / 1024.0 / 1024.0;
            diagnostics.Threads = _process.Threads.Count;
            diagnostics.ProcessUptimeSeconds = Math.Max(0, (DateTime.Now - _process.StartTime).TotalSeconds);
        }
        catch
        {
            // Process counters can fail during shutdown; the overlay can show dashes.
        }

        diagnostics.ManagedMb = GC.GetTotalMemory(false) / 1024.0 / 1024.0;
    }

    private int _audioFormatRate = -1;
    private string _audioFormatLabel = "";

    /// <summary>Formats once per rate instead of allocating on every tick.</summary>
    private string AudioFormatLabel()
    {
        int rate = AudioEngineConfig.SampleRate;
        if (rate != _audioFormatRate)
        {
            _audioFormatRate = rate;
            _audioFormatLabel = $"{rate / 1000.0:0.#} kHz · stereo · float32";
        }

        return _audioFormatLabel;
    }
}
