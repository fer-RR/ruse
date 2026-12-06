using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NAudio.Wave;

namespace Ruse.App.Audio;

public static partial class LatencySelfTest
{
    /// <summary>
    /// Benchmarks the graph renderer with a modifier per source and every
    /// modifier feeding every output. This exercises the per-node hot path
    /// rather than only the direct output pump.
    /// </summary>
    public static BenchResult BenchmarkGraph(int sources, int outputs, double seconds)
    {
        sources = Math.Max(1, sources);
        outputs = Math.Max(1, outputs);
        seconds = Math.Max(1, seconds);

        var graph = new AudioGraph { AutoRun = false };
        var src = new SourceNode[sources];
        var mods = new ModifierNode[sources];
        var sinks = new OutputNode[outputs];
        long framesMixed = 0;

        for (int i = 0; i < sources; i++)
        {
            src[i] = new SourceNode($"graph-bench{i}", SourceKind.Application) { Gain = 0.75f };
            var tone = new float[4800 * 2];
            for (int s = 0; s < tone.Length; s++)
            {
                tone[s] = 0.2f * MathF.Sin(s * 0.05f);
            }

            src[i].WriteTestSamples(tone);
            graph.AddSource(src[i]);

            mods[i] = new ModifierNode($"graph-bench-fx{i}");
            mods[i].Add(new GainProcessor { Gain = 0.75f });
            graph.AddModifier(mods[i]);
            graph.ConnectSourceToModifier(src[i], mods[i]);
        }

        for (int o = 0; o < outputs; o++)
        {
            var sink = OutputNode.CreateForTest((mix, length) =>
            {
                System.Threading.Interlocked.Add(ref framesMixed, length / 2);
            });
            sink.EnableGraphEngine();
            sink.UnpacedTestSink = true;
            graph.AddOutputNode(sink);
            sink.Start();
            sinks[o] = sink;

            for (int i = 0; i < sources; i++)
            {
                graph.ConnectModifierToOutput(mods[i], sink, 0.75f);
            }
        }

        long allocBefore = GC.GetTotalAllocatedBytes(precise: false);
        var cpuBefore = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
        var feed = new float[4800];
        Array.Fill(feed, 0.2f);
        int feedStop = 0;
        var feeder = new Thread(() =>
        {
            while (Volatile.Read(ref feedStop) == 0)
            {
                for (int i = 0; i < sources; i++)
                {
                    src[i].WriteTestSamples(feed);
                }
            }
        })
        { IsBackground = true, Name = "GraphBenchFeed" };
        feeder.Start();
        graph.StartEngine();
        Thread.Sleep((int)(seconds * 1000));
        Volatile.Write(ref feedStop, 1);
        feeder.Join();
        var cpuAfter = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
        long allocAfter = GC.GetTotalAllocatedBytes(precise: false);
        graph.StopEngine();
        graph.Dispose();
        double cpuMs = (cpuAfter - cpuBefore).TotalMilliseconds;
        return new BenchResult(sources, outputs, seconds, framesMixed, cpuMs, allocAfter - allocBefore);
    }

    public sealed record LiveRouteResult(
        double Seconds,
        long CapturedFrames,
        long MixedFrames,
        long ShortReadFrames,
        double Rms,
        double Peak,
        float SourceMeter,
        string? Fault,
        string Summary);

    /// <summary>
    /// End-to-end live test: captures a real process and pushes it through the
    /// graph into a test sink paced at real time. Reports signal level, capture
    /// progress, and how many frames had to be silence-padded (underruns).
    /// </summary>
    public static LiveRouteResult TestLiveRoute(uint processId, double seconds)
    {
        const int channels = 2;
        seconds = Math.Clamp(seconds, 1.0, 30.0);

        var source = new SourceNode($"live {processId}", SourceKind.Application, processId);
        string? fault = null;
        source.Faulted += (_, reason) => fault = reason;

        double sumSquares = 0;
        double peak = 0;
        long mixedFrames = 0;

        var output = OutputNode.CreateForTest((mix, length) =>
        {
            mixedFrames += length / channels;
            for (int i = 0; i < length; i++)
            {
                double v = mix[i];
                sumSquares += v * v;
                double a = Math.Abs(v);
                if (a > peak)
                {
                    peak = a;
                }
            }
        });

        output.PaceRealTime = true;
        output.Inputs.Add(new OutputNode.Route { Source = source, Gain = 1f });
        output.RefreshRoutes();
        output.Start();
        source.Start();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds && fault == null)
        {
            Thread.Sleep(50);
        }

        double elapsed = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
        long captured = source.CapturedFrames;
        long shortRead = output.ShortReadFrames;
        float meter = source.MeterLevel;



        output.Stop();
        output.Dispose();
        source.Stop();
        source.Dispose();
        long samples = Math.Max(1, mixedFrames * channels);
        double rms = Math.Sqrt(sumSquares / samples);

        string summary =
            $"Live route pid {processId}: captured {captured} frames ({captured / 48000.0:0.00} s of audio), " +
            $"mixed {mixedFrames}, short-read frames {shortRead}, RMS {rms:0.000}, peak {peak:0.000}, " +
            $"source meter {meter:0.000}" +
            (fault == null ? "." : $" | FAULT: {fault}");

