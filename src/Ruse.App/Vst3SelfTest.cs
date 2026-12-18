using System.IO;
using NAudio.Wave;
using Ruse.App.Audio;

namespace Ruse.App;

internal static class Vst3SelfTest
{
    public static string RunPlugin(string identifier, int timeoutSeconds = 60)
    {
        using var processor = new Vst3Processor(identifier);
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!processor.IsReady && processor.Error == null && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(50);
        }

        if (!processor.IsReady)
        {
            return $"FAILED: {processor.Error ?? "timed out waiting for the plugin"}";
        }

        var block = new float[480 * 2];
        double rms = 0;
        for (int pass = 0; pass < 10; pass++)
        {
            for (int frame = 0; frame < 480; frame++)
            {
                float sample = 0.2f * MathF.Sin(2f * MathF.PI * 440f * (pass * 480 + frame) / 48000f);
                block[frame * 2] = sample;
                block[frame * 2 + 1] = sample;
            }

            processor.Process(block, 480);
            if (pass == 9)
            {
                for (int i = 0; i < block.Length; i++)
                {
                    rms += block[i] * block[i];
                }
            }
        }

        rms = Math.Sqrt(rms / block.Length);
        string state = processor.CaptureStateBase64() is { Length: > 0 } saved ? $"{saved.Length} chars" : "none";

        var preset = PresetSerializer.SerializeProcessor(processor);
        string restore = "skipped";
        using (var restored = PresetSerializer.CreateProcessor(preset) as IVst3Processor)
        {
            if (restored != null)
            {
                DateTime restoreDeadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
                while (!restored.IsReady && restored.Error == null && DateTime.UtcNow < restoreDeadline)
                {
                    Thread.Sleep(50);
                }

                restore = restored.IsReady
                    ? $"{restored.PluginName} ({restored.Parameters.Count} params)"
                    : $"failed: {restored.Error}";
            }
        }

        return $"name={processor.PluginName}; vendor={processor.Vendor}; version={processor.Version}; " +
               $"parameters={processor.Parameters.Count}; latency={processor.LatencySamples} frames; " +
               $"editor={processor.HasEditor}; rms={rms:0.0000}; state={state}; restore={restore}";
    }

    public static string RunIsolated(string identifier, int timeoutSeconds = 60)
    {
        string summary;
        string? state;
        int parameterCount;
        using (var processor = new IsolatedVst3Processor(identifier, allowInstrument: true))
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (!processor.IsReady && processor.Error == null && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }

            if (!processor.IsReady)
            {
                return $"FAILED: {processor.Error ?? "timed out waiting for the isolated plugin"}";
            }

            var block = new float[480 * 2];
            double rms = 0;
            for (int pass = 0; pass < 10; pass++)
            {
                for (int frame = 0; frame < 480; frame++)
                {
                    float sample = 0.2f * MathF.Sin(
                        2f * MathF.PI * 440f * (pass * 480 + frame) / 48000f);
                    block[frame * 2] = sample;
                    block[frame * 2 + 1] = sample;
                }

                processor.Process(block, 480);
                if (pass == 9)
                {
                    for (int i = 0; i < block.Length; i++) rms += block[i] * block[i];
                    rms = Math.Sqrt(rms / block.Length);
                }
            }

            state = processor.CaptureStateBase64();
            parameterCount = processor.Parameters.Count;
            summary = $"name={processor.PluginName}; vendor={processor.Vendor}; " +
                      $"version={processor.Version}; parameters={parameterCount}; " +
                      $"latency={processor.LatencySamples} frames; editor={processor.HasEditor}; " +
                      $"rms={rms:0.0000}; state={(state?.Length ?? 0)} chars";
        }

        if (string.IsNullOrEmpty(state))
        {
            return summary + "; restored=no-state";
        }

        using (var restored = new IsolatedVst3Processor(identifier, state, allowInstrument: true))
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (!restored.IsReady && restored.Error == null && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }

            if (!restored.IsReady)
            {
                return summary + $"; restored=FAILED: {restored.Error ?? "timeout"}";
            }

            string? restoredState = restored.CaptureStateBase64();
            bool same = string.Equals(restoredState, state, StringComparison.Ordinal);
            return summary + $"; restored={(same ? "ok" : "FAILED: state mismatch")}; " +
                   $"restoredState={(restoredState?.Length ?? 0)} chars";
        }
    }

    public static string RunInstrument(
        string identifier,
        string outputPath,
        int timeoutSeconds = 90)
    {
        try
        {
            using IVst3Processor processor = Vst3ProcessorFactory.CreateInstrument(
                identifier, start: true);
            DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (!processor.IsReady && processor.Error == null && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }

            if (!processor.IsReady)
            {
                return $"FAILED: {processor.Error ?? "timed out waiting for the instrument"}";
            }

            bool reportedInstrument = processor.IsInstrument;
            processor.SetInstrumentOverride(true);
            bool overrideInstrument = processor.IsInstrument;

            string? directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            const int frames = 240;
            var block = new float[frames * 2];
            double peak = 0;
            double sum = 0;
            long measured = 0;
            processor.SetTempo(120);
            processor.SetTransportState(true);
            processor.ResetTransportPosition();

            long clockStart = System.Diagnostics.Stopwatch.GetTimestamp();
            using (var writer = new WaveFileWriter(
                       outputPath, new WaveFormat(48000, 24, 2)))
            {
                for (int current = 0; current < 2000; current++)
                {
                    Array.Clear(block);
                    if (current == 800)
                    {
                        processor.EnqueueMidi(0x90, 60, 100);
                    }
                    else if (current == 1400)
                    {
                        processor.EnqueueMidi(0x80, 60, 0);
                    }

                    processor.Process(block, frames);
                    writer.WriteSamples(block, 0, block.Length);
                    if (current < 100)
                    {
                        continue;
                    }

                    for (int i = 0; i < block.Length; i++)
                    {
                        double value = block[i];
                        peak = Math.Max(peak, Math.Abs(value));
                        sum += value * value;
                        measured++;
                    }

                    long due = clockStart + (long)((current + 1) * (double)frames /
                        AudioEngineConfig.SampleRate * System.Diagnostics.Stopwatch.Frequency);
                    while (System.Diagnostics.Stopwatch.GetTimestamp() < due)
                    {
                        Thread.Sleep(1);
                    }
                }
            }

            processor.SetTransportState(false);
            double rms = measured > 0 ? Math.Sqrt(sum / measured) : 0;
            return $"name={processor.PluginName}; vendor={processor.Vendor}; " +
                   $"instrument={reportedInstrument}; override={overrideInstrument}; " +
                   $"parameters={processor.Parameters.Count}; latency={processor.LatencySamples} frames; " +
                   $"editor={processor.HasEditor}; peak={peak:0.0000}; rms={rms:0.0000}; " +
                   $"file={outputPath}";
        }
        catch (Exception ex)
        {
            return "FAILED: " + ex.GetBaseException().Message;
        }
    }

    public static string RunOfflineInstrument(
        string identifier, string outputPath, int timeoutSeconds = 60)
    {
        try
        {
            using var processor = new IsolatedVst3Processor(identifier, allowInstrument: true);
            DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (!processor.IsReady && processor.Error == null && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }

            if (!processor.IsReady)
            {
                return $"FAILED: {processor.Error ?? "timed out waiting for the instrument"}";
            }

            string? directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            const int frames = 240;
            var block = new float[frames * 2];
            var midi = new Vst3MidiEvent[4];
            double peak = 0;
            double sum = 0;
            long measured = 0;
            processor.SetTempo(120);
            processor.SetTransportState(true);
            processor.ResetTransportPosition();
            using (var writer = new WaveFileWriter(outputPath, new WaveFormat(48000, 24, 2)))
            {
                for (int current = 0; current < 600; current++)
                {
                    Array.Clear(block);
                    int count = 0;
                    if (current == 10)
                    {
                        midi[count++] = new Vst3MidiEvent(0x90, 60, 100, 0);
                    }
                    else if (current == 110)
                    {
                        midi[count++] = new Vst3MidiEvent(0x80, 60, 0, 0);
                    }

                    if (!processor.ProcessOffline(block, frames, midi.AsSpan(0, count)))
                    {
                        return "FAILED: ProcessOffline returned false";
                    }

                    writer.WriteSamples(block, 0, block.Length);
                    if (current < 20)
                    {
                        continue;
                    }

                    for (int i = 0; i < block.Length; i++)
                    {
                        double value = block[i];
                        peak = Math.Max(peak, Math.Abs(value));
                        sum += value * value;
                        measured++;
                    }
                }
            }

            double rms = measured > 0 ? Math.Sqrt(sum / measured) : 0;
            return $"name={processor.PluginName}; instrument={processor.IsInstrument}; " +
                   $"latency={processor.LatencySamples} frames; peak={peak:0.0000}; " +
                   $"rms={rms:0.0000}; file={outputPath}";
        }
        catch (Exception ex)
        {
            return "FAILED: " + ex.GetBaseException().Message;
        }
    }


    public static string Benchmark(string identifier, int blocks = 2000, int warmup = 200,
        int timeoutSeconds = 60, int frames = 240)
    {
        blocks = Math.Clamp(blocks, 100, 20000);
        warmup = Math.Clamp(warmup, 10, 5000);
        frames = Math.Clamp(frames, 64, 1024);
        var isolated = Measure(new IsolatedVst3Processor(identifier), blocks, warmup, timeoutSeconds, frames);
        var inProcess = Measure(new Vst3Processor(identifier), blocks, warmup, timeoutSeconds, frames);
        return $"isolated: {Format(isolated)} " +
               $"misses={isolated.MissedBlocks} handoff={isolated.HandoffBlocks} " +
               $"hostRt={isolated.HostRoundTripMs:0.00}ms target={IsolatedVst3Processor.HandoffTargetMs:0}ms | " +
               $"in-process: {Format(inProcess)} | " +
               $"ipc overhead: {isolated.Mean - inProcess.Mean:0.0} us/block | " +
               $"blocks={blocks}, frames={frames}, budget={frames * 1000.0 / AudioEngineConfig.SampleRate:0.0} ms";
    }

    private static Measurement Measure(IVst3Processor processor, int blocks, int warmup,
        int timeoutSeconds, int frames = 240)
    {
        using (processor)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (!processor.IsReady && processor.Error == null && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }

            if (!processor.IsReady)
            {
                throw new InvalidOperationException(
                    $"Plugin did not become ready: {processor.Error ?? "timeout"}");
            }

            var block = new float[frames * 2];
            long periodTicks = (long)Math.Round(
                frames / (double)AudioEngineConfig.SampleRate *
                System.Diagnostics.Stopwatch.Frequency);
            long clockStart = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < warmup; i++)
            {
                FillTestBlock(block, frames, i * frames);
                processor.Process(block, frames);
                Pace(clockStart + ((i + 1) * periodTicks));
            }

            var samples = new double[blocks];
            long measureStart = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < blocks; i++)
            {
                long due = measureStart + ((i + 1) * periodTicks);
                FillTestBlock(block, frames, (warmup + i) * frames);
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                processor.Process(block, frames);
                long end = System.Diagnostics.Stopwatch.GetTimestamp();
                samples[i] = (end - start) * 1_000_000.0 /
                             System.Diagnostics.Stopwatch.Frequency;
                Pace(due);
            }

            long missedBlocks = 0;
            double hostRoundTripMs = 0;
            int handoffBlocks = 0;
            if (processor is IsolatedVst3Processor isolated)
            {
                missedBlocks = isolated.MissedBlocks;
                hostRoundTripMs = isolated.LastHostRoundTripMs;
                handoffBlocks = isolated.HandoffBlocks;
            }

            Array.Sort(samples);
            double mean = samples.Average();
            double p50 = Percentile(samples, 0.50);
            double p95 = Percentile(samples, 0.95);
            double p99 = Percentile(samples, 0.99);
            return new Measurement(
                mean, p50, p95, p99, samples[^1],
                missedBlocks, hostRoundTripMs, handoffBlocks);
        }
    }

    public static string BenchmarkHosting(string identifier, int instances = 4,
        int timeoutSeconds = 60)
    {
        instances = Math.Clamp(instances, 1, 8);
        var isolated = new List<IsolatedVst3Processor>();
        long isolatedStartupMs;
        int hostCount = 0;
        long isolatedWorkingSet = 0;
        long isolatedPrivate = 0;
        int handoffBlocks = 0;
        try
        {
            var start = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < instances; i++)
            {
                isolated.Add(new IsolatedVst3Processor(identifier));
            }

            WaitReady(isolated.Cast<IVst3Processor>().ToArray(), timeoutSeconds);
            start.Stop();
            isolatedStartupMs = start.ElapsedMilliseconds;
            Thread.Sleep(250);

            var seen = new HashSet<int>();
            foreach (var processor in isolated)
            {
                int pid = processor.HostProcessId;
                if (pid <= 0 || !seen.Add(pid))
                {
                    continue;
                }

                try
                {
                    using var host = System.Diagnostics.Process.GetProcessById(pid);
                    host.Refresh();
                    isolatedWorkingSet += host.WorkingSet64;
                    isolatedPrivate += host.PrivateMemorySize64;
                    hostCount++;
                }
                catch
                {
                }
            }

            handoffBlocks = IsolatedVst3Processor.HandoffBlocksFor(AudioEngineConfig.BlockFrames);
        }
        finally
        {
            foreach (var processor in isolated)
            {
                processor.Dispose();
            }
        }

        // Approximate a grouped/shared host: all plugins loaded in one process
        // would keep one host process baseline plus the plugin memory measured
        // here as an in-process delta. Per-process isolation pays one full
        // host baseline per plugin instance.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var current = System.Diagnostics.Process.GetCurrentProcess();
        current.Refresh();
        long beforeWorkingSet = current.WorkingSet64;
        long beforePrivate = current.PrivateMemorySize64;
        var inProcess = new List<Vst3Processor>();
        long inProcessStartupMs;
        try
        {
            var start = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < instances; i++)
            {
                inProcess.Add(new Vst3Processor(identifier));
            }

            WaitReady(inProcess.Cast<IVst3Processor>().ToArray(), timeoutSeconds);
            start.Stop();
            inProcessStartupMs = start.ElapsedMilliseconds;
            Thread.Sleep(250);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            current.Refresh();
        }
        finally
        {
            foreach (var processor in inProcess)
            {
                processor.Dispose();
            }
        }

        long inProcessWorkingSet = Math.Max(0, current.WorkingSet64 - beforeWorkingSet);
        long inProcessPrivate = Math.Max(0, current.PrivateMemorySize64 - beforePrivate);
        long hostBaselineBytes = Math.Max(0, isolatedPrivate - inProcessPrivate) / instances;
        long groupedPrivateBytes = inProcessPrivate + hostBaselineBytes;
        long isolationOverheadBytes = Math.Max(0, isolatedPrivate - groupedPrivateBytes);
        const long Mb = 1024 * 1024;
        return $"instances={instances}; target={IsolatedVst3Processor.HandoffTargetMs:0}ms; " +
               $"handoff={handoffBlocks} blocks; " +
               $"isolated: hosts={hostCount} startup={isolatedStartupMs}ms " +
               $"ws={isolatedWorkingSet / Mb}MB " +
               $"private={isolatedPrivate / Mb}MB " +
               $"perInstance={isolatedPrivate / instances / Mb}MB; " +
               $"in-process(group proxy): startup={inProcessStartupMs}ms " +
               $"wsDelta={inProcessWorkingSet / Mb}MB " +
               $"privateDelta={inProcessPrivate / Mb}MB; " +
               $"grouped-private~{groupedPrivateBytes / Mb}MB; " +
               $"isolation-overhead~{isolationOverheadBytes / Mb}MB";
    }

    private static void WaitReady(IReadOnlyList<IVst3Processor> processors, int timeoutSeconds)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (true)
        {
            bool allReady = true;
            string? error = null;
            foreach (var processor in processors)
            {
                if (!processor.IsReady)
                {
                    allReady = false;
                }

                error ??= processor.Error;
            }

            if (allReady)
            {
                return;
            }

            if (error != null)
            {
                throw new InvalidOperationException("Plugin did not become ready: " + error);
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new InvalidOperationException("Timed out waiting for plugin hosts.");
            }

            Thread.Sleep(25);
        }
    }

    private static void FillTestBlock(float[] block, int frames, int offset)
    {
        for (int frame = 0; frame < frames; frame++)
        {
            float sample = 0.2f * MathF.Sin(
                2f * MathF.PI * 440f * (offset + frame) / AudioEngineConfig.SampleRate);
            block[frame * 2] = sample;
            block[frame * 2 + 1] = sample;
        }
    }

    private static void Pace(long dueTicks)
    {
        // Busy-yield instead of Thread.Sleep(1): the default Windows timer
        // resolution can turn a 1 ms sleep into a ~15.6 ms overshoot and make
        // the benchmark starve the isolated host.
        while (System.Diagnostics.Stopwatch.GetTimestamp() < dueTicks)
        {
            Thread.Yield();
        }
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        double position = (sorted.Length - 1) * percentile;
        int lower = (int)Math.Floor(position);
        int upper = Math.Min(sorted.Length - 1, lower + 1);
        double fraction = position - lower;
        return sorted[lower] + (sorted[upper] - sorted[lower]) * fraction;
    }

    private static string Format(Measurement measurement) =>
        $"avg={measurement.Mean:0.0}us p50={measurement.P50:0.0}us " +
        $"p95={measurement.P95:0.0}us p99={measurement.P99:0.0}us max={measurement.Max:0.0}us";

    private readonly record struct Measurement(double Mean, double P50, double P95,
        double P99, double Max, long MissedBlocks = 0, double HostRoundTripMs = 0,
        int HandoffBlocks = 0);

    public static string RunEditor(string identifier, int timeoutSeconds = 60)
    {
        using var vst = new Vst3Processor(identifier, allowInstrument: true);
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!vst.IsReady && vst.Error == null && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(50);
        }

        if (!vst.IsReady)
        {
            return $"FAILED: {vst.Error ?? "timed out waiting for the plugin"}";
        }

        if (!vst.HasEditor)
        {
            return "FAILED: plugin has no editor";
        }

        bool opened = vst.OpenEditor("VST3 editor test");
        VstEditorWindowActivator.Activate(vst.PluginName);
        Thread.Sleep(250);
        bool visible = VstEditorWindowActivator.IsVisible(vst.PluginName);
        bool stillOpen = vst.IsEditorOpen;
        vst.CloseEditor();
        return $"opened={opened}; visible={visible}; wasOpen={stillOpen}; closed={!vst.IsEditorOpen}";
    }

    public static string RunRoute(string identifier, int timeoutSeconds = 60)
    {
        using var vst = new Vst3Processor(identifier);
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!vst.IsReady && vst.Error == null && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(50);
        }

        if (!vst.IsReady)
        {
            return $"FAILED: {vst.Error ?? "timed out waiting for the plugin"}";
        }

        float peak = 0;
        var graph = new AudioGraph { AutoRun = false };
        using var source = new SourceNode("VST route test", SourceKind.Application, 0);
        var modifier = new ModifierNode("VST route test");
        modifier.Add(vst);
        graph.AddSource(source);
        graph.AddModifier(modifier);
        var output = graph.AddOutputForTest((mix, length) =>
        {
            for (int i = 0; i < length; i++)
            {
                peak = Math.Max(peak, Math.Abs(mix[i]));
            }
        });
        output.PaceRealTime = true;
        graph.ConnectSourceToModifier(source, modifier);
        graph.ConnectModifierToOutput(modifier, output);
        output.Start();
        try
        {
            for (int block = 0; block < 30; block++)
            {
                var samples = new float[240 * 2];
                for (int frame = 0; frame < 240; frame++)
                {
                    float sample = 0.2f * MathF.Sin(2f * MathF.PI * 440f * (block * 240 + frame) / 48000f);
                    samples[frame * 2] = sample;
                    samples[frame * 2 + 1] = sample;
                }

                source.WriteTestSamples(samples);
                Thread.Sleep(5);
            }

            Thread.Sleep(120);
        }
        finally
        {
            output.Stop();
            graph.Dispose();
        }

        return peak > 0.01f
            ? $"route=PASS peak={peak:0.0000} latency={output.ChainLatencyMs:0.0} ms"
            : $"route=FAILED peak={peak:0.0000}";
    }
}