        return new LiveRouteResult(
            elapsed, captured, mixedFrames, shortRead, rms, peak, meter, fault, summary);
    }

    public sealed record DeviceRouteResult(
        string Device,
        string PlaybackState,
        bool LowLatency,
        double DeviceLatencyMs,
        long BytesWritten,
        double ExpectedBytes,
        double BufferedMs,
        long CapturedFrames,
        long Underruns,
        long ShortReadFrames,
        float SourceMeter,
        string? Fault,
        string Summary);

    /// <summary>
    /// Full end-to-end test against a real render endpoint: captures a process,
    /// mixes it, and pushes it to the actual WASAPI device. Verifies that the
    /// endpoint is playing, that it consumes audio at real time, and that the
    /// render buffer stays ahead of the device instead of overflowing.
    /// </summary>
    public static DeviceRouteResult TestDeviceRoute(uint processId, double seconds)
    {
        const int channels = 2;
        const int sampleRate = 48000;
        seconds = Math.Clamp(seconds, 1.0, 30.0);

        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        var device = enumerator.GetDefaultAudioEndpoint(
            NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
        string deviceName = device.FriendlyName;

        var source = new SourceNode($"live {processId}", SourceKind.Application, processId);
        string? fault = null;
        source.Faulted += (_, reason) => fault = reason;

        using var graph = new AudioGraph { AutoRun = false };
        graph.AddSource(source);
        var output = graph.AddOutput(device);
        graph.Connect(source, output);
        graph.StartEngine();
        output.Start();
        source.Start();

        // Ignore device/engine startup: buffer priming and capture ramp are not steady-state faults.
        Thread.Sleep(2000);
        long baselineUnderruns = output.Underruns;
        long baselineShortReads = output.ShortReadFrames;
        long baselineBytes = output.BytesWritten;
        long baselineCaptured = source.CapturedFrames;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double bufferedSum = 0;
        int samples = 0;
        while (clock.Elapsed.TotalSeconds < seconds && fault == null)
        {
            bufferedSum += output.BufferedMs;
            samples++;
            Thread.Sleep(50);
        }

        double elapsed = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
        long bytes = Math.Max(0, output.BytesWritten - baselineBytes);
        long captured = Math.Max(0, source.CapturedFrames - baselineCaptured);
        long underruns = Math.Max(0, output.Underruns - baselineUnderruns);
        long shortRead = Math.Max(0, output.ShortReadFrames - baselineShortReads);
        float meter = source.MeterLevel;
        string state = output.PlaybackState;
        bool lowLatency = output.LowLatencyActive;
        double deviceLatency = output.EstimatedLatencyMs;
        double avgBuffered = samples > 0 ? bufferedSum / samples : 0;
        double expectedBytes = elapsed * sampleRate * channels * 4;

        graph.StopEngine();
        graph.Dispose();

        string summary =
            $"Device route on '{deviceName}': state {state}, low-latency {lowLatency}, " +
            $"latency {deviceLatency:0.0} ms, wrote {bytes} bytes (expected ~{expectedBytes:0}), " +
            $"avg buffered {avgBuffered:0.0} ms, captured {captured} frames, underruns {underruns}, " +
            $"short-read frames {shortRead}, source meter {meter:0.000}" +
            (fault == null ? "." : $" | FAULT: {fault}");

        return new DeviceRouteResult(
            deviceName, state, lowLatency, deviceLatency, bytes, expectedBytes,
            avgBuffered, captured, underruns, shortRead, meter, fault, summary);
    }

    public sealed record MonitorRouteResult(
        string Device,
        string SourceFormat,
        string PlaybackState,
        bool LowLatency,
        double MaxBacklogMs,
        double AverageBacklogMs,
        double MaxEngineQueuePercent,
        double MaxLatencyMs,
        long CapturedFrames,
        long SourceFrames,
        long SkippedFrames,
        long Underruns,
        long ShortReadFrames,
        double DriftPpm,
        float SourceMeter,
        bool ClickRisk,
        string? Fault,
        string Summary);

    /// <summary>
    /// Live clock/dropout monitor. Run it while music is playing from the target
    /// process; it reports source fill, drift, output ring fill and underruns.
    /// </summary>
    public static MonitorRouteResult TestLiveMonitor(uint processId, double seconds, string outputMatch)
    {
        seconds = Math.Clamp(seconds, 1.0, 120.0);

        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        var devices = enumerator.EnumerateAudioEndPoints(
            NAudio.CoreAudioApi.DataFlow.Render,
            NAudio.CoreAudioApi.DeviceState.Active).ToList();
        var device = string.IsNullOrWhiteSpace(outputMatch)
            ? enumerator.GetDefaultAudioEndpoint(
                NAudio.CoreAudioApi.DataFlow.Render,
                NAudio.CoreAudioApi.Role.Multimedia)
            : devices.FirstOrDefault(item =>
                item.FriendlyName.Contains(outputMatch, StringComparison.OrdinalIgnoreCase))
              ?? enumerator.GetDefaultAudioEndpoint(
                  NAudio.CoreAudioApi.DataFlow.Render,
                  NAudio.CoreAudioApi.Role.Multimedia);

        string deviceName = device.FriendlyName;
        using var graph = new AudioGraph { AutoRun = false };
        var source = new SourceNode($"monitor {processId}", SourceKind.Application, processId);
        string? fault = null;
        source.Faulted += (_, reason) => fault = reason;
        graph.AddSource(source);
        var output = graph.AddOutput(device);
        graph.Connect(source, output);
        output.Start();
        source.Start();
        graph.StartEngine();

        // Ignore device/engine startup underruns and capture-ramp offset.
        Thread.Sleep(2000);
        long baselineFrames = source.SourceFrames;
        long baselineSkipped = source.SkippedFrames;
        long baselineUnderruns = output.Underruns;
        long baselineShortReads = output.ShortReadFrames;
        long baselineBytes = output.BytesWritten;
        long baselineCaptured = source.CapturedFrames;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double maxBacklog = 0;
        double sumBacklog = 0;
        int samples = 0;
        double maxQueue = 0;
        double maxLatency = 0;
        double maxEndpoint = 0;
        double maxOutputBuffer = 0;
        double maxEngineQueue = 0;
        double maxChain = 0;

        while (clock.Elapsed.TotalSeconds < seconds && fault == null)
        {
            Thread.Sleep(250);
            double backlog = source.BufferedMs;
            maxBacklog = Math.Max(maxBacklog, backlog);
            sumBacklog += backlog;
            samples++;
            maxQueue = Math.Max(maxQueue, output.EngineQueuePercent);
            double latency = output.EstimatedLatencyMs;
            if (latency > maxLatency)
            {
                maxLatency = latency;
                maxEndpoint = output.EndpointLatencyMs;
                maxOutputBuffer = output.BufferedMs;
                maxEngineQueue = output.EngineQueueMs;
                maxChain = output.ChainLatencyMs;
            }
        }

        double elapsed = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
        long captured = source.CapturedFrames;
        long sourceFrames = source.SourceFrames;
        long skipped = source.SkippedFrames - baselineSkipped;
        long underruns = output.Underruns - baselineUnderruns;
        long shortReads = output.ShortReadFrames - baselineShortReads;
        double driftPpm = source.SampleRate > 0
            ? (((sourceFrames - baselineFrames) / elapsed) / source.SampleRate - 1.0) * 1_000_000.0
            : 0;
        float meter = source.MeterLevel;
        string state = output.PlaybackState;
        bool lowLatency = output.LowLatencyActive;
        double endpoint = output.EndpointLatencyMs;
        double outputBuffer = output.BufferedMs;
        double engineQueue = output.EngineQueueMs;
        double chain = output.ChainLatencyMs;
        double estimated = output.EstimatedLatencyMs;
        bool clickRisk = skipped > 0 || underruns > 0 || shortReads > 0 || maxQueue > 80;

        graph.StopEngine();
        graph.Dispose();
        source.Dispose();

        string summary =
            $"Monitor '{deviceName}': source {source.SampleRate} Hz/{source.Channels} ch, " +
            $"state {state}, low-latency {lowLatency}, latency max {maxLatency:0.0} ms " +
            $"(endpoint {maxEndpoint:0.0} + output buffer {maxOutputBuffer:0.0} + engine queue {maxEngineQueue:0.0} + chain {maxChain:0.0}; steady {estimated:0.0}), " +
            $"backlog max/avg {maxBacklog:0.0}/{sumBacklog / Math.Max(1, samples):0.0} ms, " +
            $"engine ring max {maxQueue:0.0}%, captured {captured} frames, raw {sourceFrames}, " +
            $"skipped {skipped}, underruns {underruns}, short reads {shortReads}, " +
            $"drift {driftPpm:+0.0;-0.0;0.0} ppm, meter {meter:0.000}, " +
            $"click risk {(clickRisk ? "YES" : "no")}" +
            (fault == null ? "." : $" | FAULT: {fault}");

        return new MonitorRouteResult(
            deviceName, $"{source.SampleRate} Hz/{source.Channels} ch", state, lowLatency,
            maxBacklog, sumBacklog / Math.Max(1, samples), maxQueue, maxLatency,
            captured, sourceFrames, skipped, underruns, shortReads, driftPpm, meter,
            clickRisk, fault, summary);
    }

    public sealed record GraphRouteResult(
        string Device,
        string PlaybackState,
        bool SourceRunning,
        bool OutputRunning,
        long BytesWritten,
        double ExpectedBytes,
        long CapturedFrames,
        float SourceMeter,
        string? Fault,
        string Summary);

    /// <summary>
    /// Mirrors the UI scenario exactly: an application source is added to the
    /// graph, connected to a device output, and the graph starts both. This
    /// exercises AudioGraph.Connect/EnsureRunning — the same path the window
    /// uses when a cable is dropped between two nodes.
    /// </summary>
    public static GraphRouteResult TestGraphRoute(uint processId, double seconds)
    {
        const int sampleRate = 48000;
        const int channels = 2;
        seconds = Math.Clamp(seconds, 1.0, 30.0);

        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        var device = enumerator.GetDefaultAudioEndpoint(
            NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
        string deviceName = device.FriendlyName;

        using var graph = new AudioGraph();
        var source = new SourceNode($"app {processId}", SourceKind.Application, processId);
        string? fault = null;
        source.Faulted += (_, reason) => fault = reason;

        graph.AddSource(source);
        var output = graph.AddOutput(device);
        graph.Connect(source, output);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds && fault == null)
        {
            Thread.Sleep(50);
        }

        double elapsed = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
        long bytes = output.BytesWritten;
        long captured = source.CapturedFrames;
        float meter = source.MeterLevel;
        string state = output.PlaybackState;
        bool sourceRunning = source.IsRunning;
        bool outputRunning = output.IsRunning;
        double expectedBytes = elapsed * sampleRate * channels * 4;

        graph.Dispose();
        source.Dispose();

        string summary =
            $"Graph route on '{deviceName}': source running {sourceRunning}, output running {outputRunning}, " +
            $"state {state}, wrote {bytes} bytes (expected ~{expectedBytes:0}), " +
            $"captured {captured} frames, source meter {meter:0.000}" +
            (fault == null ? "." : $" | FAULT: {fault}");

        return new GraphRouteResult(
            deviceName, state, sourceRunning, outputRunning, bytes, expectedBytes,
            captured, meter, fault, summary);
    }

    public sealed record ChainBreakResult(
        double LevelWithEffect,
        double LevelAfterRemoval,
        int RoutesAfterRemoval,
        string Summary);

    /// <summary>
    /// Verifies that an effect node really is in the signal path and that
    /// removing it takes the audio with it. A source wired through a gain
    /// modifier into an output must be audible at the modifier's gain, and must
    /// fall silent — with no leftover route — once the modifier is deleted.
    /// </summary>
    public static bool TestModifierFaultRecovery()
    {
        const int channels = 2;
        const int frames = 480;
        var graph = new AudioGraph { AutoRun = false };
        var source = new SourceNode("fault source", SourceKind.Application);
        var modifier = new ModifierNode("Faulting effect");
        modifier.Add(new ThrowingProcessor());
        var output = graph.AddOutputForTest(static (_, _) => { });
        output.EnableGraphEngine();
        graph.AddSource(source);
        graph.AddModifier(modifier);
        graph.ConnectSourceToModifier(source, modifier);
        graph.ConnectModifierToOutput(modifier, output);

        var tone = new float[frames * channels];
        for (int i = 0; i < tone.Length; i++)
        {
            tone[i] = 0.5f;
        }

        source.WriteTestSamples(tone);
        source.WriteTestSamples(tone);
        graph.RenderEngineOnceForTest();
        bool faulted = modifier.Faulted && modifier.FaultCount > 0;

        modifier.ClearChainFault();
        modifier.Clear();
        modifier.Add(new GainProcessor { Gain = 1f });
        graph.RefreshModifiers();
        source.WriteTestSamples(tone);
        source.WriteTestSamples(tone);
        graph.RenderEngineOnceForTest();
        bool recovered = !modifier.Faulted && output.EngineBufferedFrames > 0;

        graph.Dispose();
        source.Dispose();
        return faulted && recovered;
    }

    public static ChainBreakResult TestChainBreak()
    {
        const int channels = 2;
        const int chunkFrames = 480;

        var graph = new AudioGraph { AutoRun = false };
        var source = new SourceNode("chain source", SourceKind.Application);
        var modifier = new ModifierNode("Half gain");
        modifier.Add(new GainProcessor { Gain = 0.5f });

        bool measuringAfter = false;
        double sumWithEffect = 0;
        long framesWithEffect = 0;
        double sumAfterRemoval = 0;
        long framesAfterRemoval = 0;

        var output = graph.AddOutputForTest((mix, length) =>
        {
            for (int i = 0; i < length; i++)
            {
                double v = mix[i];
                if (measuringAfter)
                {
                    sumAfterRemoval += v * v;
                }
                else
                {
                    sumWithEffect += v * v;
                }
            }

            if (measuringAfter)
            {
                framesAfterRemoval += length / channels;
            }
            else
            {
                framesWithEffect += length / channels;
            }
        });

        graph.AddSource(source);
        graph.AddModifier(modifier);
        graph.ConnectSourceToModifier(source, modifier);
        graph.ConnectModifierToOutput(modifier, output);
        var liveRoute = output.Inputs.Count > 0 ? output.Inputs[0] : null;

        // A constant tone so the mix is not silent.
        var tone = new float[chunkFrames];
        for (int i = 0; i < tone.Length; i++)
        {
            tone[i] = 0.8f;
        }

        var mix = new float[chunkFrames * channels];
        var temp = new float[chunkFrames * channels];
        var bytes = new byte[chunkFrames * channels * 4];

        void Feed(int chunks)
        {
            for (int i = 0; i < chunks; i++)
            {
                source.WriteTestSamples(tone);
                source.WriteTestSamples(tone);
                output.RenderChunk(mix, temp, bytes, channels);
            }
        }

        Feed(20);

        double levelWithEffect = framesWithEffect > 0
            ? Math.Sqrt(sumWithEffect / (framesWithEffect * channels))
            : 0;

        // Now remove the effect: the chain is broken, so the source must stop
        // reaching the output entirely.
        graph.RemoveModifier(modifier);

        int routesAfter = output.Inputs.Count;
        bool subscriptionCleared = liveRoute == null || liveRoute.Subscription == null;
        measuringAfter = true;

        Feed(20);

        double levelAfterRemoval = framesAfterRemoval > 0
            ? Math.Sqrt(sumAfterRemoval / (framesAfterRemoval * channels))
            : 0;

        graph.Dispose();
        source.Dispose();

        float faultPeak = 0;
        var faultSource = new SourceNode("Pump fault source", SourceKind.Application);
        var faultOutput = OutputNode.CreateForTest((faultMix, length) =>
        {
            for (int i = 0; i < length; i++)
            {
                faultPeak = Math.Max(faultPeak, Math.Abs(faultMix[i]));
            }
        });
        var faultRoute = new OutputNode.Route { Source = faultSource };
        faultRoute.Processors = new IAudioProcessor[] { new ThrowingProcessor() };
        faultOutput.Inputs.Add(faultRoute);
        faultOutput.RefreshRoutes();
        faultSource.WriteTestSamples(tone);
        faultSource.WriteTestSamples(tone);
        faultOutput.RenderChunk(mix, temp, bytes, channels);
        bool effectFaultContained = faultPeak == 0;
        faultOutput.Dispose();
        faultSource.Dispose();

        bool pass = levelWithEffect > 0.3 && levelWithEffect < 0.5 && levelAfterRemoval < 0.0001 && routesAfter == 0 && subscriptionCleared && effectFaultContained;

        string summary =
            $"Chain break: level through effect {levelWithEffect:0.000} (expected ~0.40 = 0.80 x 0.50), " +
            $"level after removing effect {levelAfterRemoval:0.000}, routes left {routesAfter}, " +
            $"subscription cleared {subscriptionCleared}, effect fault contained {effectFaultContained} " +
            $"-> {(pass ? "PASS" : "FAIL")}";

        return new ChainBreakResult(levelWithEffect, levelAfterRemoval, routesAfter, summary);
    }

    /// <summary>Exercises the lock-free SPSC ring under concurrent producer/consumer load.</summary>
    public static string TestRingBuffer()
    {
        const int total = 500_000;
        const int capacity = 4096;
        var ring = new FloatRingBuffer(capacity);
        var received = new float[total];
        int readCount = 0;
        int writeCount = 0;
        var failure = "";

        var producer = new Thread(() =>
        {
            var block = new float[257];
            try
            {
                while (writeCount < total)
                {
                    int n = Math.Min(block.Length, total - writeCount);
                    for (int i = 0; i < n; i++)
                    {
                        block[i] = writeCount + i;
                    }

                    int written = ring.Write(block.AsSpan(0, n));
                    writeCount += written;
                    if (written == 0)
                    {
                        Thread.SpinWait(64);
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }
        });

        var consumer = new Thread(() =>
        {
            var block = new float[313];
            try
            {
                while (readCount < total)
                {
                    int read = ring.Read(block);
                    if (read == 0)
                    {
                        Thread.SpinWait(64);
                        continue;
                    }

                    for (int i = 0; i < read; i++)
                    {
                        received[readCount++] = block[i];
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }
        });

        producer.Start();
        consumer.Start();
        bool completed = producer.Join(TimeSpan.FromSeconds(10)) &&
                         consumer.Join(TimeSpan.FromSeconds(10));
        bool ordered = completed && failure.Length == 0;
        for (int i = 0; ordered && i < total; i++)
        {
            if (received[i] != i)
            {
                ordered = false;
                failure = $"sequence broke at {i}: {received[i]}";
            }
        }

        return $"SPSC ring: {readCount}/{total} floats, capacity {capacity}, " +
               $"ordered {(ordered ? "yes" : "no")}, failure {(failure.Length == 0 ? "none" : failure)} " +
               $"-> {(ordered ? "PASS" : "FAIL")}";
    }

    public sealed record ClipGuardTestResult(bool Passed, string Summary);

    /// <summary>Checks that hot transients are contained and the guard releases.</summary>
    public static ClipGuardTestResult TestClipGuard()
    {
        const int channels = 2;
        const int frames = 240;
        var guard = new ClipGuard();
        var block = new float[frames * channels];

        Array.Fill(block, 2f);
        guard.Process(block, frames);
        float hotPeak = 0f;
        for (int i = 0; i < block.Length; i++)
        {
            hotPeak = Math.Max(hotPeak, MathF.Abs(block[i]));
        }

        bool contained = hotPeak < 1f && hotPeak > 0.8f && guard.Engaged;

        Array.Fill(block, 0.5f);
        for (int i = 0; i < 400; i++)
        {
            Array.Fill(block, 0.5f);
            guard.Process(block, frames);
        }

        Array.Fill(block, 0.5f);
        guard.Process(block, frames);

        float quietPeak = 0f;
        for (int i = 0; i < block.Length; i++)
        {
            quietPeak = Math.Max(quietPeak, MathF.Abs(block[i]));
        }

        bool released = Math.Abs(quietPeak - 0.5f) < 0.01f && !guard.Engaged;
        bool passed = contained && released;
        return new ClipGuardTestResult(passed,
            $"Clip guard: hot peak {hotPeak:0.000}, quiet peak {quietPeak:0.000}, " +
            $"engaged {guard.Engaged} -> {(passed ? "PASS" : "FAIL")}");
    }

    public sealed record SidechainTestResult(bool Passed, string Summary);

    /// <summary>
    /// Checks the sidechain ducker envelope and that key links are registered
    /// separately from audible source inputs.
    /// </summary>
    public static SidechainTestResult TestSidechain()
    {
        const int channels = 2;
        const int frames = 240;

        var ducker = new SidechainDuckerProcessor();
        SetSidechainParameter(ducker, "Threshold", -30f);
        SetSidechainParameter(ducker, "Duck", -20f);
        SetSidechainParameter(ducker, "Attack", 0.5f);
        SetSidechainParameter(ducker, "Release", 50f);

        var signal = new float[frames * channels];
        var key = new float[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            signal[i * channels] = 0.5f;
            signal[(i * channels) + 1] = 0.5f;
            key[i * channels] = 0.5f;
            key[(i * channels) + 1] = 0.5f;
        }

        float open = RunDuckerBlock(ducker, signal, ReadOnlySpan<float>.Empty, frames);
        for (int i = 0; i < 20; i++)
        {
            open = RunDuckerBlock(ducker, signal, key, frames);
        }

        for (int i = 0; i < 40; i++)
        {
            RunDuckerBlock(ducker, signal, ReadOnlySpan<float>.Empty, frames);
        }

        float released = RunDuckerBlock(ducker, signal, ReadOnlySpan<float>.Empty, frames);

        bool envelopeOk = open < 0.12f && open > 0.03f && released > 0.45f;

        var graph = new AudioGraph { AutoRun = false };
        var main = new SourceNode("main", SourceKind.Application);
        var keySource = new SourceNode("key", SourceKind.Application);
        var modifier = new ModifierNode("Ducker");
        modifier.Add(new SidechainDuckerProcessor());
        graph.AddSource(main);
        graph.AddSource(keySource);
        graph.AddModifier(modifier);
        graph.ConnectSourceToModifier(main, modifier);
        graph.ConnectSourceToModifierSidechain(keySource, modifier);
        bool wiringOk = modifier.Inputs.Count == 1 &&
                        modifier.SidechainInputs.Count == 1 &&
                        modifier.SidechainInputs[0] == keySource;
        graph.ConnectSourceToModifierSidechain(keySource, modifier);
        graph.SetSourceSidechainSettings(keySource, modifier, 0.5f, inverted: true, enabled: true);
        wiringOk &= modifier.SidechainSourceSettings.TryGetValue(keySource, out var keySettings) &&
                    Math.Abs(keySettings.Gain - 0.5f) < 1e-6f &&
                    keySettings.Inverted &&
                    keySettings.Enabled;
        graph.DisconnectSourceFromModifierSidechain(keySource, modifier);
        wiringOk &= modifier.SidechainInputs.Count == 0 &&
                    !modifier.SidechainSourceSettings.ContainsKey(keySource);

        var chain = new ChainProcessor("key chain");
        chain.Add(new SidechainDuckerProcessor());
        bool chainOk = SidechainRouting.Supports(chain) &&
                       SidechainRouting.Supports(new SidechainDuckerProcessor()) &&
                       !SidechainRouting.Supports(new GainProcessor());

        var engineGraph = new AudioGraph { AutoRun = false };
        var mainEngineSource = new SourceNode("main engine", SourceKind.Application);
        var keyEngineSource = new SourceNode("key engine", SourceKind.Application);
        var engineDucker = new SidechainDuckerProcessor();
        SetSidechainParameter(engineDucker, "Threshold", -30f);
        SetSidechainParameter(engineDucker, "Duck", -20f);
        SetSidechainParameter(engineDucker, "Attack", 0.5f);
        SetSidechainParameter(engineDucker, "Release", 50f);
        var engineModifier = new ModifierNode("Engine ducker");
        engineModifier.Add(engineDucker);
        var keyEngineModifier = new ModifierNode("Engine key chain");
        keyEngineModifier.Add(new GainProcessor());
        engineGraph.AddSource(mainEngineSource);
        engineGraph.AddSource(keyEngineSource);
        engineGraph.AddModifier(engineModifier);
        engineGraph.AddModifier(keyEngineModifier);
        var engineOutput = engineGraph.AddOutputForTest(static (_, _) => { });
        engineOutput.UseGraphEngine = true;
        engineGraph.ConnectSourceToModifier(mainEngineSource, engineModifier);
        engineGraph.ConnectSourceToModifier(keyEngineSource, keyEngineModifier);
        engineGraph.ConnectModifierToModifierSidechain(keyEngineModifier, engineModifier);
        engineGraph.ConnectModifierToOutput(engineModifier, engineOutput);
        engineGraph.RenderEngineOnceForTest();

        var engineFeed = new float[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            engineFeed[i * channels] = 0.5f;
            engineFeed[(i * channels) + 1] = 0.5f;
        }

        for (int i = 0; i < 10; i++)
        {
            mainEngineSource.WriteTestSamples(engineFeed);
            keyEngineSource.WriteTestSamples(engineFeed);
            engineGraph.RenderEngineOnceForTest();
        }

        engineOutput.ClearEngineAudio();
        for (int i = 0; i < 10; i++)
        {
            mainEngineSource.WriteTestSamples(engineFeed);
            keyEngineSource.WriteTestSamples(engineFeed);
            engineGraph.RenderEngineOnceForTest();
        }

        float engineLevel = engineOutput.DrainEngineLevelForTest(frames);
        bool engineOk = engineLevel > 0.03f && engineLevel < 0.12f;

        bool passed = envelopeOk && wiringOk && chainOk && engineOk;
        return new SidechainTestResult(passed,
            $"Sidechain: ducked {open:0.000}, released {released:0.000}, " +
            $"wiring {(wiringOk ? "ok" : "FAIL")}, chain {(chainOk ? "ok" : "FAIL")}, " +
            $"engine {engineLevel:0.000} {(engineOk ? "ok" : "FAIL")} " +
            $"-> {(passed ? "PASS" : "FAIL")}");
    }

    private static void SetSidechainParameter(IAudioProcessor processor, string name, float value)
    {
        if (processor is not IParameterizedProcessor parameterized)
        {
            return;
        }

        var parameter = parameterized.Parameters.FirstOrDefault(item => item.Name == name);
        parameter?.Set(value);
    }

    private static float RunDuckerBlock(
        SidechainDuckerProcessor ducker,
        float[] signal,
        ReadOnlySpan<float> key,
        int frames)
    {
        for (int i = 0; i < signal.Length; i++)
        {
            signal[i] = 0.5f;
        }

        ducker.SetSidechain(key, frames);
        ducker.Process(signal, frames);
        double sum = 0;
        for (int i = 0; i < signal.Length; i++)
        {
            sum += Math.Abs(signal[i]);
        }

        return (float)(sum / signal.Length);
    }

    /// <summary>
    /// Checks that one source feeding two outputs gives both outputs the same
    /// signal. Each output renders on its own thread, so the source has to hand
    /// every consumer its own copy of the audio.
    /// </summary>
    public static string TestFanOut()
    {
        const int channels = 2;
        const int sampleRate = 48000;
        const int chunkFrames = 240;

        var source = new SourceNode("fanout", SourceKind.Application);

        // Feed the source the way a capture would: a block every 5 ms, for
        // as long as the test runs.
        var feeding = true;
        var feeder = new Thread(() =>
        {
            double phase = 0;
            var block = new float[chunkFrames * channels];
            while (feeding)
            {
                for (int i = 0; i < chunkFrames; i++)
                {
                    float v = (float)(0.5 * Math.Sin(phase));
                    block[i * channels] = v;
                    block[(i * channels) + 1] = v;
                    phase += 2 * Math.PI * 440 / sampleRate;
                }

                source.WriteTestSamples(block);
                Thread.Sleep(5);
            }
        })
        {
            IsBackground = true,
            Name = "FanOutFeeder",
        };

        double levelA = 0;
        double levelB = 0;

        var outputA = OutputNode.CreateForTest((mix, length) =>
        {
            for (int i = 0; i < length; i++)
            {
                levelA += Math.Abs(mix[i]);
            }
        });

        var outputB = OutputNode.CreateForTest((mix, length) =>
        {
            for (int i = 0; i < length; i++)
            {
                levelB += Math.Abs(mix[i]);
            }
        });

        outputA.PaceRealTime = true;
        outputB.PaceRealTime = true;
        outputA.Inputs.Add(new OutputNode.Route { Source = source, Gain = 1f });
        outputB.Inputs.Add(new OutputNode.Route { Source = source, Gain = 1f });
        outputA.RefreshRoutes();
        outputB.RefreshRoutes();

        outputA.Start();
        outputB.Start();
        feeder.Start();
        Thread.Sleep(1500);
        feeding = false;
        feeder.Join(1000);

        double buffered = source.BufferedMs;
        outputA.Stop();
        outputB.Stop();
        outputA.Dispose();
        outputB.Dispose();
        source.Dispose();

        // Both outputs should have received roughly the same energy.
        double balance = Math.Abs(levelA - levelB) / Math.Max(levelA, levelB);
        bool pass = levelA > 1.0 && levelB > 1.0 && balance < 0.1;

        return $"Fan-out: output A {levelA:0.0}, output B {levelB:0.0}, difference {balance * 100:0.0}%, " +
               $"source backlog {buffered:0} ms, skipped {source.SkippedFrames} frames " +
               $"-> {(pass ? "PASS" : "FAIL")}";
    }

    /// <summary>
    /// Checks that a saved chain (subgraph) builds the right processors, runs
    /// them in order, and survives a preset round-trip.
    /// </summary>
    public static string TestChainProcessor()
    {
        var definition = new SubgraphDefinition { Name = "Test chain" };
        definition.Elements.Add(new SubgraphElement
        {
            TypeId = GainProcessor.Id,
            Parameters = { ["Gain"] = 0.5f },
        });
        definition.Elements.Add(new SubgraphElement
        {
            TypeId = HighPassProcessor.Id,
            Parameters = { ["Cutoff"] = 200f },
        });

        var chain = definition.CreateProcessor();
        if (chain.Processors.Count != 2)
        {
            return $"chain: built {chain.Processors.Count} effects, expected 2 -> FAIL";
        }

        // A constant signal has no high-frequency content, so the high-pass
        // inside the chain must flatten it completely.
        var buffer = new float[512];
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = 1f;
        }

        chain.Process(buffer, 256);

        // A high-pass needs a few samples to settle, so look at the tail of
        // the block rather than the transient at the start.
        double peak = 0;
        for (int j = buffer.Length - 64; j < buffer.Length; j++)
        {
            peak = Math.Max(peak, Math.Abs(buffer[j]));
        }

        // The chain must survive being written to a preset and read back.
        var entry = PresetSerializer.SerializeProcessor(chain);
        var restored = PresetSerializer.CreateProcessor(entry) as ChainProcessor;
        bool roundTrip = restored != null && restored.Processors.Count == 2;

        bool pass = peak < 0.01 && roundTrip;
        return $"chain: {chain.Processors.Count} effects, DC peak after chain {peak:0.0000}, " +
               $"preset round-trip {roundTrip} -> {(pass ? "PASS" : "FAIL")}";
    }

    /// <summary>
    /// Measures the delay a listener actually hears: it captures the target
    /// process the way the router does (process loopback) and simultaneously
    /// captures the render endpoint's loopback (what comes out of the
    /// speakers), then cross-correlates the two.
    ///
    /// The difference between the two is the whole chain: the app's own
    /// buffering plus whatever the app being captured does internally.
    /// </summary>
    public static string TestEndToEndDelay(uint processId, double seconds)
    {
        seconds = Math.Clamp(seconds, 2.0, 30.0);

        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        var renderDevice = enumerator.GetDefaultAudioEndpoint(
            NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);

        var processSamples = new List<float>(48000 * 8);
        var deviceSamples = new List<float>(48000 * 8);
        int processPackets = 0;
        double processPeak = 0;
        int devicePackets = 0;

        // A: the process, tapped exactly like the router taps it.
        var processCapture = new ProcessLoopbackCapture(processId);
        processCapture.DataAvailable += (_, e) =>
        {
            lock (processSamples)
            {
                processPackets++;
                int count = e.BytesRecorded / 2;
                for (int i = 0; i < count; i += 2)
                {
                    float l = BitConverter.ToInt16(e.Buffer, i * 2) * (1f / 32768f);
                    float r = BitConverter.ToInt16(e.Buffer, (i + 1) * 2) * (1f / 32768f);
                    processPeak = Math.Max(processPeak, Math.Max(Math.Abs(l), Math.Abs(r)));
                    processSamples.Add((l + r) * 0.5f);
                }
            }
        };

        // B: the speakers, as the listener hears them.
        var recorder = new NAudio.Wave.WasapiRecorderBuilder()
            .WithDevice(renderDevice)
            .WithSharedMode()
            .WithEventSync()
            .WithLoopbackCapture()
            .Build();

        recorder.DataAvailable += (span, flags, devPos, qpcPos) =>
        {
            if (span.Length == 0)
            {
                return;
            }

            // The endpoint's mix format may be float or 32-bit int, and it can
            // be WAVE_FORMAT_EXTENSIBLE, so decode by bits rather than by
            // casting blindly.
            lock (deviceSamples)
            {
                devicePackets++;
                if (recorder.WaveFormat.BitsPerSample == 32 &&
                    recorder.WaveFormat.Encoding == NAudio.Wave.WaveFormatEncoding.IeeeFloat)
                {
                    var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(span);
                    for (int i = 0; i + 1 < floats.Length; i += 2)
                    {
                        deviceSamples.Add((floats[i] + floats[i + 1]) * 0.5f);
                    }
                }
                else if (recorder.WaveFormat.BitsPerSample == 32)
                {
                    var ints = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(span);
                    for (int i = 0; i + 1 < ints.Length; i += 2)
                    {
                        deviceSamples.Add((ints[i] / 2147483648f + ints[i + 1] / 2147483648f) * 0.5f);
                    }
                }
                else
                {
                    var shorts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(span);
                    for (int i = 0; i + 1 < shorts.Length; i += 2)
                    {
                        deviceSamples.Add((shorts[i] / 32768f + shorts[i + 1] / 32768f) * 0.5f);
                    }
                }
            }
        };

        processCapture.Start();
        recorder.StartRecording();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            Thread.Sleep(100);
        }

        recorder.StopRecording();
        recorder.Dispose();
        processCapture.Stop();
        processCapture.Dispose();

        float[] a;
        float[] b;
        lock (processSamples)
        {
            a = processSamples.ToArray();
        }

        lock (deviceSamples)
        {
            b = deviceSamples.ToArray();
        }

        if (a.Length < 48000 || b.Length < 48000)
        {
            return $"delay: not enough audio (process {a.Length} samples, device {b.Length} samples) -> inconclusive";
        }

        // Energy envelope at 1 ms resolution.
        const int hop = 48; // 1 ms at 48 kHz
        int aBins = a.Length / hop;
        int bBins = b.Length / hop;
        var envA = new float[aBins];
        var envB = new float[bBins];

        for (int i = 0; i < aBins; i++)
        {
            envA[i] = Envelope(a, i, hop);
        }

        for (int i = 0; i < bBins; i++)
        {
            envB[i] = Envelope(b, i, hop);
        }

        // Match click onsets rather than correlating envelopes: a sparse
        // signal makes envelope correlation ambiguous (many lags score alike).
        var onsetsA = FindOnsets(envA);
        var onsetsB = FindOnsets(envB);

        if (onsetsA.Count < 3 || onsetsB.Count < 3)
        {
            float maxA = 0, maxB = 0;
            foreach (float v in envA) if (v > maxA) maxA = v;
            foreach (float v in envB) if (v > maxB) maxB = v;
            return $"delay: too few onsets to align (process {onsetsA.Count} peak {maxA:0.000}, " +
                   $"device {onsetsB.Count} peak {maxB:0.000}) | " +
                   $"process packets {processPackets} raw peak {processPeak:0.0000} format {processCapture.WaveFormat}, " +
                   $"device packets {devicePackets} format {recorder.WaveFormat} -> inconclusive";
        }

        var offsets = new List<int>();
        foreach (int ta in onsetsA)
        {
            int best = int.MaxValue;
            int bestDelta = 0;
            foreach (int tb in onsetsB)
            {
                int delta = tb - ta;
                if (delta < -2500 || delta > 2500)
                {
                    continue;
                }

                if (Math.Abs(delta) < Math.Abs(bestDelta) || best == int.MaxValue)
                {
                    best = tb;
                    bestDelta = delta;
                }
            }

            if (best != int.MaxValue)
            {
                offsets.Add(bestDelta);
            }
        }

        if (offsets.Count < 3)
        {
            return "delay: could not align onsets -> inconclusive";
        }

        offsets.Sort();
        int median = offsets[offsets.Count / 2];
        int min = offsets[0];
        int max = offsets[^1];

        // The trend: is the delay growing (a starved audio thread) or fixed?
        var trend = new List<string>();
        int half = offsets.Count / 2;
        int early = offsets[Math.Max(0, half / 2)];
        int late = offsets[Math.Min(offsets.Count - 1, half + (half / 2))];
        trend.Add($"first={early}ms last={late}ms");

        return $"delay (process tap -> speakers): median {median} ms, range {min}..{max} ms over {offsets.Count} clicks, " +
               $"trend {string.Join(" ", trend)}; " +
               $"process audio {a.Length / 48000.0:0.0} s, speaker audio {b.Length / 48000.0:0.0} s";
    }

    /// <summary>Finds the rising edges of bursts in a 1 ms energy envelope.</summary>
    private static List<int> FindOnsets(float[] envelope)
    {
        float max = 0;
        foreach (float v in envelope)
        {
            if (v > max)
            {
                max = v;
            }
        }

        var onsets = new List<int>();
        float threshold = Math.Max(0.01f, max * 0.25f);
        int last = -100;

        for (int i = 1; i < envelope.Length; i++)
        {
            if (envelope[i] > threshold && envelope[i - 1] <= threshold && i - last > 40)
            {
                onsets.Add(i);
                last = i;
            }
        }

        return onsets;
    }

    private static float Envelope(float[] samples, int bin, int hop)
    {
        double sum = 0;
        int start = bin * hop;
        for (int j = 0; j < hop && start + j < samples.Length; j++)
        {
            float v = samples[start + j];
            if (!float.IsFinite(v))
            {
                continue;
            }

            sum += v * v;
        }

        return (float)Math.Sqrt(sum / hop);
    }

    /// <summary>
    /// Measures where the delay in a live route comes from: the capture ring
    /// filling up, the mixer consuming at a different rate, or a one-off offset
    /// created at startup.
    /// </summary>
    public static string TestLatencyProfile(uint processId, double seconds)
    {
        seconds = Math.Clamp(seconds, 1.0, 30.0);

        var source = new SourceNode($"latency {processId}", SourceKind.Application, processId);
        long consumed = 0;

        var output = OutputNode.CreateForTest((mix, length) =>
        {
            consumed += length / 2;
        });

        output.PaceRealTime = true;
        output.Inputs.Add(new OutputNode.Route { Source = source, Gain = 1f });
        output.RefreshRoutes();
        output.Start();
        source.Start();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var samples = new List<string>();

        while (clock.Elapsed.TotalSeconds < seconds)
        {
            Thread.Sleep(250);
            double elapsed = clock.Elapsed.TotalSeconds;
            long captured = source.CapturedFrames;
            samples.Add(
                $"t={elapsed:0.00}s captured={captured / 48000.0 * 1000:0}ms consumed={consumed / 48000.0 * 1000:0}ms " +
                $"ring={source.BufferedMs:0}ms meter={source.MeterLevel:0.00}");
        }

        long finalCaptured = source.CapturedFrames;
        double finalRing = source.BufferedMs;
        output.Stop();
        output.Dispose();
        source.Stop();
        source.Dispose();
        double drift = (finalCaptured - consumed) / 48000.0 * 1000.0;

        return "latency profile: " + string.Join(" | ", samples) +
               $" | drift (captured-consumed) {drift:0} ms, final ring {finalRing:0} ms";
    }

    /// <summary>
    /// Writes the same short tone in every supported format, then reads each
    /// file back through the matching decoder. Proves the file writer and the
    /// Media Foundation encoders, not just that a file appeared.
    /// </summary>
    public static string TestFileRecorder()
    {
        string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Ruse-record-test");
        var results = new List<string>();
        bool allPassed = true;

        try
        {
            if (System.IO.Directory.Exists(folder))
            {
                System.IO.Directory.Delete(folder, recursive: true);
            }

            System.IO.Directory.CreateDirectory(folder);

            const int totalFrames = 14400; // 0.3 s
            const int chunkFrames = 240;

            foreach (var info in AudioFileFormats.All)
            {
                string path = System.IO.Path.Combine(folder, "tone." + info.Extension);
                bool passed = false;
                double seconds = 0;
                float peak = 0;
                string detail = string.Empty;

                try
                {
                    using (var recorder = new AudioFileRecorder(path, info.Format))
                    {
                        var block = new float[chunkFrames * 2];
                        for (int start = 0; start < totalFrames; start += chunkFrames)
                        {
                            for (int frame = 0; frame < chunkFrames; frame++)
                            {
                                float value = (float)(0.5 * Math.Sin(
                                    2 * Math.PI * 440 * (start + frame) / 48000.0));
                                block[frame * 2] = value;
                                block[frame * 2 + 1] = value;
                            }

                            recorder.Write(block, block.Length);
                        }

                        recorder.Stop();
                        if (recorder.LastError != null)
                        {
                            detail = recorder.LastError;
                        }
                    }

                    if (string.IsNullOrEmpty(detail) && System.IO.File.Exists(path))
                    {
                        using WaveStream reader = info.Format is AudioFileFormat.Mp3 or AudioFileFormat.Flac or AudioFileFormat.Aac or AudioFileFormat.Wma
                            ? new MediaFoundationReader(path)
                            : new WaveFileReader(path);

                        int expectedBits = info.Format switch
                        {
                            AudioFileFormat.Wav16 => 16,
                            AudioFileFormat.Wav24 => 24,
                            AudioFileFormat.Wav32Float => 32,
                            AudioFileFormat.Flac => 24,
                            _ => 0,
                        };

                        bool formatOk = expectedBits == 0 ||
                            reader.WaveFormat.BitsPerSample == expectedBits;
                        bool encodingOk = info.Format != AudioFileFormat.Wav32Float ||
                            (reader is WaveFileReader floatWav &&
                             floatWav.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat);

                        var samples = new float[reader.WaveFormat.SampleRate * reader.WaveFormat.Channels];
                        int read = reader.ToSampleProvider().Read(samples.AsSpan());
                        for (int i = 0; i < read; i++)
                        {
                            peak = Math.Max(peak, Math.Abs(samples[i]));
                        }

                        // Very short FLAC files report TotalTime=0 in Media
                        // Foundation even though the decoded samples are there.
                        seconds = read / (double)(reader.WaveFormat.SampleRate * reader.WaveFormat.Channels);
                        passed = formatOk && encodingOk && read > 0 &&
                                 seconds > 0.2 && seconds < 0.8 && peak > 0.1;
                    }
                    else if (string.IsNullOrEmpty(detail))
                    {
                        detail = "file was not created";
                    }
                }
                catch (Exception ex)
                {
                    detail = ex.GetType().Name + ": " + ex.Message;
                }

                allPassed &= passed;
                results.Add($"{info.DisplayName}: {seconds:0.00}s peak {peak:0.00}" +
                            (passed ? string.Empty : $" ({detail})"));
            }

            // The writer test above is direct. This one runs the real output
            // pump for a moment, so the node path (open, pace, write, finalize)
            // is covered too. With no routes it records silence.
            string nodePath = System.IO.Path.Combine(folder, "node.wav");
            bool nodePassed = false;
            string nodeDetail = string.Empty;
            double nodeSeconds = 0;
            long nodeFrames = 0;
            try
            {
                using (var output = OutputNode.CreateForFile(nodePath, AudioFileFormat.Wav16))
                {
                    output.UseGraphEngine = false;
                    output.Start();
                    Thread.Sleep(350);
                    output.Stop();
                    nodeSeconds = output.RecordedSeconds;
                    nodeDetail = output.RecordingError ?? string.Empty;
                }

                if (string.IsNullOrEmpty(nodeDetail) && System.IO.File.Exists(nodePath))
                {
                    using var reader = new WaveFileReader(nodePath);
                    nodeFrames = reader.Length / reader.WaveFormat.BlockAlign;
                }

                nodePassed = string.IsNullOrEmpty(nodeDetail) && nodeSeconds > 0.2 && nodeFrames > 0;
            }
            catch (Exception ex)
            {
                nodeDetail = ex.GetType().Name + ": " + ex.Message;
            }

            allPassed &= nodePassed;
            results.Add($"node pump: {nodeSeconds:0.00}s {nodeFrames} frames" +
                        (nodePassed ? string.Empty : $" ({nodeDetail})"));

            // Finally, feed a route while the pump is running. This is the
            // path a real source takes: subscription -> mix -> recorder.
            string routePath = System.IO.Path.Combine(folder, "route.wav");
            bool routePassed = false;
            string routeDetail = string.Empty;
            double routeSeconds = 0;
            float routePeak = 0;
            try
            {
                using var graph = new AudioGraph { AutoRun = false };
                var source = new SourceNode("Recorder test tone", SourceKind.Application);
                var output = graph.AddOutputForFile(routePath, AudioFileFormat.Wav16);
                graph.AddSource(source);
                graph.Connect(source, output);
                output.Start();
                graph.StartEngine();

                var block = new float[960 * 2]; // 20 ms
                for (int part = 0; part < 14; part++)
                {
                    for (int frame = 0; frame < 960; frame++)
                    {
                        float value = (float)(0.5 * Math.Sin(
                            2 * Math.PI * 440 * ((part * 960) + frame) / 48000.0));
                        block[frame * 2] = value;
                        block[frame * 2 + 1] = value;
                    }

                    source.WriteTestSamples(block);
                    Thread.Sleep(20);
                }

                Thread.Sleep(80);
                graph.StopEngine();
                output.Stop();
                routeSeconds = output.RecordedSeconds;
                routeDetail = output.RecordingError ?? string.Empty;

                if (string.IsNullOrEmpty(routeDetail) && System.IO.File.Exists(routePath))
                {
                    using var reader = new WaveFileReader(routePath);
                    var samples = new float[reader.WaveFormat.SampleRate * reader.WaveFormat.Channels];
                    int read = reader.ToSampleProvider().Read(samples.AsSpan());
                    for (int i = 0; i < read; i++)
                    {
                        routePeak = Math.Max(routePeak, Math.Abs(samples[i]));
                    }
                }

                routePassed = string.IsNullOrEmpty(routeDetail) &&
                              routeSeconds > 0.15 && routePeak > 0.1;
            }
            catch (Exception ex)
            {
                routeDetail = ex.GetType().Name + ": " + ex.Message;
            }

            allPassed &= routePassed;
            results.Add($"route to file: {routeSeconds:0.00}s peak {routePeak:0.00}" +
                        (routePassed ? string.Empty : $" ({routeDetail})"));
        }
        catch (Exception ex)
        {
            allPassed = false;
            results.Add("setup failed: " + ex.Message);
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(folder))
                {
                    System.IO.Directory.Delete(folder, recursive: true);
                }
            }
            catch
            {
            }
        }

        return string.Join(" | ", results) + " -> " + (allPassed ? "PASS" : "FAIL");
    }

    private sealed class ThrowingProcessor : IAudioProcessor
    {
        public string TypeId => "test-throwing";
        public string DisplayName => "Throwing test effect";

        public void Process(Span<float> samples, int frames) =>
            throw new InvalidOperationException("test effect failure");

        public void Reset()
        {
        }
    }
}