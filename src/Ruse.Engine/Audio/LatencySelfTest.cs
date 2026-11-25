using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>
/// Measures the software latency the routing graph adds between a source and an
/// output. It bypasses physical hardware by using an in-memory sink, so the
/// result reflects only what Ruse itself contributes (ring buffer + pump).
/// </summary>
public static class LatencySelfTest
{
    public sealed record Result(
        double SourceToSinkMs,
        double PumpChunkMs,
        int SamplesDelivered,
        string Summary);

    public static Result Run(int iterations = 200, int chunkFrames = 240)
    {
        const int sampleRate = 48000;
        const int channels = 2;

        var source = new SourceNode("selftest", SourceKind.Application);

        int framesReceived = 0;
        int signalFrame = -1;
        float signalValue = 0f;

        var output = OutputNode.CreateForTest((mix, length) =>
        {
            int frames = length / channels;
            for (int f = 0; f < frames; f++)
            {
                // Look for a non-zero frame (the impulse we injected).
                if (mix[f * channels] != 0f && signalFrame < 0)
                {
                    signalFrame = framesReceived + f;
                    signalValue = mix[f * channels];
                }
            }

            framesReceived += frames;
        });

        // Apply a modifier in the real render path: half gain. The impulse must
        // emerge at half amplitude, proving Route.Processors runs before mixing.
        var gain = new GainProcessor();
        gain.Gain = 0.5f;
        output.Inputs.Add(new OutputNode.Route
        {
            Source = source,
            Gain = 1f,
            Processors = new IAudioProcessor[] { gain },
        });
        output.RefreshRoutes();

        // Render synchronously (no pump thread) so the result is deterministic:
        // 5 chunks of leading silence put the impulse at a known frame index.
        int leadFrames = chunkFrames * 5;
        var mix = new float[chunkFrames * channels];
        var temp = new float[chunkFrames * channels];
        var byteBuffer = new byte[mix.Length * 4];

        source.WriteTestSamples(new float[leadFrames * channels]);

        var impulse = new float[chunkFrames * channels];
        impulse[0] = 1f;
        impulse[1] = 1f;
        source.WriteTestSamples(impulse);

        int guard = 0;
        while (signalFrame < 0 && guard < iterations)
        {
            output.RenderChunk(mix, temp, byteBuffer, channels);
            guard++;
        }

        output.Dispose();
        source.Dispose();

        double chunkMs = chunkFrames * 1000.0 / sampleRate;
        int addedFrames = signalFrame - leadFrames;
        double latencyMs = signalFrame < 0 ? -1 : addedFrames * 1000.0 / sampleRate;

        string summary;
        if (signalFrame < 0)
        {
            summary = $"FAILED: impulse never reached the sink (pump chunk {chunkMs:0.0} ms).";
        }
        else if (addedFrames != 0)
        {
            summary = $"FAILED: software path added {addedFrames} frames " +
                      $"(expected 0; impulse at {leadFrames} emerged at {signalFrame}).";
        }
        else if (Math.Abs(signalValue - 0.5f) > 1e-4)
        {
            summary = $"FAILED: modifier not applied (impulse amplitude {signalValue:0.###}, want 0.5).";
        }
        else
        {
            summary = $"Software path 0.0 ms added / sample-accurate " +
                      $"(impulse at frame {leadFrames} emerged at {signalFrame}, amplitude {signalValue:0.00}) " +
                      $"| pump chunk {chunkMs:0.0} ms.";
        }

        return new Result(latencyMs, chunkMs, framesReceived, summary);
    }

    public sealed record LowLatencyTestResult(bool Passed, string Summary);

    /// <summary>
    /// Exercises the experimental 2.5 ms profile offline: a 120-frame block
    /// (2.5 ms), a 240-frame engine cushion and the elastic ring must still
    /// deliver sample-accurate, click-free routing before a real device test.
    /// </summary>
    public static LowLatencyTestResult TestLowLatencyProfile()
    {
        int oldBlock = AudioEngineConfig.BlockFrames;
        int oldCushion = AudioEngineConfig.EngineCushionFrames;
        int oldPeriods = AudioEngineConfig.OutputBufferPeriods;
        int oldManualMs = AudioEngineConfig.OutputBufferManualMs;
        bool oldElastic = AudioEngineConfig.ElasticRing;
        bool oldAggressive = OutputNode.AggressiveCushion;
        var failures = new List<string>();

        try
        {
            int block = AudioEngineConfig.FramesForMs(2.5);
            int cushion = AudioEngineConfig.CushionFramesForMs(5.0);
            AudioEngineConfig.Configure(block, cushion, 1, 0);
            AudioEngineConfig.ElasticRing = true;
            OutputNode.AggressiveCushion = true;

            if (AudioEngineConfig.BlockFrames != 120)
            {
                failures.Add($"block is {AudioEngineConfig.BlockFrames} frames, want 120 (2.5 ms)");
            }

            if (AudioEngineConfig.EngineCushionFrames != 240)
            {
                failures.Add($"cushion is {AudioEngineConfig.EngineCushionFrames} frames, want 240 (5 ms)");
            }

            if (AudioEngineConfig.OutputBufferPeriods != 1)
            {
                failures.Add($"output buffer periods is {AudioEngineConfig.OutputBufferPeriods}, want 1");
            }

            if (!AudioEngineConfig.ElasticRing)
            {
                failures.Add("elastic ring is off");
            }

            var pulse = Run(iterations: 400, chunkFrames: 120);
            if (pulse.SourceToSinkMs < 0)
            {
                failures.Add("impulse never reached the sink at a 120-frame block");
            }
            else if (Math.Abs(pulse.SourceToSinkMs) > 1e-6)
            {
                failures.Add($"software path added {pulse.SourceToSinkMs:0.###} ms at a 120-frame block");
            }

            if (Math.Abs(pulse.PumpChunkMs - 2.5) > 1e-6)
            {
                failures.Add($"pump chunk is {pulse.PumpChunkMs:0.###} ms, want 2.5");
            }

            // The shared graph renderer must also produce a full 120-frame
            // block (not silently pad to the old 240-frame default).
            {
                var graph = new AudioGraph { AutoRun = false };
                var source = new SourceNode("low-latency-selftest", SourceKind.Application);
                var output = graph.AddOutputForTest(static (_, _) => { });
                output.UseGraphEngine = true;
                graph.AddSource(source);
                graph.Connect(source, output);

                var engineBlock = new float[120 * 2];
                Array.Fill(engineBlock, 0.5f);
                for (int i = 0; i < 4; i++)
                {
                    source.WriteTestSamples(engineBlock);
                    graph.RenderEngineOnceForTest();
                }

                output.ClearEngineAudio();
                source.WriteTestSamples(engineBlock);
                graph.RenderEngineOnceForTest();
                float level = output.DrainEngineLevelForTest(120);
                graph.Dispose();

                if (level < 0.4f)
                {
                    failures.Add($"graph engine did not deliver a full 120-frame block (level {level:0.###})");
                }
            }

            // A 96 kHz source must still land on the 48 kHz grid when it is
            // resampled in 2.5 ms chunks.
            var converter = new FormatConverter(2, 96000);
            var converted = new List<float>();
            for (int b = 0; b < 40; b++)
            {
                var chunk = new float[240 * 2];
                for (int f = 0; f < 240; f++)
                {
                    int global = b * 240 + f;
                    float sample = MathF.Sin(2f * MathF.PI * 1000f * global / 96000f);
                    chunk[f * 2] = sample;
                    chunk[f * 2 + 1] = sample;
                }

                converter.Convert(chunk, converted);
            }

            int convertedFrames = converted.Count / 2;
            int expectedFrames = 40 * 120;
            if (Math.Abs(convertedFrames - expectedFrames) > 16)
            {
                failures.Add($"2.5 ms SRC produced {convertedFrames} frames, want ~{expectedFrames}");
            }

            for (int i = 0; i < converted.Count; i++)
            {
                if (!float.IsFinite(converted[i]) || MathF.Abs(converted[i]) > 1.01f)
                {
                    failures.Add("2.5 ms SRC produced a non-finite or clipped sample");
                    break;
                }
            }

            if (failures.Count == 0)
            {
                return new LowLatencyTestResult(true,
                    $"Low-latency profile: 120-frame block (2.5 ms), 240-frame cushion, " +
                    $"1 output period, elastic ring, sample-accurate impulse, " +
                    $"96k->48k SRC across {convertedFrames} frames.");
            }
        }
        finally
        {
            AudioEngineConfig.Configure(oldBlock, oldCushion, oldPeriods, oldManualMs);
            AudioEngineConfig.ElasticRing = oldElastic;
            OutputNode.AggressiveCushion = oldAggressive;
        }

        return new LowLatencyTestResult(false,
            "Low-latency profile FAILED: " + string.Join("; ", failures));
    }

    public sealed record ConverterTestResult(bool Passed, string Summary);

    /// <summary>
    /// Verifies FormatConverter: monoâ†’stereo duplication, sample-rate length
    /// (44100â†’48000) and continuity of a sine wave across block boundaries.
    /// </summary>
    public static ConverterTestResult TestConverter()
    {
        var failures = new List<string>();

        // --- mono 48k â†’ stereo 48k: each mono frame duplicated to L/R ---
        {
            var conv = new FormatConverter(1, 48000);
            var input = new float[] { 0.1f, 0.2f, 0.3f, 0.4f };
            var output = new List<float>();
            int frames = conv.Convert(input, output);

            if (frames != 4 || output.Count != 8)
            {
                failures.Add($"mono48: expected 4 frames/8 samples, got {frames}/{output.Count}");
            }
            else if (output[0] != 0.1f || output[1] != 0.1f || output[6] != 0.4f || output[7] != 0.4f)
            {
                failures.Add("mono48: duplication incorrect");
            }
        }

        // --- stereo 44.1k â†’ 48k: output length â‰ˆ input * 48000/44100 ---
        {
            var conv = new FormatConverter(2, 44100);
            int srcFrames = 4410; // 0.1s
            var input = new float[srcFrames * 2];
            // 1 kHz sine at 44.1 kHz
            for (int f = 0; f < srcFrames; f++)
            {
                float s = MathF.Sin(2 * MathF.PI * 1000 * f / 44100f);
                input[f * 2] = s;
                input[f * 2 + 1] = s;
            }

            var output = new List<float>();
            int outFrames = conv.Convert(input, output);
            int expected = (int)(srcFrames * (48000.0 / 44100.0));
            double error = Math.Abs(outFrames - expected) / (double)expected;
            if (error > 0.02)
            {
                failures.Add($"stereo44.1: expected ~{expected} frames, got {outFrames}");
            }

            // Dominant frequency should still be ~1 kHz (measure zero crossings).
            int crossings = 0;
            for (int f = 1; f < outFrames; f++)
            {
                float prev = output[(f - 1) * 2];
                float cur = output[f * 2];
                if ((prev < 0 && cur >= 0) || (prev >= 0 && cur < 0))
                {
                    crossings++;
                }
            }

            double measuredHz = crossings / 2.0 / (outFrames / 48000.0);
            if (Math.Abs(measuredHz - 1000) > 60)
            {
                failures.Add($"stereo44.1: pitch wrong, measured {measuredHz:0} Hz (want ~1000)");
            }
        }

        // --- 5.1 (6ch) â†’ stereo: first two channels kept ---
        {
            var conv = new FormatConverter(6, 48000);
            var input = new float[6];
            input[0] = 0.5f;  // L
            input[1] = -0.5f; // R
            input[2] = 0.5f;  // C
            input[3] = 0.25f; // LFE
            input[4] = 0.25f; // BL
            input[5] = -0.25f; // BR
            var output = new List<float>();
            conv.Convert(input, output);
            float expectedLeft = 0.5f + 0.5f * 0.70710678f + 0.25f * 0.70710678f;
            float expectedRight = -0.5f + 0.5f * 0.70710678f - 0.25f * 0.70710678f;
            if (output.Count != 2 ||
                Math.Abs(output[0] - expectedLeft) > 1e-4f ||
                Math.Abs(output[1] - expectedRight) > 1e-4f)
            {
                failures.Add("5.1->stereo: downmix incorrect");
            }
        }

        // --- quad (4ch) -> stereo: rear channels only, no center duplication ---
        {
            var conv = new FormatConverter(4, 48000);
            var input = new float[] { 0.5f, -0.5f, 0.25f, -0.25f };
            var output = new List<float>();
            conv.Convert(input, output);
            float expectedLeft = 0.5f + 0.25f * 0.70710678f;
            float expectedRight = -0.5f - 0.25f * 0.70710678f;
            if (output.Count != 2 ||
                Math.Abs(output[0] - expectedLeft) > 1e-4f ||
                Math.Abs(output[1] - expectedRight) > 1e-4f)
            {
                failures.Add("quad->stereo: downmix incorrect");
            }
        }

        // --- stereo 96k â†’ 48k: half the frames, same pitch ---
        {
            var conv = new FormatConverter(2, 96000);
            int srcFrames = 9600; // 0.1s
            var input = new float[srcFrames * 2];
            for (int f = 0; f < srcFrames; f++)
            {
                float s = MathF.Sin(2 * MathF.PI * 1000 * f / 96000f);
                input[f * 2] = s;
                input[f * 2 + 1] = s;
            }

            var output = new List<float>();
            int outFrames = conv.Convert(input, output);
            int expected = srcFrames / 2;
            double error = Math.Abs(outFrames - expected) / (double)expected;
            if (error > 0.02)
            {
                failures.Add($"stereo96: expected ~{expected} frames, got {outFrames}");
            }

            int crossings = 0;
            for (int f = 1; f < outFrames; f++)
            {
                float prev = output[(f - 1) * 2];
                float cur = output[f * 2];
                if ((prev < 0 && cur >= 0) || (prev >= 0 && cur < 0))
                {
                    crossings++;
                }
            }

            double measuredHz = crossings / 2.0 / (outFrames / 48000.0);
            if (Math.Abs(measuredHz - 1000) > 60)
            {
                failures.Add($"stereo96: pitch wrong, measured {measuredHz:0} Hz (want ~1000)");
            }
        }

        // --- 96k -> 48k across block boundaries ---
        {
            var conv = new FormatConverter(2, 96000);
            var output = new List<float>();
            const int blockFrames = 2400;
            const int blocks = 8;
            for (int b = 0; b < blocks; b++)
            {
                var block = new float[blockFrames * 2];
                for (int f = 0; f < blockFrames; f++)
                {
                    int global = b * blockFrames + f;
                    float s = MathF.Sin(2 * MathF.PI * 1000 * global / 96000f);
                    block[f * 2] = s;
                    block[f * 2 + 1] = s;
                }

                conv.Convert(block, output);
            }

            float maxError = 0;
            int outFrames = output.Count / 2;
            for (int f = 64; f < outFrames - 64; f++)
            {
                float expected = MathF.Sin(2 * MathF.PI * 1000 * f / 48000f);
                maxError = Math.Max(maxError, MathF.Abs(output[f * 2] - expected));
            }

            if (maxError > 0.02f)
            {
                failures.Add($"stereo96 blocks: boundary/phase error {maxError:0.0000}");
            }
        }

        // --- continuity across block boundaries (no clicks at 1000 Hz) ---
        {
            var conv = new FormatConverter(2, 44100);
            var output = new List<float>();
            int totalSrcFrames = 44100; // 1 second
            const int blockFrames = 441; // 10 blocks
            for (int b = 0; b < totalSrcFrames / blockFrames; b++)
            {
                var block = new float[blockFrames * 2];
                for (int f = 0; f < blockFrames; f++)
                {
                    int global = b * blockFrames + f;
                    float s = MathF.Sin(2 * MathF.PI * 1000 * global / 44100f);
                    block[f * 2] = s;
                    block[f * 2 + 1] = s;
                }

                conv.Convert(block, output);
            }

            // Largest sample-to-sample jump should be small for a 1 kHz sine.
            float maxJump = 0;
            for (int f = 1; f < output.Count / 2; f++)
            {
                float jump = Math.Abs(output[f * 2] - output[(f - 1) * 2]);
                if (jump > maxJump)
                {
                    maxJump = jump;
                }
            }

            // At 1 kHz/48 kHz, per-sample delta of a sine is ~0.13 max.
            if (maxJump > 0.25f)
            {
                failures.Add($"continuity: discontinuity across boundary, max jump {maxJump:0.000}");
            }
        }

        // --- clock drift correction: +1 ms/s must produce fewer output frames,
        //     -1 ms/s more, and the difference must track the requested ppm ---
        {
            static int ConvertAtDrift(double ppm)
            {
                var conv = new FormatConverter(2, 48000);
                conv.SetDriftPpm(ppm);
                var output = new List<float>();
                const int blockFrames = 1000;
                for (int b = 0; b < 48; b++)
                {
                    var block = new float[blockFrames * 2];
                    for (int f = 0; f < blockFrames; f++)
                    {
                        int global = b * blockFrames + f;
                        float sample = MathF.Sin(2f * MathF.PI * 1000f * global / 48000f);
                        block[f * 2] = sample;
                        block[f * 2 + 1] = sample;
                    }

                    conv.Convert(block, output);
                }

                for (int i = 0; i < output.Count; i++)
                {
                    if (!float.IsFinite(output[i]))
                    {
                        return -1;
                    }
                }

                return output.Count / 2;
            }

            int fastSource = ConvertAtDrift(1000);  // source clock fast
            int slowSource = ConvertAtDrift(-1000); // source clock slow
            const int expectedFast = 47952; // 48000 / 1.001
            const int expectedSlow = 48048; // 48000 / 0.999
            if (fastSource < 0 || slowSource < 0)
            {
                failures.Add("drift: converter produced a non-finite sample");
            }
            else
            {
                if (Math.Abs(fastSource - expectedFast) > 64)
                {
                    failures.Add($"drift +1000 ppm produced {fastSource} frames, want ~{expectedFast}");
                }

                if (Math.Abs(slowSource - expectedSlow) > 64)
                {
                    failures.Add($"drift -1000 ppm produced {slowSource} frames, want ~{expectedSlow}");
                }

                if (slowSource - fastSource < 80)
                {
                    failures.Add($"drift correction direction/amount wrong (+{fastSource}, -{slowSource})");
                }
            }
        }

        bool passed = failures.Count == 0;
        string summary = passed
            ? "FormatConverter: all checks passed (monoâ†’stereo, 44.1/96â†’48 kHz, 5.1â†’stereo, block continuity, Â±1000 ppm drift)."
            : "FormatConverter FAILED: " + string.Join("; ", failures);
        return new ConverterTestResult(passed, summary);
    }

    public sealed record ModifierTestResult(bool Passed, string Summary);

    /// <summary>
    /// Verifies the modifier pipeline end-to-end at the graph level: a source
    /// routed through one or more modifiers must expose those processors, in
    /// signal order, on the output's route — and removing a modifier must
    /// clear them. Pure data-flow; no devices or threads involved.
    /// </summary>
    public static ModifierTestResult TestModifier()
    {
        var failures = new List<string>();
        var graph = new AudioGraph
        {
            // Keep the test purely data-flow: no capture/render threads.
            AutoRun = false,
        };

        var source = new SourceNode("mod-src", SourceKind.Application);
        graph.AddSource(source);

        var output = graph.AddOutputForTest((_, _) => { });

        var gainA = new GainProcessor();
        gainA.Gain = 0.5f;
        var modA = new ModifierNode("A");
        modA.Add(gainA);

        var gainB = new GainProcessor();
        gainB.Gain = 2.0f;
        var modB = new ModifierNode("B");
        modB.Add(gainB);

        graph.AddModifier(modA);
        graph.AddModifier(modB);

        // source â†’ A â†’ B â†’ output, and also A â†’ output directly, so removing B
        // should leave A's effect in place rather than clearing the chain.
        graph.ConnectSourceToModifier(source, modA);
        graph.ConnectModifierToModifier(modA, modB);
        graph.ConnectModifierToOutput(modB, output);
        graph.ConnectModifierToOutput(modA, output);

        if (output.Inputs.Count != 1)
        {
            failures.Add($"expected 1 route on output, got {output.Inputs.Count}");
        }

        var route = output.Inputs.FirstOrDefault();
        if (route == null)
        {
            failures.Add("output has no route");
        }
        else
        {
            if (route.Processors.Length != 2)
            {
                failures.Add($"expected 2 processors in chain, got {route.Processors.Length}");
            }
            else if (route.Processors[0].TypeId != GainProcessor.Id || route.Processors[1].TypeId != GainProcessor.Id)
            {
                failures.Add("chain order is not A then B");
            }
            else if (ReferenceEquals(route.Processors[0], gainA) || ReferenceEquals(route.Processors[1], gainB))
            {
                failures.Add("route reuses the modifier's processor instance instead of a private one");
            }

            // The chain must actually scale the signal: 0.5 * 2.0 = 1.0 (unity).
            var block = new[] { 1f, -1f, 0.25f, -0.25f };
            foreach (var processor in route.Processors)
            {
                processor.Process(block, block.Length / 2);
            }

            if (Math.Abs(block[0] - 1f) > 1e-5 || Math.Abs(block[1] + 1f) > 1e-5)
            {
                failures.Add($"chain math wrong: got {block[0]:0.###}, {block[1]:0.###} (want 1, -1)");
            }

            // Editing the modifier's parameters must reach the route's own
            // instances: 0.25 * 2.0 = 0.5 through the real render path.
            gainA.Gain = 0.25f;
            var mirrored = new[] { 1f, 1f };
            route.Process(mirrored, 1, 2);
            if (Math.Abs(mirrored[0] - 0.5f) > 1e-5)
            {
                failures.Add($"parameter edit did not mirror to the route (got {mirrored[0]:0.###}, want 0.5)");
            }
        }

        // Removing the downstream modifier must drop it while keeping A's effect.
        graph.RemoveModifier(modB);
        if (output.Inputs.Count == 0)
        {
            failures.Add("output lost its route after removing B");
        }
        else if (output.Inputs[0].Processors.Length != 1 ||
                 output.Inputs[0].Processors[0].TypeId != GainProcessor.Id)
        {
            failures.Add($"expected [A] after removing B, got {output.Inputs[0].Processors.Length} processor(s)");
        }

        graph.Dispose();

        bool passed = failures.Count == 0;
        string summary = passed
            ? "Modifier pipeline: sourceâ†’Aâ†’Bâ†’output chained 2 processors in order, gain math correct, removing B left A intact."
            : "Modifier pipeline FAILED: " + string.Join("; ", failures);
        return new ModifierTestResult(passed, summary);
    }

    /// <summary>
    /// Test-only effect that genuinely delays by <see cref="DelayFrames"/> and
    /// reports it as latency, standing in for a look-ahead effect.
    /// </summary>
    private sealed class TestDelayProcessor : IAudioProcessor
    {
        private readonly float[] _buffer;
        private int _write;

        public TestDelayProcessor(int delayFrames)
        {
            DelayFrames = delayFrames;
            _buffer = new float[Math.Max(1, delayFrames * 2)];
        }

        public int DelayFrames { get; }
        public string TypeId => "test-delay";
        public string DisplayName => "Test delay";
        public int LatencySamples => DelayFrames;

        public void Process(Span<float> samples, int frames)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                float delayed = _buffer[_write];
                _buffer[_write] = samples[i];
                samples[i] = delayed;
                _write++;
                if (_write >= _buffer.Length)
                {
                    _write = 0;
                }
            }
        }

        public void Reset()
        {
            Array.Clear(_buffer, 0, _buffer.Length);
            _write = 0;
        }
    }

    public sealed record AlignmentTestResult(bool Passed, string Summary);

    /// <summary>
    /// Verifies route alignment: each route gets its own effect instances, and a
    /// route with an inherently delayed effect pulls the other routes onto the
    /// same time base so parallel audio sums in phase instead of blurring.
    /// </summary>
    public static AlignmentTestResult TestLatencyAlignment()
    {
        const int channels = 2;
        const int chunkFrames = 240;
        const int delayFrames = 240; // 5 ms of look-ahead
        const int leadFrames = chunkFrames * 2;

        var failures = new List<string>();
        var graph = new AudioGraph { AutoRun = false };

        var delayedSource = new SourceNode("delayed", SourceKind.Application);
        var cleanSource = new SourceNode("clean", SourceKind.Application);
        var gainSourceA = new SourceNode("gain-a", SourceKind.Application);
        var gainSourceB = new SourceNode("gain-b", SourceKind.Application);
        graph.AddSource(delayedSource);
        graph.AddSource(cleanSource);
        graph.AddSource(gainSourceA);
        graph.AddSource(gainSourceB);

        int signalFrame = -1;
        float signalValue = 0f;
        int framesReceived = 0;
        double peak = 0;
        var output = graph.AddOutputForTest((mix, length) =>
        {
            int frames = length / channels;
            for (int f = 0; f < frames; f++)
            {
                if (Math.Abs(mix[f * channels]) > peak)
                {
                    peak = Math.Abs(mix[f * channels]);
                }

                if (mix[f * channels] != 0f && signalFrame < 0)
                {
                    signalFrame = framesReceived + f;
                    signalValue = mix[f * channels];
                }
            }

            framesReceived += frames;
        });

        // A route whose effect genuinely delays by `delayFrames`.
        var delayModifier = new ModifierNode("Delay");
        delayModifier.Add(new TestDelayProcessor(delayFrames));
        graph.AddModifier(delayModifier);
        graph.ConnectSourceToModifier(delayedSource, delayModifier);
        graph.ConnectModifierToOutput(delayModifier, output);
        graph.Connect(cleanSource, output);

        // A modifier shared by two sources: each route must get its own instance.
        var gain = new GainProcessor();
        gain.Gain = 0.5f;
        var gainModifier = new ModifierNode("Shared gain");
        gainModifier.Add(gain);
        graph.AddModifier(gainModifier);
        graph.ConnectSourceToModifier(gainSourceA, gainModifier);
        graph.ConnectSourceToModifier(gainSourceB, gainModifier);
        graph.ConnectModifierToOutput(gainModifier, output);

        var delayedRoute = output.Inputs.FirstOrDefault(r => r.Source == delayedSource);
        var cleanRoute = output.Inputs.FirstOrDefault(r => r.Source == cleanSource);
        var gainRouteA = output.Inputs.FirstOrDefault(r => r.Source == gainSourceA);
        var gainRouteB = output.Inputs.FirstOrDefault(r => r.Source == gainSourceB);

        if (delayedRoute == null || cleanRoute == null || gainRouteA == null || gainRouteB == null)
        {
            failures.Add("expected 4 routes, missing one");
        }
        else
        {
            if (delayedRoute.InherentLatencyFrames != delayFrames || delayedRoute.CompensationFrames != 0)
            {
                failures.Add($"delayed route: inherent {delayedRoute.InherentLatencyFrames}, " +
                             $"compensation {delayedRoute.CompensationFrames} (want {delayFrames}/0)");
            }

            if (cleanRoute.InherentLatencyFrames != 0 || cleanRoute.CompensationFrames != delayFrames)
            {
                failures.Add($"clean route: inherent {cleanRoute.InherentLatencyFrames}, " +
                             $"compensation {cleanRoute.CompensationFrames} (want 0/{delayFrames})");
            }

            if (gainRouteA.Processors.Length != 1 || gainRouteB.Processors.Length != 1)
            {
                failures.Add("shared modifier did not produce one processor per route");
            }
            else if (ReferenceEquals(gainRouteA.Processors[0], gainRouteB.Processors[0]) ||
                     ReferenceEquals(gainRouteA.Processors[0], gain))
            {
                failures.Add("routes fed by one modifier share a processor instance");
            }
            else if (gainRouteA.Processors[0] is IParameterizedProcessor parameters &&
                     Math.Abs(parameters.Parameters.First(p => p.Name == "Gain").Get() - 0.5f) > 1e-5)
            {
                failures.Add("per-route instance did not inherit the modifier's parameters");
            }
        }

        // Render: both impulses must land on the same frame once aligned.
        var mix = new float[chunkFrames * channels];
        var temp = new float[chunkFrames * channels];
        var byteBuffer = new byte[mix.Length * 4];

        var silence = new float[leadFrames * channels];
        delayedSource.WriteTestSamples(silence);
        cleanSource.WriteTestSamples(silence);

        var impulse = new float[chunkFrames * channels];
        impulse[0] = 0.4f;
        impulse[1] = 0.4f;
        delayedSource.WriteTestSamples(impulse);
        cleanSource.WriteTestSamples(impulse);

        int expectedFrame = leadFrames + delayFrames;
        int guard = 0;
        while (signalFrame < 0 && guard < 60)
        {
            output.RenderChunk(mix, temp, byteBuffer, channels);
            guard++;
        }

        if (signalFrame < 0)
        {
            failures.Add($"aligned impulse never reached the sink " +
                         $"(rendered {framesReceived} frames, peak {peak:0.####})");
        }
        else if (signalFrame != expectedFrame)
        {
            failures.Add($"aligned impulse at frame {signalFrame}, want {expectedFrame} " +
                         "(routes were not time-aligned)");
        }
        else if (Math.Abs(signalValue - 0.8f) > 1e-3)
        {
            failures.Add($"aligned impulse amplitude {signalValue:0.###}, want 0.8 (both routes in phase)");
        }

        graph.Dispose();

        bool passed = failures.Count == 0;
        string summary = passed
            ? $"Route alignment: 240-frame look-ahead route pulled a clean route onto the same frame " +
              $"(both impulses coincided at frame {expectedFrame}, amplitude 0.80); shares no effect instances."
            : "Route alignment FAILED: " + string.Join("; ", failures);
        return new AlignmentTestResult(passed, summary);
    }

    public sealed record PresetTestResult(bool Passed, string Summary);

    /// <summary>
    /// Round-trips a preset through JSON and then rebuilds its modifier chain
    /// in the same order <c>ApplyPreset</c> does. This covers the part of
    /// persistence that is easy to break silently: link indices, effect order
    /// and parameter values.
    /// </summary>
    public static PresetTestResult TestPresetRoundTrip()
    {
        var failures = new List<string>();

        var preset = new Preset { Name = "round-trip" };
        preset.Sources.Add(new PresetSource
        {
            Title = "Mic",
            Kind = "Device",
            DeviceId = "dev-1",
            OutputId = "out-1",
            Color = "#FF8800",
            Solo = true,
            X = 12,
            Y = 34,
            Volume = 0.8f,
            Muted = true,
        });
        preset.Outputs.Add(new PresetOutput
        {
            DeviceId = "out-1",
            Title = "Virtual Mic",
            IsVirtual = true,
            MicHint = "Voicemeeter Out B1",
            Color = "#22AA66",
            Solo = true,
            X = 520,
            Y = 60,
            Volume = 0.9f,
        });
        preset.Outputs.Add(new PresetOutput
        {
            DeviceId = "file:take-1",
            Title = "take.flac",
            IsFile = true,
            FilePath = @"C:\Music\take.flac",
            FileFormat = "Flac",
            X = 700,
            Y = 80,
        });

        preset.Modifiers.Add(new PresetModifier
        {
            Title = "Gain",
            Color = "#3366CC",
            X = 200,
            Y = 120,
            Processors =
            {
                new PresetProcessor
                {
                    TypeId = GainProcessor.Id,
                    Parameters = { ["Gain"] = 0.5f },
                },
            },
        });
        preset.Modifiers.Add(new PresetModifier
        {
            Title = "High-pass",
            X = 340,
            Y = 120,
            Vst3MidiChannel = 5,
            Vst3TransportEnabled = false,
            Processors =
            {
                new PresetProcessor
                {
                    TypeId = HighPassProcessor.Id,
                    Parameters = { ["Cutoff"] = 120f },
                },
            },
        });
        preset.Modifiers.Add(new PresetModifier
        {
            Title = "Unknown",
            X = 400,
            Y = 200,
            Processors = { new PresetProcessor { TypeId = "bogus-effect" } },
        });

        preset.SourceModifiers.Add(new PresetSourceModifierLink { SourceIndex = 0, ModifierIndex = 0 });
        preset.Sidechains.Add(new PresetSidechainLink
        {
            SourceIndex = 0,
            ModifierIndex = 0,
            Gain = 0.5f,
            Inverted = true,
            Enabled = false,
        });
        preset.Sidechains.Add(new PresetSidechainLink { SourceModifierIndex = 2, ModifierIndex = 1 });
        preset.MidiBindings.Add(new PresetMidiBinding { ModifierIndex = 0, ProcessorIndex = 0, ParameterIndex = 0, Channel = 0, Kind = "cc", Number = 7, Min = 0, Max = 1 });
        preset.ModifierLinks.Add(new PresetModifierLink { FromModifierIndex = 0, ToModifierIndex = 1 });
        preset.ModifierOutputs.Add(new PresetModifierOutputLink { ModifierIndex = 1, OutputIndex = 0 });

        string json = preset.ToJson();
        Preset back;
        try
        {
            back = Preset.FromJson(json);
        }
        catch (Exception ex)
        {
            return new PresetTestResult(false, $"Preset round-trip FAILED: FromJson threw {ex.Message}");
        }

        if (back.Name != "round-trip" ||
            back.Sources.Count != 1 ||
            back.Outputs.Count != 2 ||
            back.Modifiers.Count != 3 ||
            back.SourceModifiers.Count != 1 ||
            back.Sidechains.Count != 2 ||
            back.MidiBindings.Count != 1 ||
            back.ModifierLinks.Count != 1 ||
            back.ModifierOutputs.Count != 1)
        {
            failures.Add("JSON lost sources/outputs/modifiers/links");
        }
        else
        {
            if (back.Sources[0].Kind != "Device" || back.Sources[0].DeviceId != "dev-1" ||
                Math.Abs(back.Sources[0].Volume - 0.8f) > 1e-6 || !back.Sources[0].Muted ||
                back.Sources[0].OutputId != "out-1" || back.Sources[0].Color != "#FF8800" ||
                !back.Sources[0].Solo)
            {
                failures.Add("source fields changed across save/load");
            }

            if (back.Outputs[0].MicHint != "Voicemeeter Out B1" || !back.Outputs[0].IsVirtual ||
                back.Outputs[0].Color != "#22AA66" || !back.Outputs[0].Solo)
            {
                failures.Add("output fields changed across save/load");
            }

            if (back.Modifiers[0].Color != "#3366CC" ||
                back.Modifiers[1].Vst3MidiChannel != 5 ||
                back.Modifiers[1].Vst3TransportEnabled)
            {
                failures.Add("modifier MIDI fields changed across save/load");
            }

            if (back.Sidechains[0].SourceIndex != 0 ||
                Math.Abs(back.Sidechains[0].Gain - 0.5f) > 1e-6 ||
                !back.Sidechains[0].Inverted ||
                back.Sidechains[0].Enabled ||
                back.Sidechains[1].SourceModifierIndex != 2 ||
                back.Sidechains[1].ModifierIndex != 1)
            {
                failures.Add("modifier sidechain key changed across save/load");
            }

            if (!back.Outputs[1].IsFile ||
                back.Outputs[1].FilePath != @"C:\Music\take.flac" ||
                back.Outputs[1].FileFormat != "Flac")
            {
                failures.Add("file recorder fields changed across save/load");
            }

            if (back.Modifiers[1].Processors.Count != 1 ||
                back.Modifiers[1].Processors[0].TypeId != HighPassProcessor.Id ||
                !back.Modifiers[1].Processors[0].Parameters.TryGetValue("Cutoff", out float cutoff) ||
                Math.Abs(cutoff - 120f) > 1e-6)
            {
                failures.Add("processor type or parameter changed across save/load");
            }
        }

        if (back.ToJson() != json)
        {
            failures.Add("JSON is not stable across a save/load cycle");
        }

        // Replay the apply order used by ApplyPreset: nodes first, then links.
        var graph = new AudioGraph { AutoRun = false };
        var source = new SourceNode("Mic", SourceKind.Device, null, "dev-1");
        graph.AddSource(source);
        var output = graph.AddOutputForTest((_, _) => { });

        var modifiers = new ModifierNode?[back.Modifiers.Count];
        for (int i = 0; i < back.Modifiers.Count; i++)
        {
            var saved = back.Modifiers[i];
            var modifier = new ModifierNode(saved.Title);
            foreach (var entry in saved.Processors)
            {
                var processor = PresetSerializer.CreateProcessor(entry);
                if (processor != null)
                {
                    modifier.Add(processor);
                }
            }

            if (modifier.Count == 0)
            {
                var fallback = AudioProcessorCatalog.Create(GainProcessor.Id);
                if (fallback != null)
                {
                    modifier.Add(fallback);
                }
            }

            graph.AddModifier(modifier);
            modifiers[i] = modifier;
        }

        foreach (var link in back.SourceModifiers)
        {
            if (TryIndex(modifiers, link.ModifierIndex, out var modifier))
            {
                graph.ConnectSourceToModifier(source, modifier);
            }
            else
            {
                failures.Add("sourceâ†’modifier link index out of range");
            }
        }

        foreach (var link in back.ModifierLinks)
        {
            if (TryIndex(modifiers, link.FromModifierIndex, out var from) &&
                TryIndex(modifiers, link.ToModifierIndex, out var to))
            {
                graph.ConnectModifierToModifier(from, to);
            }
            else
            {
                failures.Add("modifierâ†’modifier link index out of range");
            }
        }

        foreach (var link in back.ModifierOutputs)
        {
            if (TryIndex(modifiers, link.ModifierIndex, out var modifier))
            {
                graph.ConnectModifierToOutput(modifier, output);
            }
            else
            {
                failures.Add("modifierâ†’output link index out of range");
            }
        }

        if (output.Inputs.Count != 1)
        {
            failures.Add($"expected 1 route after replay, got {output.Inputs.Count}");
        }
        else
        {
            var route = output.Inputs[0];
            if (route.Processors.Length != 2 ||
                route.Processors[0].TypeId != GainProcessor.Id ||
                route.Processors[1].TypeId != HighPassProcessor.Id)
            {
                failures.Add($"replayed chain is not [Gain, High-pass] (got {route.Processors.Length} effect(s))");
            }
            else
            {
                float gainValue = ((IParameterizedProcessor)route.Processors[0]).Parameters
                    .Single(p => p.Name == "Gain").Get();
                float cutoffValue = ((IParameterizedProcessor)route.Processors[1]).Parameters
                    .Single(p => p.Name == "Cutoff").Get();

                if (Math.Abs(gainValue - 0.5f) > 1e-6)
                {
                    failures.Add($"replayed gain is {gainValue:0.##}, want 0.5");
                }

                if (Math.Abs(cutoffValue - 120f) > 1e-6)
                {
                    failures.Add($"replayed cutoff is {cutoffValue:0.##}, want 120");
                }
            }
        }

        if (PresetSerializer.CreateProcessor(new PresetProcessor { TypeId = "bogus-effect" }) != null)
        {
            failures.Add("unknown processor type should not resolve");
        }

        if (TrustedPath.IsLocalFile(@"\\server\share\take.wav") ||
            TrustedPath.IsLocalFile(@"//server/share/take.wav") ||
            TrustedPath.IsLocalFile(@"\\.\C:\take.wav") ||
            TrustedPath.IsLocalFile(@"relative\take.wav") ||
            !TrustedPath.IsLocalFile(@"C:\Music\take.flac"))
        {
            failures.Add("trusted path guard accepted an unsafe path");
        }

        var guardedSource = new SourceNode("guarded", SourceKind.File,
            filePath: @"\\server\share\take.wav");
        if (guardedSource.HasFile || guardedSource.FileDurationSeconds != 0)
        {
            failures.Add("an untrusted source path was opened");
        }

        var malformed = new Preset
        {
            Sources = null!,
            Outputs = null!,
            Modifiers = null!,
            Frames = null!,
            Routes = null!,
            SourceModifiers = null!,
            Sidechains = null!,
            BargeKeys = null!,
            MidiBindings = null!,
            ModifierOutputs = null!,
            ModifierLinks = null!,
            MixerInputs = null!,
        };
        var malformedResult = PresetValidator.Validate(malformed);
        if (!malformedResult.Ok ||
            malformedResult.Preset.Sources == null ||
            malformedResult.Preset.Outputs == null ||
            malformedResult.Preset.Modifiers == null ||
            malformedResult.Preset.Frames == null ||
            malformedResult.Preset.Routes == null ||
            malformedResult.Preset.MidiBindings == null)
        {
            failures.Add("null preset collections were not repaired");
        }

        var invalid = new Preset();
        invalid.Sources.Add(new PresetSource { Id = "dup", Kind = "Bogus", Title = "" });
        invalid.Sources.Add(new PresetSource
        {
            Id = "dup",
            Kind = "File",
            FilePath = @"\\server\share\take.wav",
        });
        invalid.Modifiers.Add(new PresetModifier
        {
            Processors =
            {
                null!,
                new PresetProcessor { TypeId = "bogus-effect" },
                new PresetProcessor { TypeId = GainProcessor.Id },
            },
        });
        invalid.Routes.Add(new PresetRoute { SourceIndex = 99, OutputIndex = 0 });
        invalid.SourceModifiers.Add(new PresetSourceModifierLink { SourceIndex = 0, ModifierIndex = 99 });
        invalid.MidiBindings.Add(new PresetMidiBinding { ModifierIndex = 0, ProcessorIndex = 9 });
        var repaired = PresetValidator.Validate(invalid);
        if (!repaired.Ok ||
            repaired.Preset.Sources.Count != 2 ||
            string.Equals(repaired.Preset.Sources[0].Id, repaired.Preset.Sources[1].Id, StringComparison.Ordinal) ||
            repaired.Preset.Sources[0].Kind != "Application" ||
            repaired.Preset.Sources[0].Title.Length == 0 ||
            repaired.Preset.Sources[1].FilePath != null ||
            repaired.Preset.Modifiers[0].Processors.Count != 1 ||
            repaired.Preset.Routes.Count != 0 ||
            repaired.Preset.SourceModifiers.Count != 0 ||
            repaired.Preset.MidiBindings.Count != 0)
        {
            failures.Add("malformed preset values were not repaired");
        }

        string atomicDirectory = Path.Combine(Path.GetTempPath(), "ruse-atomic-" + Guid.NewGuid().ToString("N"));
        string atomicPath = Path.Combine(atomicDirectory, "state.json");
        try
        {
            bool firstWrite = AtomicFile.TryWriteAllText(atomicPath, "one", out _);
            bool secondWrite = AtomicFile.TryWriteAllText(atomicPath, "two", out _);
            if (!firstWrite || !secondWrite ||
                File.ReadAllText(atomicPath) != "two" ||
                !File.Exists(atomicPath + ".bak") ||
                File.ReadAllText(atomicPath + ".bak") != "one" ||
                File.Exists(atomicPath + ".tmp"))
            {
                failures.Add("atomic persistence did not replace safely");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(atomicDirectory, true);
            }
            catch
            {
            }
        }

        graph.Dispose();

        bool passed = failures.Count == 0;
        string summary = passed
            ? "Preset round-trip: 3 modifiers, 3 links and all parameters survived JSON; replayed chain [Gain 0.50 -> High-pass 120 Hz]; unknown effect skipped; unsafe paths rejected; malformed preset repaired; atomic save kept a .bak."
            : "Preset round-trip FAILED: " + string.Join("; ", failures);
        return new PresetTestResult(passed, summary);
    }

    private static bool TryIndex(ModifierNode?[] list, int index, out ModifierNode modifier)
    {
        modifier = null!;
        if (index < 0 || index >= list.Length || list[index] == null)
        {
            return false;
        }

        modifier = list[index]!;
        return true;
    }

    public sealed record FilterTestResult(bool Passed, string Summary);

    /// <summary>
    /// Checks the high-pass filter's actual response: stop-band rejection,
    /// pass-band transparency, state continuity across block boundaries and DC
    /// removal. Everything runs through the same Process path as the mixer.
    /// </summary>
    public static FilterTestResult TestFilters()
    {
        const int sampleRate = 48000;
        const int frames = 9600; // 200 ms
        var failures = new List<string>();

        float Rms(float[] data, int startFrame, int frameCount)
        {
            double sum = 0;
            for (int f = startFrame; f < startFrame + frameCount; f++)
            {
                float l = data[f * 2];
                float r = data[f * 2 + 1];
                sum += l * l + r * r;
            }

            return (float)Math.Sqrt(sum / (frameCount * 2));
        }

        float[] MakeSine(float hz, float amplitude)
        {
            var data = new float[frames * 2];
            for (int f = 0; f < frames; f++)
            {
                float s = amplitude * MathF.Sin(2 * MathF.PI * hz * f / sampleRate);
                data[f * 2] = s;
                data[f * 2 + 1] = s;
            }

            return data;
        }

        void ProcessChunks(IAudioProcessor processor, float[] data)
        {
            const int chunk = 240;
            for (int f = 0; f < frames; f += chunk)
            {
                int n = Math.Min(chunk, frames - f);
                processor.Process(data.AsSpan(f * 2, n * 2), n);
            }
        }

        // --- stop band: 100 Hz tone through a 1 kHz high-pass ---
        {
            var hp = new HighPassProcessor { Cutoff = 1000f };
            var data = MakeSine(100f, 1f);
            ProcessChunks(hp, data);
            float rms = Rms(data, frames / 2, frames / 2); // ignore startup transient
            if (rms > 0.05f)
            {
                failures.Add($"100 Hz leaked through 1 kHz high-pass (RMS {rms:0.###})");
            }
        }

        // --- pass band: 5 kHz tone through a 100 Hz high-pass ---
        {
            var hp = new HighPassProcessor { Cutoff = 100f };
            var data = MakeSine(5000f, 1f);
            ProcessChunks(hp, data);
            float rms = Rms(data, frames / 2, frames / 2);
            if (rms < 0.65f)
            {
                failures.Add($"5 kHz was attenuated by 100 Hz high-pass (RMS {rms:0.###})");
            }
        }

        // --- DC removal and Reset ---
        {
            var hp = new HighPassProcessor { Cutoff = 80f };
            var data = new float[frames * 2];
            Array.Fill(data, 0.5f);
            ProcessChunks(hp, data);
            float tail = Rms(data, frames - 2400, 2400);
            if (tail > 1e-3f)
            {
                failures.Add($"DC was not removed (tail RMS {tail:0.####})");
            }

            hp.Reset();
            var silence = new float[480 * 2];
            hp.Process(silence, 480);
            if (Rms(silence, 0, 480) > 1e-6f)
            {
                failures.Add("Reset did not clear filter state");
            }
        }

        // --- low shelf must stay stable at every gain setting ---
        foreach (float gainDb in new[] { -24f, -12f, 0f, 12f, 24f })
        {
            var shelf = new BiquadProcessor(
                BiquadKind.LowShelf, "eq-low-shelf", "Low shelf", 200f, "Frequency", hasGain: true)
            {
                GainDb = gainDb,
            };
            var data = MakeSine(100f, 0.05f);
            ProcessChunks(shelf, data);
            float peak = 0;
            for (int i = 0; i < data.Length; i++)
            {
                if (!float.IsFinite(data[i]) || MathF.Abs(data[i]) > 1f)
                {
                    failures.Add($"Low shelf at {gainDb:0} dB produced an invalid sample");
                    break;
                }

                peak = Math.Max(peak, MathF.Abs(data[i]));
            }

            if (gainDb > 0 && peak < 0.06f)
            {
                failures.Add($"Low shelf at {gainDb:0} dB did not boost");
            }
        }

        bool passed = failures.Count == 0;
        string summary = passed
            ? "Filters: high-pass stop/pass/DC/reset checks pass; low-shelf finite and stable at -24..+24 dB."
            : "Filters FAILED: " + string.Join("; ", failures);
        return new FilterTestResult(passed, summary);
    }

    public sealed record EffectsTestResult(bool Passed, string Summary);

    public static bool TestOutputMixObserver()
    {
        const int frames = 240;
        const int channels = 2;
        var source = new SourceNode("mix-observer", SourceKind.Application);
        var observed = 0;
        var output = OutputNode.CreateForTest(static (_, _) => { });
        output.MixObserver = (mix, _) =>
        {
            Interlocked.Add(ref observed, mix.Length);
        };
        output.Inputs.Add(new OutputNode.Route
        {
            Source = source,
            Gain = 1f,
            Processors = Array.Empty<IAudioProcessor>(),
        });
        output.RefreshRoutes();

        var samples = new float[frames * channels];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = 0.25f;
        }

        source.WriteTestSamples(samples);
        var mix = new float[frames * channels];
        var temp = new float[frames * channels];
        var bytes = new byte[mix.Length * 4];
        try
        {
            output.RenderChunk(mix, temp, bytes, channels);
        }
        finally
        {
            output.Dispose();
            source.Dispose();
        }

        return observed == frames * channels;
    }

    public static bool TestSendGain()
    {
        var graph = new AudioGraph { AutoRun = false };
        var source = new SourceNode("send", SourceKind.Application);
        var modifier = new ModifierNode("send");
        modifier.Add(new GainProcessor());
        var output = graph.AddOutputForTest(static (_, _) => { });
        output.UseGraphEngine = true;
        graph.AddSource(source);
        graph.AddModifier(modifier);
        graph.ConnectSourceToModifier(source, modifier);
        graph.ConnectModifierToOutput(modifier, output, 1f);

        var block = new float[240 * 2];
        Array.Fill(block, 0.5f);
        for (int i = 0; i < 4; i++)
        {
            source.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
        }

        output.ClearEngineAudio();
        source.WriteTestSamples(block);
        graph.RenderEngineOnceForTest();
        float full = output.DrainEngineLevelForTest(240);
        graph.SetModifierOutputGain(modifier, output, 0.25f);
        source.WriteTestSamples(block);
        graph.RenderEngineOnceForTest();
        output.ClearEngineAudio();
        source.WriteTestSamples(block);
        graph.RenderEngineOnceForTest();
        float quiet = output.DrainEngineLevelForTest(240);
        graph.Dispose();
        return full > 0.4f && quiet is > 0.1f and < 0.3f && quiet < full * 0.6f;
    }

    public static bool TestParallelSendAlignment()
    {
        const int delayFrames = 240;
        const int frames = delayFrames * 2;
        var parallel = new ParallelChainProcessor(new IAudioProcessor[]
        {
            new TestDelayProcessor(delayFrames),
        }, 1f);

        var block = new float[frames * 2];
        block[0] = 0.5f;
        block[1] = 0.5f;
        parallel.Process(block, frames);

        return parallel.LatencySamples == delayFrames &&
               Math.Abs(block[0]) < 1e-6f &&
               Math.Abs(block[delayFrames * 2] - 1f) < 1e-4f;
    }

    public static bool TestOutputWaveBuffer()
    {
        var buffer = new OutputWaveBuffer(
            NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), 120);
        var source = new byte[960];
        for (int i = 0; i < source.Length; i++) source[i] = (byte)(i & 0xFF);
        int written = buffer.Write(source, 0, source.Length);
        var destination = new byte[1920];
        int read = buffer.Read(destination, 0, destination.Length);
        bool payload = written == source.Length && read == destination.Length;
        for (int i = 0; i < source.Length && payload; i++) payload = destination[i] == source[i];
        for (int i = source.Length; i < destination.Length && payload; i++) payload = destination[i] == 0;
        bool starvation = buffer.StarvedBytes == 960 && buffer.StarvedReads == 1;
        buffer.Clear();
        return payload && starvation && buffer.BufferedBytes == 0;
    }

    public static bool TestGraphSwapUnderLoad()
    {
        var graph = new AudioGraph { AutoRun = false };
        var source = new SourceNode("Graph swap", SourceKind.Tone);
        source.SetTone(1000f, ToneWaveform.Sine, -36f);
        var output = OutputNode.CreateForTest(static (_, _) => { });
        output.EnableGraphEngine();
        graph.AddSource(source);
        graph.AddOutputNode(output);
        graph.Connect(source, output, 1f);
        source.Start();

        int stop = 0;
        int errors = 0;
        var renderer = new Thread(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                try { graph.RenderEngineOnceForTest(); }
                catch { Interlocked.Increment(ref errors); break; }
            }
        })
        { IsBackground = true, Name = "GraphSwapTest" };
        renderer.Start();
        for (int i = 0; i < 100; i++)
        {
            graph.RefreshModifiers();
            Thread.Sleep(1);
        }

        Volatile.Write(ref stop, 1);
        bool joined = renderer.Join(5000);
        graph.Dispose();
        source.Dispose();
        return joined && Volatile.Read(ref errors) == 0;
    }

    public static bool TestNetworkPacketReorder()
    {
        NetworkPcmCapture? capture = null;
        int port = 0;
        for (int attempt = 0; attempt < 8 && capture == null; attempt++)
        {
            int candidatePort = Random.Shared.Next(20_000, 50_000);
            var candidate = new NetworkPcmCapture(candidatePort, 10);
            try
            {
                candidate.Start();
                capture = candidate;
                port = candidatePort;
            }
            catch
            {
                candidate.Dispose();
            }
        }

        if (capture == null)
        {
            return false;
        }

        var received = new List<float>(4096);
        capture.DataAvailable += (_, args) =>
        {
            var block = new float[args.BytesRecorded / sizeof(float)];
            Buffer.BlockCopy(args.Buffer, 0, block, 0, args.BytesRecorded);
            lock (received)
            {
                received.AddRange(block);
            }
        };

        try
        {
            using var sender = new UdpClient(AddressFamily.InterNetwork);
            var target = new IPEndPoint(IPAddress.Loopback, port);
            ushort session = (ushort)Random.Shared.Next(1, 60_000);
            sender.Send(BuildNetworkPacket(session, 0u, 0L, 0.1f), target);
            sender.Send(BuildNetworkPacket(session, 2u, 480L, 0.3f), target);
            sender.Send(BuildNetworkPacket(session, 1u, 240L, 0.2f), target);

            Thread.Sleep(250);
            bool packets = capture.Packets >= 3;
            bool complete = capture.LostPackets == 0;
            float[] samples;
            lock (received)
            {
                samples = received.ToArray();
            }

            int start = -1;
            for (int i = 0; i + 1 < samples.Length; i += 2)
            {
                if (Math.Abs(samples[i]) > 0.01f)
                {
                    start = i;
                    break;
                }
            }

            bool ordered = start >= 0 &&
                           start + NetworkPcm.BlockFrames * NetworkPcm.Channels * 3 <= samples.Length;
            for (int block = 0; block < 3 && ordered; block++)
            {
                int index = start + block * NetworkPcm.BlockFrames * NetworkPcm.Channels;
                float expected = 0.1f * (block + 1);
                ordered = Math.Abs(samples[index] - expected) < 0.01f &&
                          Math.Abs(samples[index + 1] - expected) < 0.01f;
            }

            bool stopped = capture.Stop();
            return packets && complete && ordered && stopped;
        }
        finally
        {
            capture.Dispose();
        }
    }

    private static byte[] BuildNetworkPacket(
        ushort session, uint sequence, long timestamp, float value)
    {
        var packet = new byte[NetworkPcm.HeaderBytes +
                              NetworkPcm.BlockFrames * NetworkPcm.Channels * 2];
        packet[0] = (byte)'R';
        packet[1] = (byte)'U';
        packet[2] = (byte)'S';
        packet[3] = (byte)'E';
        packet[4] = 1;
        packet[5] = NetworkPcm.Channels;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), session);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), NetworkPcm.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), sequence);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(16), timestamp);
        short sample = (short)MathF.Round(value * short.MaxValue);
        int offset = NetworkPcm.HeaderBytes;
        for (int frame = 0; frame < NetworkPcm.BlockFrames; frame++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(offset), sample);
            BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(offset + 2), sample);
            offset += 4;
        }

        return packet;
    }

    public static bool TestMixerGroupSolo()
    {
        const string soloGroup = "source:#selftest-solo";
        const string otherGroup = "source:#selftest-other";
        MixerGroupBus.SetSolo(soloGroup, false);
        MixerGroupBus.SetSolo(otherGroup, false);
        var graph = new AudioGraph { AutoRun = false };
        var sourceA = new SourceNode("Group solo A", SourceKind.Application) { GroupKey = soloGroup };
        var sourceB = new SourceNode("Group solo B", SourceKind.Application) { GroupKey = otherGroup };
        var output = OutputNode.CreateForTest(static (_, _) => { });
        output.EnableGraphEngine();
        graph.AddSource(sourceA);
        graph.AddSource(sourceB);
        graph.AddOutputNode(output);
        graph.Connect(sourceA, output, 1f);
        graph.Connect(sourceB, output, 1f);
        var block = new float[240 * 2];
        Array.Fill(block, 0.5f);
        float oldMaster = OutputNode.MasterGain;
        try
        {
            OutputNode.MasterGain = 1f;
            sourceA.WriteTestSamples(block);
            sourceB.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
            output.ClearEngineAudio();
            MixerGroupBus.SetSolo(soloGroup, true);
            sourceA.WriteTestSamples(block);
            sourceB.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
            float soloPeak = output.DrainEngineLevelForTest(240);
            MixerGroupBus.SetSolo(soloGroup, false);
            sourceA.WriteTestSamples(block);
            sourceB.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
            float combinedPeak = output.DrainEngineLevelForTest(240);
            MixerGroupBus.SetSolo(soloGroup, false);
            sourceA.Solo = true;
            sourceA.WriteTestSamples(block);
            sourceB.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
            float directSoloPeak = output.DrainEngineLevelForTest(240);
            sourceA.Solo = false;
            return soloPeak > 0.1f && combinedPeak > soloPeak * 1.4f &&
                   directSoloPeak > 0.1f && directSoloPeak < combinedPeak * 0.75f;
        }
        finally
        {
            MixerGroupBus.SetSolo(soloGroup, false);
            MixerGroupBus.SetSolo(otherGroup, false);
            OutputNode.MasterGain = oldMaster;
            graph.Dispose();
            sourceA.Dispose();
            sourceB.Dispose();
        }
    }


    public static bool TestMixerNode()
    {
        var graph = new AudioGraph { AutoRun = false };
        var sourceA = new SourceNode("Mixer A", SourceKind.Application);
        var sourceB = new SourceNode("Mixer B", SourceKind.Application);
        var mixer = new ModifierNode("Mixer") { IsMixer = true };
        var output = OutputNode.CreateForTest(static (_, _) => { });
        output.EnableGraphEngine();
        graph.AddSource(sourceA);
        graph.AddSource(sourceB);
        graph.AddModifier(mixer);
        graph.AddOutputNode(output);
        graph.ConnectSourceToModifier(sourceA, mixer);
        graph.ConnectSourceToModifier(sourceB, mixer);
        graph.ConnectModifierToOutput(mixer, output);
        output.Volume = 1f;
        float oldMaster = OutputNode.MasterGain;
        var result = new float[240 * 2];
        var read = new float[240 * 2];

        void Render(float leftA, float rightA, float leftB, float rightB)
        {
            output.ClearEngineAudio();
            var blockA = new float[240 * 2];
            var blockB = new float[240 * 2];
            for (int i = 0; i < 240; i++)
            {
                blockA[i * 2] = leftA;
                blockA[i * 2 + 1] = rightA;
                blockB[i * 2] = leftB;
                blockB[i * 2 + 1] = rightB;
            }

            sourceA.WriteTestSamples(blockA);
            sourceB.WriteTestSamples(blockB);
            graph.RenderEngineOnceForTest();
            int count = output.ReadOfflineBlock(read);
            Array.Clear(result);
            Array.Copy(read, result, Math.Min(count, result.Length));
        }

        bool Near(float value, float expected) => Math.Abs(value - expected) < 1e-3f;
        bool Check(string name, float actual, float expected)
        {
            if (Near(actual, expected))
            {
                return true;
            }

            Console.WriteLine($"mixer test {name}: got {actual:0.####}, want {expected:0.####}");
            return false;
        }

        try
        {
            OutputNode.MasterGain = 1f;
            mixer.MixerWidth = 1f;
            mixer.MixerAutoGain = false;
            mixer.MixerCrossfade = 0f;
            mixer.MixerSourceInputs[sourceA] = new ModifierNode.MixerInputSettings();
            mixer.MixerSourceInputs[sourceB] = new ModifierNode.MixerInputSettings();
            Render(0f, 0f, 0f, 0f);
            Render(0.2f, 0.2f, 0.3f, 0.3f);
            if (!Check("sum", result[result.Length - 2], 0.5f)) return false;
            if (!Check("meter", mixer.MixerMeterDbLeft, -6.0206f)) return false;
            if (!Check("peak hold", mixer.MixerMeterPeakDbLeft, -6.0206f)) return false;

            var pan = new ModifierNode.MixerInputSettings { Pan = -1f };
            mixer.MixerSourceInputs[sourceA] = pan;
            graph.UpdateMixerInput(mixer, sourceA, null, pan);
            var muteB = new ModifierNode.MixerInputSettings { Muted = true };
            mixer.MixerSourceInputs[sourceB] = muteB;
            graph.UpdateMixerInput(mixer, sourceB, null, muteB);
            Render(0.2f, 0.2f, 0.3f, 0.3f);
            if (!Check("pan left", result[result.Length - 2], 0.2f) || !Check("pan right", result[result.Length - 1], 0f)) return false;

            var soloA = new ModifierNode.MixerInputSettings { Solo = true };
            var plainB = new ModifierNode.MixerInputSettings();
            mixer.MixerSourceInputs[sourceA] = soloA;
            mixer.MixerSourceInputs[sourceB] = plainB;
            graph.UpdateMixerInput(mixer, sourceA, null, soloA);
            graph.UpdateMixerInput(mixer, sourceB, null, plainB);
            Render(0.2f, 0.2f, 0.3f, 0.3f);
            if (!Check("solo", result[result.Length - 2], 0.2f)) return false;

            var busA = new ModifierNode.MixerInputSettings();
            var busB = new ModifierNode.MixerInputSettings { BusB = true };
            mixer.MixerSourceInputs[sourceA] = busA;
            mixer.MixerSourceInputs[sourceB] = busB;
            graph.UpdateMixerInput(mixer, sourceA, null, busA);
            graph.UpdateMixerInput(mixer, sourceB, null, busB);
            mixer.MixerCrossfade = 0f;
            Render(0.2f, 0.2f, 0.3f, 0.3f);
            if (!Check("crossfade A", result[result.Length - 2], 0.2f)) return false;
            mixer.MixerCrossfade = 1f;
            Render(0.2f, 0.2f, 0.3f, 0.3f);
            if (!Check("crossfade B", result[result.Length - 2], 0.3f)) return false;
            mixer.MixerCrossfade = 0.5f;
            Render(0.2f, 0.2f, 0.3f, 0.3f);
            if (!Check("constant-power center", result[result.Length - 2], 0.5f / MathF.Sqrt(2f))) return false;

            var invertedB = new ModifierNode.MixerInputSettings { Inverted = true };
            mixer.MixerCrossfade = 0f;
            mixer.MixerSourceInputs[sourceA] = plainB;
            mixer.MixerSourceInputs[sourceB] = invertedB;
            graph.UpdateMixerInput(mixer, sourceA, null, plainB);
            graph.UpdateMixerInput(mixer, sourceB, null, invertedB);
            Render(0.2f, 0.2f, 0.2f, 0.2f);
            if (!Check("phase cancel", result[result.Length - 2], 0f)) return false;

            mixer.MixerSourceInputs[sourceA] = plainB;
            mixer.MixerSourceInputs[sourceB] = plainB;
            graph.UpdateMixerInput(mixer, sourceA, null, plainB);
            graph.UpdateMixerInput(mixer, sourceB, null, plainB);
            mixer.MixerAutoGain = true;
            Render(0.2f, 0.2f, 0.3f, 0.3f);
            if (!Check("auto gain", result[result.Length - 2], 0.5f / MathF.Sqrt(2f))) return false;

            mixer.MixerAutoGain = false;
            mixer.MixerSourceInputs[sourceB] = muteB;
            graph.UpdateMixerInput(mixer, sourceB, null, muteB);
            mixer.MixerWidth = 0f;
            Render(0.5f, 0.25f, 0f, 0f);
            if (!Check("width 0 left", result[result.Length - 2], 0.375f) || !Check("width 0 right", result[result.Length - 1], 0.375f)) return false;
            mixer.MixerWidth = 2f;
            Render(0.5f, 0.25f, 0f, 0f);
            if (!Check("width 2 left", result[result.Length - 2], 0.625f) ||
                !Check("width 2 right", result[result.Length - 1], 0.125f))
            {
                return false;
            }

            mixer.MixerWidth = 1f;
            mixer.MixerSourceInputs[sourceA] = plainB;
            mixer.MixerSourceInputs[sourceB] = plainB;
            graph.UpdateMixerInput(mixer, sourceA, null, plainB);
            graph.UpdateMixerInput(mixer, sourceB, null, plainB);
            Render(0.8f, 0.8f, 0.8f, 0.8f);
            if (!mixer.MixerMeterClipping) return false;
            mixer.ResetMixerMeter();
            return !mixer.MixerMeterClipping;
        }
        finally
        {
            OutputNode.MasterGain = oldMaster;
            graph.Dispose();
            output.Dispose();
            sourceA.Dispose();
            sourceB.Dispose();
        }
    }

    public static bool TestVariableDelayLine()
    {
        var delay = new VariableDelayLine(8, 2);
        delay.SetDelayFrames(2);
        var data = new float[8 * 2];
        for (int frame = 0; frame < 8; frame++)
        {
            data[frame * 2] = frame + 1;
            data[frame * 2 + 1] = frame + 1;
        }

        delay.Process(data, 2);
        for (int frame = 0; frame < 2; frame++)
        {
            if (data[frame * 2] != 0f || data[frame * 2 + 1] != 0f)
            {
                return false;
            }
        }

        for (int frame = 2; frame < 8; frame++)
        {
            float expected = frame - 1;
            if (Math.Abs(data[frame * 2] - expected) > 1e-6 ||
                Math.Abs(data[frame * 2 + 1] - expected) > 1e-6)
            {
                return false;
            }
        }

        delay.SetDelayFrames(0);
        var passThrough = new[] { 1f, 1f, 2f, 2f };
        delay.Process(passThrough, 2);
        return Math.Abs(passThrough[0] - 1f) < 1e-6 && Math.Abs(passThrough[2] - 2f) < 1e-6;
    }

    public static bool TestOutputDriftResampler()
    {
        var ring = new FloatRingBuffer(4096 * 2);
        var input = new float[480 * 2];
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = i / 1000f;
        }

        ring.Write(input);
        var resampler = new OutputDriftResampler();
        var output = new float[480 * 2];
        resampler.Process(ring, output, 2, 1.0001);
        return Math.Abs(output[0] - input[0]) < 1e-6f &&
               Math.Abs(output[2] - input[2]) < 1e-3f &&
               float.IsFinite(output[^1]);
    }
    public static bool TestMixerInputDelay()
    {
        var graph = new AudioGraph { AutoRun = false };
        var sourceA = new SourceNode("Delay A", SourceKind.Application);
        var sourceB = new SourceNode("Delay B", SourceKind.Application);
        var mixer = new ModifierNode("Delay mixer") { IsMixer = true };
        var output = OutputNode.CreateForTest(static (_, _) => { });
        output.EnableGraphEngine();
        output.Volume = 1f;
        graph.AddSource(sourceA);
        graph.AddSource(sourceB);
        graph.AddModifier(mixer);
        graph.AddOutputNode(output);
        graph.ConnectSourceToModifier(sourceA, mixer);
        graph.ConnectSourceToModifier(sourceB, mixer);
        graph.ConnectModifierToOutput(mixer, output);
        mixer.MixerSourceInputs[sourceA] = new ModifierNode.MixerInputSettings();
        mixer.MixerSourceInputs[sourceB] = new ModifierNode.MixerInputSettings { DelayMs = 2f };
        float oldMaster = OutputNode.MasterGain;
        var silence = new float[240 * 2];
        var impulse = new float[240 * 2];
        impulse[100 * 2] = 1f;
        impulse[100 * 2 + 1] = 1f;
        var result = new float[240 * 2];
        try
        {
            OutputNode.MasterGain = 1f;
            sourceA.WriteTestSamples(silence);
            sourceB.WriteTestSamples(silence);
            graph.RenderEngineOnceForTest();
            output.ClearEngineAudio();
            sourceA.WriteTestSamples(impulse);
            sourceB.WriteTestSamples(impulse);
            graph.RenderEngineOnceForTest();
            int count = output.ReadOfflineBlock(result);
            if (count < result.Length)
            {
                return false;
            }

            if (Math.Abs(result[100 * 2] - 1f) >= 1e-3f ||
                Math.Abs(result[196 * 2] - 1f) >= 1e-3f)
            {
                return false;
            }

            // Change the delay after the graph was compiled; the live mixer
            // path must move the input without a full graph rebuild.
            graph.UpdateMixerInput(mixer, sourceB, null,
                new ModifierNode.MixerInputSettings { DelayMs = 1f });
            sourceA.WriteTestSamples(silence);
            sourceB.WriteTestSamples(silence);
            graph.RenderEngineOnceForTest();
            output.ClearEngineAudio();
            sourceA.WriteTestSamples(impulse);
            sourceB.WriteTestSamples(impulse);
            graph.RenderEngineOnceForTest();
            count = output.ReadOfflineBlock(result);
            return count >= result.Length &&
                   Math.Abs(result[100 * 2] - 1f) < 1e-3f &&
                   Math.Abs(result[148 * 2] - 1f) < 1e-3f;
        }
        finally
        {
            OutputNode.MasterGain = oldMaster;
            graph.Dispose();
            output.Dispose();
            sourceA.Dispose();
            sourceB.Dispose();
        }
    }

    public static bool TestTimelineMarkersAndCopy()
    {
        var timeline = new TimelineService();
        timeline.LoadProject(new TimelineProject());
        if (!timeline.SetTimeSignature(6, 8) ||
            timeline.Project.TimeSignatureNumerator != 6 ||
            timeline.Project.TimeSignatureDenominator != 8)
        {
            return false;
        }

        var marker = timeline.AddMarker(1000, 5000, "Verse");
        if (!timeline.UpdateMarker(marker.Id, null, 6000, "Chorus") ||
            timeline.Project.Markers.Count != 1 ||
            timeline.Project.Markers[0].EndSample != 6000 ||
            timeline.Project.Markers[0].Name != "Chorus")
        {
            return false;
        }

        if (!timeline.RemoveMarker(marker.Id) || timeline.Project.Markers.Count != 0)
        {
            return false;
        }

        if (!timeline.Undo() || timeline.Project.Markers.Count != 1)
        {
            return false;
        }

        var track = timeline.AddTrack("Clips");
        if (!timeline.AddGeneratorClip(track.Id, 0, 48000, "Loop", out _))
        {
            return false;
        }

        var source = timeline.Project.Tracks[0].Clips[0];
        if (!timeline.CopyClips(new[] { (track.Id, source.Id, 96000L) }))
        {
            return false;
        }

        var copies = timeline.Project.Tracks[0].Clips;
        if (copies.Count != 2 ||
            copies[1].StartSample != 96000 ||
            copies[1].LengthSamples != source.LengthSamples ||
            Math.Abs(copies[1].Gain - source.Gain) >= 1e-6)
        {
            return false;
        }

        var pasteTrack = timeline.AddTrack("Clipboard");
        if (!timeline.SnapshotClips(new[] { (track.Id, source.Id) }) ||
            !timeline.RemoveClip(track.Id, source.Id) ||
            !timeline.PasteClipboard(new[] { (pasteTrack.Id, 144000L) }))
        {
            return false;
        }

        var pasted = timeline.Project.Tracks.Last().Clips;
        return pasted.Count == 1 &&
               pasted[0].StartSample == 144000 &&
               pasted[0].LengthSamples == source.LengthSamples;
    }

    public static bool TestTimelineClipProcessing()
    {
        string input = Path.Combine(Path.GetTempPath(), $"ruse-normalize-input-{Guid.NewGuid():N}.wav");
        string reversed = Path.Combine(Path.GetTempPath(), $"ruse-reversed-{Guid.NewGuid():N}.wav");
        string consolidated = Path.Combine(Path.GetTempPath(), $"ruse-consolidated-{Guid.NewGuid():N}.wav");
        string range = Path.Combine(Path.GetTempPath(), $"ruse-range-{Guid.NewGuid():N}.wav");
        var timeline = new TimelineService();
        try
        {
            const int frames = 48000;
            var samples = new float[frames * 2];
            float peak = 0;
            for (int frame = 0; frame < frames; frame++)
            {
                float value = (float)(frame / (double)frames * 0.5 - 0.25);
                samples[frame * 2] = value;
                samples[frame * 2 + 1] = value;
                peak = Math.Max(peak, Math.Abs(value));
            }

            using (var writer = new WaveFileWriter(input, new WaveFormat(48000, 16, 2)))
            {
                writer.WriteSamples(samples, 0, samples.Length);
            }

            timeline.LoadProject(new TimelineProject());
            var track = timeline.AddTrack("Processing");
            if (!timeline.AddClip(track.Id, input, out string addError))
            {
                Console.WriteLine("timeline processing add clip: " + addError);
                return false;
            }

            var clip = timeline.Project.Tracks[0].Clips[0];
            if (!timeline.NormalizeClip(track.Id, clip.Id, out float gain, out string normalizeError) ||
                Math.Abs(gain - 0.987f / peak) > 1e-3f ||
                Math.Abs(clip.Gain - gain) > 1e-6f)
            {
                Console.WriteLine(
                    $"timeline processing normalize: gain={gain:0.######} want={0.987f / peak:0.######} " +
                    $"clip={clip.Gain:0.######} error={normalizeError}");
                return false;
            }

            if (clip.Audio == null || clip.Audio.Length < 2)
            {
                Console.WriteLine("timeline processing reverse: clip audio is missing");
                return false;
            }

            float originalLast = clip.Audio[clip.Audio.Length - 2];
            if (!timeline.ReverseClip(track.Id, clip.Id, reversed, out string reverseError) ||
                clip.Audio == null ||
                Math.Abs(clip.Audio[0] - originalLast) > 1e-5f)
            {
                Console.WriteLine(
                    $"timeline processing reverse: first={(clip.Audio != null ? clip.Audio[0] : 0f):0.######} " +
                    $"last={originalLast:0.######} error={reverseError}");
                return false;
            }

            timeline.LoadProject(timeline.SnapshotProject());
            var reloaded = timeline.Project.Tracks[0].Clips[0];
            if (reloaded.Audio == null || Math.Abs(reloaded.Audio[0] - originalLast) > 1e-5f)
            {
                Console.WriteLine(
                    $"timeline processing reverse reload: first={(reloaded.Audio != null ? reloaded.Audio[0] : 0f):0.######} " +
                    $"last={originalLast:0.######}");
                return false;
            }

            if (!timeline.ConsolidateClips(
                    new[] { (track.Id, reloaded.Id) }, consolidated,
                    out long start, out long length, out float[] consolidatedAudio,
                    out string consolidateError) ||
                start != 0 || length != frames || consolidatedAudio.Length != frames * 2 ||
                !File.Exists(consolidated) || new FileInfo(consolidated).Length <= 44)
            {
                Console.WriteLine(
                    $"timeline processing consolidate: start={start} length={length} frames={frames} " +
                    $"audio={consolidatedAudio.Length} exists={File.Exists(consolidated)} error={consolidateError}");
                return false;
            }

            if (!timeline.ConsolidateRange(
                    0, frames, range, out float[] rangeAudio, out string rangeError) ||
                rangeAudio.Length != frames * 2)
            {
                Console.WriteLine(
                    $"timeline processing range: audio={rangeAudio.Length} error={rangeError}");
                return false;
            }

            bool rangeOk = File.Exists(range) && new FileInfo(range).Length > 44;
            if (!rangeOk)
            {
                Console.WriteLine(
                    $"timeline processing range file: exists={File.Exists(range)} " +
                    $"size={(File.Exists(range) ? new FileInfo(range).Length : 0)}");
            }

            return rangeOk;
        }
        finally
        {
            timeline.Dispose();
            foreach (string path in new[] { input, reversed, consolidated, range })
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
    }

    public static bool TestMixerPresetRoundTrip()
    {
        var preset = new Preset { Name = "mixer-round-trip" };
        preset.Modifiers.Add(new PresetModifier
        {
            Title = "Mixer",
            IsMixer = true,
            MixerWidth = 0.5f,
            MixerAutoGain = true,
            MixerCrossfade = 0.75f,
        });
        preset.MixerInputs.Add(new PresetMixerInput
        {
            ModifierIndex = 0,
            SourceIndex = 3,
            Gain = 0.6f,
            Pan = -0.25f,
            DelayMs = 12f,
            Enabled = false,
            Solo = true,
            BusB = true,
            Inverted = true,
        });

        var back = Preset.FromJson(preset.ToJson());
        return back.Modifiers.Count == 1 &&
               back.Modifiers[0].IsMixer &&
               Math.Abs(back.Modifiers[0].MixerWidth - 0.5f) < 1e-6 &&
               back.Modifiers[0].MixerAutoGain &&
               Math.Abs(back.Modifiers[0].MixerCrossfade - 0.75f) < 1e-6 &&
               back.MixerInputs.Count == 1 &&
               back.MixerInputs[0].SourceIndex == 3 &&
               Math.Abs(back.MixerInputs[0].Gain - 0.6f) < 1e-6 &&
               Math.Abs(back.MixerInputs[0].Pan + 0.25f) < 1e-6 &&
               Math.Abs(back.MixerInputs[0].DelayMs - 12f) < 1e-6 &&
               !back.MixerInputs[0].Enabled &&
               back.MixerInputs[0].Solo &&
               back.MixerInputs[0].BusB &&
               back.MixerInputs[0].Inverted;
    }

    public static bool TestMixerOutputGroupSolo()
    {
        const string soloGroup = "output:#selftest-out-a";
        const string otherGroup = "output:#selftest-out-b";
        MixerGroupBus.SetSolo(soloGroup, false);
        MixerGroupBus.SetSolo(otherGroup, false);
        var graph = new AudioGraph { AutoRun = false };
        var source = new SourceNode("Output group solo", SourceKind.Application);
        var outputA = OutputNode.CreateForTest(static (_, _) => { });
        var outputB = OutputNode.CreateForTest(static (_, _) => { });
        outputA.GroupKey = soloGroup;
        outputB.GroupKey = otherGroup;
        outputA.EnableGraphEngine();
        outputB.EnableGraphEngine();
        graph.AddSource(source);
        graph.AddOutputNode(outputA);
        graph.AddOutputNode(outputB);
        graph.Connect(source, outputA, 1f);
        graph.Connect(source, outputB, 1f);
        var block = new float[240 * 2];
        Array.Fill(block, 0.5f);
        float oldMaster = OutputNode.MasterGain;
        try
        {
            OutputNode.MasterGain = 1f;
            source.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
            outputA.ClearEngineAudio();
            outputB.ClearEngineAudio();
            MixerGroupBus.SetSolo(soloGroup, true);
            source.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
            float levelA = outputA.DrainEngineLevelForTest(240);
            float levelB = outputB.DrainEngineLevelForTest(240);
            return levelA > 0.1f && levelB == 0f;
        }
        finally
        {
            MixerGroupBus.SetSolo(soloGroup, false);
            MixerGroupBus.SetSolo(otherGroup, false);
            OutputNode.MasterGain = oldMaster;
            graph.Dispose();
            outputA.Dispose();
            outputB.Dispose();
            source.Dispose();
        }
    }


    public static bool TestParametricEqResponse()
    {
        var flat = new ParametricEqProcessor();
        var boosted = new ParametricEqProcessor();
        var gain = boosted.Parameters.First(parameter => parameter.Name == "Band 3 Gain");
        var frequency = boosted.Parameters.First(parameter => parameter.Name == "Band 3 Frequency");
        frequency.Set(1000f);
        gain.Set(12f);

        var block = new float[480 * 2];
        for (int frame = 0; frame < 480; frame++)
        {
            float sample = 0.1f * MathF.Sin(2f * MathF.PI * 1000f * frame / 48000f);
            block[frame * 2] = sample;
            block[frame * 2 + 1] = sample;
        }

        double flatSum = 0;
        double boostedSum = 0;
        for (int index = 0; index < 100; index++)
        {
            var flatBlock = (float[])block.Clone();
            var boostedBlock = (float[])block.Clone();
            flat.Process(flatBlock, 480);
            boosted.Process(boostedBlock, 480);
            if (index >= 90)
            {
                for (int sample = 0; sample < block.Length; sample++)
                {
                    flatSum += flatBlock[sample] * flatBlock[sample];
                    boostedSum += boostedBlock[sample] * boostedBlock[sample];
                }
            }
        }

        return boostedSum > flatSum * 2.0;
    }

    public static bool TestNativePassthroughMono()
    {
        const int sampleRate = 48000;
        const int frames = 480;
        var source = new SourceNode("native-mono-test", SourceKind.Application);
        source.SetTestNativeFormat(1, sampleRate);
        var received = new List<float>();
        var done = new ManualResetEventSlim(false);
        var output = OutputNode.CreateForTest((mix, length) =>
        {
            lock (received)
            {
                received.AddRange(mix.AsSpan(0, length).ToArray());
                if (received.Count >= frames * 2)
                {
                    done.Set();
                }
            }
        });
        output.SetNativeSource(source);
        float oldMaster = OutputNode.MasterGain;
        try
        {
            OutputNode.MasterGain = 1f;
            var input = new float[frames];
            for (int i = 0; i < input.Length; i++)
            {
                input[i] = (float)Math.Sin(i * 0.017) * 0.25f;
            }

            source.WriteTestSamples(input);
            output.Start();
            if (!done.Wait(2000))
            {
                return false;
            }

            lock (received)
            {
                for (int i = 0; i < frames; i++)
                {
                    if (Math.Abs(received[i * 2] - input[i]) > 1e-6f ||
                        Math.Abs(received[(i * 2) + 1] - input[i]) > 1e-6f)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
        finally
        {
            output.Stop();
            output.Dispose();
            source.Dispose();
            OutputNode.MasterGain = oldMaster;
        }
    }

    public static bool TestRecorderSampleRate()
    {
        string path = Path.Combine(
            Path.GetTempPath(), $"ruse-rate-{Guid.NewGuid():N}.wav");
        try
        {
            using (var recorder = new AudioFileRecorder(
                path, AudioFileFormat.Wav32Float, 96000, 2))
            {
                var block = new float[480 * 2];
                Array.Fill(block, 0.25f);
                recorder.Write(block, block.Length);
                recorder.Stop();
            }

            using var reader = new WaveFileReader(path);
            return reader.WaveFormat.SampleRate == 96000 &&
                   reader.WaveFormat.Channels == 2 &&
                   reader.Length / reader.WaveFormat.BlockAlign == 480;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    public static bool TestNativePassthrough()
    {
        const int channels = 2;
        const int sampleRate = 96000;
        const int frames = 480;
        var source = new SourceNode("native-test", SourceKind.Application);
        source.SetTestNativeFormat(channels, sampleRate);
        var received = new List<float>();
        var done = new ManualResetEventSlim(false);
        var output = OutputNode.CreateForTest((mix, length) =>
        {
            lock (received)
            {
                received.AddRange(mix.AsSpan(0, length).ToArray());
                if (received.Count >= frames * channels)
                {
                    done.Set();
                }
            }
        });
        output.SetNativeSource(source);
        float oldMaster = OutputNode.MasterGain;
        try
        {
            OutputNode.MasterGain = 1f;
            var input = new float[frames * channels];
            for (int i = 0; i < input.Length; i++)
            {
                input[i] = (float)Math.Sin(i * 0.017) * 0.25f;
            }

            source.WriteTestSamples(input);
            output.Start();
            if (!done.Wait(2000))
            {
                return false;
            }

            lock (received)
            {
                if (received.Count < input.Length)
                {
                    return false;
                }

                for (int i = 0; i < input.Length; i++)
                {
                    if (Math.Abs(received[i] - input[i]) > 1e-6f)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
        finally
        {
            output.Stop();
            output.Dispose();
            source.Dispose();
            OutputNode.MasterGain = oldMaster;
        }
    }

    private static bool TestClipGuardEffect()
    {
        var guard = new ClipGuardProcessor();
        var ceiling = guard.Parameters.First(parameter => parameter.Name == "Ceiling");
        ceiling.Set(-6f);
        var block = new float[480 * 2];
        Array.Fill(block, 0.95f);
        for (int index = 0; index < 20; index++)
        {
            guard.Process(block, 480);
        }

        float peak = 0f;
        for (int index = 0; index < block.Length; index++)
        {
            peak = Math.Max(peak, Math.Abs(block[index]));
        }

        return peak <= 0.51f && guard.Engaged;
    }

    private static bool TestHearingProfile()
    {
        const int frames = 480;
        var profile = new HearingProfileProcessor();
        profile.Parameters.First(parameter => parameter.Name == "Loudness match").Set(0);
        profile.Parameters.First(parameter => parameter.Name == "Safety limiter").Set(0);

        profile.Parameters.First(parameter => parameter.Name == "Left gain").Set(-12f);
        profile.Parameters.First(parameter => parameter.Name == "Right gain").Set(12f);
        var block = new float[frames * 2];
        Array.Fill(block, 0.1f);
        profile.Process(block, frames);

        float left = 0f;
        float right = 0f;
        for (int index = 0; index < block.Length; index += 2)
        {
            left = Math.Max(left, Math.Abs(block[index]));
            right = Math.Max(right, Math.Abs(block[index + 1]));
        }

        if (right < left * 5f)
        {
            return false;
        }

        profile.Reset();
        profile.Parameters.First(parameter => parameter.Name == "Left gain").Set(0f);
        profile.Parameters.First(parameter => parameter.Name == "Right gain").Set(0f);
        profile.Parameters.First(parameter => parameter.Name == "Monitor delay").Set(10f);
        var delayed = new float[960 * 2];
        delayed[0] = 1f;
        delayed[1] = 1f;
        profile.Process(delayed, 960);
        if (Math.Abs(delayed[0]) > 1e-4f || delayed[480 * 2] < 0.5f)
        {
            return false;
        }

        profile.Reset();
        profile.Parameters.First(parameter => parameter.Name == "Monitor delay").Set(0f);
        profile.Parameters.First(parameter => parameter.Name == "Safety limiter").Set(1f);
        profile.Parameters.First(parameter => parameter.Name == "Limiter ceiling").Set(-6f);
        profile.Parameters.First(parameter => parameter.Name == "Left gain").Set(20f);
        profile.Parameters.First(parameter => parameter.Name == "Right gain").Set(20f);
        var hot = new float[frames * 2];
        for (int pass = 0; pass < 20; pass++)
        {
            Array.Fill(hot, 0.9f);
            profile.Process(hot, frames);
        }

        for (int index = 0; index < hot.Length; index++)
        {
            if (Math.Abs(hot[index]) > 0.51f)
            {
                return false;
            }
        }

        if (profile.LatencySamples <= 0)
        {
            return false;
        }

        profile.Parameters.First(parameter => parameter.Name == "Safety limiter").Set(0);
        if (profile.LatencySamples != 0)
        {
            return false;
        }

        profile.Reset();
        profile.Parameters.First(parameter => parameter.Name == "Safety limiter").Set(1f);
        profile.Parameters.First(parameter => parameter.Name == "Limiter ceiling").Set(-1f);
        profile.Parameters.First(parameter => parameter.Name == "Left gain").Set(0f);
        profile.Parameters.First(parameter => parameter.Name == "Right gain").Set(0f);
        profile.Parameters.First(parameter => parameter.Name == "Loudness match").Set(1f);
        profile.Parameters.First(parameter => parameter.Name == "Target loudness").Set(-20f);
        profile.Parameters.First(parameter => parameter.Name == "Max boost").Set(12f);
        var quiet = new float[240 * 2];
        double inputPower = 0;
        double outputPower = 0;
        for (int pass = 0; pass < 300; pass++)
        {
            for (int frame = 0; frame < 240; frame++)
            {
                float sample = 0.01f * MathF.Sin(2f * MathF.PI * 1000f * (pass * 240 + frame) / 48000f);
                quiet[frame * 2] = sample;
                quiet[frame * 2 + 1] = sample;
                if (pass >= 290)
                {
                    inputPower += sample * sample * 2;
                }
            }

            profile.Process(quiet, 240);
            if (pass >= 290)
            {
                for (int index = 0; index < quiet.Length; index++)
                {
                    outputPower += quiet[index] * quiet[index];
                }
            }
        }

        if (outputPower <= inputPower * 3.0)
        {
            return false;
        }

        var gated = new HearingProfileProcessor();
        gated.Parameters.First(parameter => parameter.Name == "Noise gate").Set(1);
        gated.Parameters.First(parameter => parameter.Name == "Loudness match").Set(0);
        gated.Parameters.First(parameter => parameter.Name == "Safety limiter").Set(0);
        var hiss = new float[frames * 2];
        var random = new Random(3);
        float residual = 0;
        for (int pass = 0; pass < 200; pass++)
        {
            for (int index = 0; index < hiss.Length; index++)
            {
                hiss[index] = (float)((random.NextDouble() * 2.0 - 1.0) * 1e-3);
            }

            gated.Process(hiss, frames);
            if (pass >= 100)
            {
                for (int index = 0; index < hiss.Length; index++)
                {
                    residual = Math.Max(residual, Math.Abs(hiss[index]));
                }
            }
        }

        if (residual > 1e-4f)
        {
            return false;
        }

        var voice = new float[frames * 2];
        Array.Fill(voice, 0.1f);
        gated.Process(voice, frames);
        float voicePeak = 0;
        for (int index = 0; index < voice.Length; index++)
        {
            voicePeak = Math.Max(voicePeak, Math.Abs(voice[index]));
        }

        return voicePeak >= 0.05f;
    }

    private static bool TestAutoTuneKey()
    {
        int tapId = NoteDetectorProcessor.NextTapId();
        NoteDetectorProcessor.EnsureTap(tapId);
        using var tune = new AutoTuneProcessor();
        tune.SetKeyTapId(tapId);
        tune.Parameters.First(parameter => parameter.Name == "Retune").Set(0);
        tune.Parameters.First(parameter => parameter.Name == "Strength").Set(100);
        tune.Parameters.First(parameter => parameter.Name == "Mix").Set(100);
        var keyBlock = new float[240 * 2];
        var tuneBlock = new float[240 * 2];
        int crossings = 0;
        float previous = 0;
        try
        {
            for (int pass = 0; pass < 300; pass++)
            {
                for (int frame = 0; frame < 240; frame++)
                {
                    float keySample = 0.2f * MathF.Sin(2f * MathF.PI * 440f * (pass * 240 + frame) / 48000f);
                    float tuneSample = 0.2f * MathF.Sin(2f * MathF.PI * 450f * (pass * 240 + frame) / 48000f);
                    keyBlock[frame * 2] = keySample;
                    keyBlock[frame * 2 + 1] = keySample;
                    tuneBlock[frame * 2] = tuneSample;
                    tuneBlock[frame * 2 + 1] = tuneSample;
                }

                NoteDetectorProcessor.WriteTap(tapId, keyBlock, 240);
                tune.Process(tuneBlock, 240);
                if (pass == 149)
                {
                    Thread.Sleep(150);
                }

                if (pass < 150)
                {
                    continue;
                }

                for (int i = 0; i < tuneBlock.Length; i += 2)
                {
                    if (previous <= 0f && tuneBlock[i] > 0f)
                    {
                        crossings++;
                    }

                    previous = tuneBlock[i];
                }
            }
        }
        finally
        {
            NoteDetectorProcessor.RemoveTap(tapId);
        }

        double hz = crossings / (150.0 * 240.0 / 48000.0);
        return Math.Abs(hz - 440.0) < 5.0;
    }

    private static bool TestNoteDetector()
    {
        int tapId = NoteDetectorProcessor.NextTapId();
        NoteDetectorProcessor.EnsureTap(tapId);
        try
        {
            var block = new float[240 * 2];
            for (int pass = 0; pass < 60; pass++)
            {
                for (int frame = 0; frame < 240; frame++)
                {
                    float sample = 0.2f * MathF.Sin(2f * MathF.PI * 440f * (pass * 240 + frame) / 48000f);
                    block[frame * 2] = sample;
                    block[frame * 2 + 1] = sample;
                }

                NoteDetectorProcessor.WriteTap(tapId, block, 240);
            }

            return NoteDetectorProcessor.TryGetReading(tapId, out var reading) &&
                   reading.Midi == 69 &&
                   Math.Abs(reading.Cents) < 10f;
        }
        finally
        {
            NoteDetectorProcessor.RemoveTap(tapId);
        }
    }
    private static bool TestAutoTune()
    {
        using var tune = new AutoTuneProcessor();
        tune.Parameters.First(parameter => parameter.Name == "Scale").Set(0);
        tune.Parameters.First(parameter => parameter.Name == "Retune").Set(0);
        tune.Parameters.First(parameter => parameter.Name == "Strength").Set(100);
        tune.Parameters.First(parameter => parameter.Name == "Mix").Set(100);
        var block = new float[240 * 2];
        int crossings = 0;
        float previous = 0;
        for (int pass = 0; pass < 300; pass++)
        {
            for (int frame = 0; frame < 240; frame++)
            {
                float sample = 0.2f * MathF.Sin(2f * MathF.PI * 450f * (pass * 240 + frame) / 48000f);
                block[frame * 2] = sample;
                block[frame * 2 + 1] = sample;
            }

            tune.Process(block, 240);
            if (pass == 149)
            {
                Thread.Sleep(150);
            }

            if (pass < 150)
            {
                continue;
            }

            for (int sample = 0; sample < block.Length; sample += 2)
            {
                if (previous <= 0f && block[sample] > 0f)
                {
                    crossings++;
                }

                previous = block[sample];
            }
        }

        double hz = crossings / (150.0 * 240.0 / 48000.0);
        return hz > 435.0 && hz < 445.0;
    }

    private static bool TestImpulseRestore()
    {
        string path = Path.Combine(Path.GetTempPath(), "ruse-ir-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using (var writer = new WaveFileWriter(path, new WaveFormat(48000, 16, 1)))
            {
                var impulse = new byte[480 * 2];
                impulse[0] = 0x00;
                impulse[1] = 0x40;
                writer.Write(impulse, 0, impulse.Length);
            }

            var processor = new ConvolutionReverbProcessor();
            processor.LoadImpulseResponse(path);
            if (processor.ImpulseResponsePath != path)
            {
                return false;
            }

            var entry = PresetSerializer.SerializeProcessor(processor);
            var restored = PresetSerializer.CreateProcessor(entry) as IImpulseResponseProcessor;
            if (restored?.ImpulseResponsePath != path)
            {
                return false;
            }

            if (restored is not IAudioProcessor audio)
            {
                return false;
            }

            var block = new float[480 * 2];
            block[0] = 0.5f;
            block[1] = 0.5f;
            audio.Process(block, 480);
            return block.All(float.IsFinite);
        }
        catch
        {
            return false;
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    /// <summary>
    /// Exercises every registered modifier processor (including the NAudio.Effects
    /// suite): parameter round-trip, finite output while processing real audio,
    /// and a preset save/restore round-trip. Also reports per-effect CPU cost.
    /// </summary>
    public static EffectsTestResult TestEffects()
    {
        const int sampleRate = 48000;
        const int channels = 2;
        const int frames = 240; // matches the mixer pump
        const int blocks = sampleRate / frames * 5; // 5 seconds of audio

        const int expectedEffectCount = 67;
        string[] requiredIds =
        [
            GainProcessor.Id,
            HighPassProcessor.Id,
            CompressorProcessor.Id,
            "bandpass",
            "allpass",
            ParametricEqProcessor.Id,
            GraphicEqualizerProcessor.Id,
            MoogLadderProcessor.Id,
            AutowahProcessor.Id,
            FrequencyShifterProcessor.Id,
            VocoderProcessor.Id,
            StringResonatorProcessor.Id,
            FormantFilterProcessor.Id,
            ReverseDelayProcessor.Id,
            WavesetProcessor.Id,
            PhaseDistortionProcessor.Id,
            ConvolutionReverbProcessor.Id,
            PlateReverbProcessor.Id,
            RnnoiseProcessor.Id,
            StretchPitchProcessor.Id,
            DeepFilterNetProcessor.Id,
            SidechainDuckerProcessor.Id,
            ClipGuardProcessor.Id,
            HearingProfileProcessor.Id,
            AutoTuneProcessor.Id,
            AutoTuneExperimentalProcessor.Id,
            NoteDetectorProcessor.Id,
        ];

        var failures = new List<string>();
        var timings = new List<(string Name, double Ms)>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (AudioProcessorCatalog.All.Count != expectedEffectCount)
        {
            failures.Add($"catalog has {AudioProcessorCatalog.All.Count} effects, expected {expectedEffectCount}");
        }

        foreach (var descriptor in AudioProcessorCatalog.All)
        {
            if (!seenIds.Add(descriptor.TypeId))
            {
                failures.Add($"duplicate type id '{descriptor.TypeId}'");
            }

            var processor = descriptor.Create();
            if (processor.TypeId != descriptor.TypeId)
            {
                failures.Add($"{descriptor.DisplayName}: TypeId mismatch");
            }

            if (processor is not IParameterizedProcessor parameterized)
            {
                continue;
            }

            // --- metadata defaults match the live initial values ---
            foreach (var parameter in parameterized.Parameters)
            {
                float initial = parameter.Get();
                float tolerance = parameter.IsInteger
                    ? 0.51f
                    : Math.Max(1e-4f, (parameter.Max - parameter.Min) * 0.001f);
                if (Math.Abs(initial - parameter.Default) > tolerance)
                {
                    failures.Add(
                        $"{descriptor.DisplayName}/{parameter.Name}: default {parameter.Default:0.###} " +
                        $"but initial value {initial:0.###}");
                }
            }

            // --- parameter round-trip ---
            foreach (var parameter in parameterized.Parameters)
            {
                if (parameter.IsToggle)
                {
                    parameter.Set(1f);
                    if (parameter.Get() < 0.5f)
                    {
                        failures.Add($"{descriptor.DisplayName}/{parameter.Name}: toggle did not latch on");
                    }

                    parameter.Set(0f);
                    if (parameter.Get() >= 0.5f)
                    {
                        failures.Add($"{descriptor.DisplayName}/{parameter.Name}: toggle did not latch off");
                    }

                    continue;
                }

                if (parameter.Max <= parameter.Min)
                {
                    continue;
                }

                float mid = parameter.Min + (parameter.Max - parameter.Min) / 2f;
                if (parameter.IsInteger)
                {
                    mid = MathF.Round(mid);
                }

                parameter.Set(mid);
                float tolerance = parameter.IsInteger
                    ? 0.51f
                    : (parameter.Max - parameter.Min) * 0.02f + 1e-3f;
                if (Math.Abs(parameter.Get() - mid) > tolerance)
                {
                    failures.Add(
                        $"{descriptor.DisplayName}/{parameter.Name}: set {mid:0.###} read back {parameter.Get():0.###}");
                }
            }

            // --- process real audio and time it ---
            processor.Reset();
            var buffer = new float[frames * channels];
            var phase = 0.0;
            double sumSquares = 0;
            bool finite = true;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (int block = 0; block < blocks; block++)
            {
                for (int f = 0; f < frames; f++)
                {
                    float s = 0.25f * MathF.Sin((float)phase);
                    phase += 2 * Math.PI * 1000 / sampleRate;
                    buffer[f * channels] = s;
                    buffer[f * channels + 1] = s;
                }

                if (processor is ISidechainProcessor sidechain)
                {
                    sidechain.SetSidechain(buffer, frames);
                }

                processor.Process(buffer, frames);

                for (int i = 0; i < buffer.Length; i++)
                {
                    if (!float.IsFinite(buffer[i]))
                    {
                        finite = false;
                    }

                    sumSquares += (double)buffer[i] * buffer[i];
                }
            }

            clock.Stop();
            processor.Reset();

            double msPerBlock = clock.Elapsed.TotalMilliseconds / blocks;
            timings.Add((descriptor.DisplayName, msPerBlock));

            double budgetMs = EffectBudgetMs(descriptor.TypeId);
            if (msPerBlock > budgetMs)
            {
                failures.Add(
                    $"{descriptor.DisplayName}: {msPerBlock:0.000} ms per 5 ms block " +
                    $"(budget {budgetMs:0.0} ms)");
            }

            if (!finite)
            {
                failures.Add($"{descriptor.DisplayName}: produced non-finite samples");
                continue;
            }

            double rms = Math.Sqrt(sumSquares / ((double)blocks * frames * channels));
            if (rms > 8)
            {
                failures.Add($"{descriptor.DisplayName}: output ran away (RMS {rms:0.##})");
            }

            // --- preset round-trip ---
            var entry = PresetSerializer.SerializeProcessor(processor);
            var restored = PresetSerializer.CreateProcessor(entry);
            if (restored is not IParameterizedProcessor restoredParameters)
            {
                failures.Add($"{descriptor.DisplayName}: preset did not restore");
                continue;
            }

            foreach (var (name, value) in entry.Parameters)
            {
                var parameter = restoredParameters.Parameters.FirstOrDefault(p => p.Name == name);
                if (parameter == null)
                {
                    failures.Add($"{descriptor.DisplayName}/{name}: missing after restore");
                    continue;
                }

                if (Math.Abs(parameter.Get() - value) > (parameter.Max - parameter.Min) * 0.02f + 1e-3f)
                {
                    failures.Add(
                        $"{descriptor.DisplayName}/{name}: preset {value:0.###} restored {parameter.Get():0.###}");
                }
            }
        }

        foreach (string required in requiredIds)
        {
            if (!seenIds.Contains(required))
            {
                failures.Add($"required effect '{required}' is missing");
            }
        }

        var floatExtensible = new WaveFormatExtensible(
            48000, 32, 2, AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT, 32, 0);
        var pcmExtensible = new WaveFormatExtensible(
            48000, 16, 2, AudioMediaSubtypes.MEDIASUBTYPE_PCM, 16, 0);
        if (!SourceNode.IsFloatFormat(floatExtensible) || SourceNode.IsFloatFormat(pcmExtensible))
        {
            failures.Add("extensible float/PCM format detection failed");
        }

        if (!TestParametricEqResponse())
        {
            failures.Add("parametric EQ did not boost a 1 kHz tone");
        }

        if (!TestHearingProfile())
        {
            failures.Add("hearing profile did not apply per-ear gain, delay, limiting and loudness matching");
        }

        if (!TestAutoTune())
        {
            failures.Add("auto-tune did not correct a 450 Hz tone to A4");
        }
        if (!TestNoteDetector())
        {
            failures.Add("note detector did not identify a 440 Hz tone as A4");
        }
        if (!TestAutoTuneKey())
        {
            failures.Add("auto-tune did not follow the note detector key");
        }

        if (!TestClipGuardEffect())
        {
            failures.Add("clip guard effect did not limit");
        }

        if (!TestImpulseRestore())
        {
            failures.Add("convolution impulse response did not restore");
        }

        bool passed = failures.Count == 0;
        var slowest = timings.OrderByDescending(t => t.Ms).FirstOrDefault();
        string cost = slowest.Name == null
            ? string.Empty
            : $" Slowest: {slowest.Name} {slowest.Ms:0.00} ms per 5 ms block.";
        string summary = passed
            ? $"{timings.Count} effects OK (parameters round-trip, output finite, presets restore, CPU budgets).{cost}"
            : "Effects FAILED: " + string.Join("; ", failures);
        return new EffectsTestResult(passed, summary);
    }

    /// <summary>
    /// Per-block CPU budget for one effect. The default is deliberately loose
    /// enough for cheap effects and tight enough to catch accidental O(n)
    /// work; pitch/auto-tune/reverb/noise-suppression get extra headroom.
    /// </summary>
    private static double EffectBudgetMs(string typeId) => typeId switch
    {
        "pitch-shift" or "auto-tune" or "auto-tune-experimental" or
            "convolution-reverb" or "noise-suppression" or "multiband-compressor" or
            "room-reverb" or "plate-reverb" or "rnnoise" or "pitch-shift-stretch" or "deepfilternet" => 5.0,
        _ => 1.0,
    };

    public sealed record BenchResult(int Sources, int Outputs, double Seconds, long FramesMixed, double CpuMs, long AllocBytes);

    /// <summary>
    /// Runs the mixer for a fixed duration with several sources and reports
    /// throughput and CPU cost. Used to spot regressions and GC churn.
    /// </summary>
    public static BenchResult Benchmark(int sources, int outputs, double seconds)
    {
        sources = Math.Max(1, sources);
        outputs = Math.Max(1, outputs);

        var src = new SourceNode[sources];
        for (int i = 0; i < sources; i++)
        {
            src[i] = new SourceNode($"bench{i}", SourceKind.Application);
            // Pre-fill with a steady tone so the mix does real work.
            var tone = new float[4800 * 2];
            for (int s = 0; s < tone.Length; s++)
            {
                tone[s] = 0.2f * MathF.Sin(s * 0.05f);
            }

            src[i].WriteTestSamples(tone);
        }

        long framesMixed = 0;
        // Preallocated feed buffer — the harness must not allocate either, or it
        // would pollute the allocation measurement of the engine.
        var feed = new float[4800];
        Array.Fill(feed, 0.2f);

        var sinks = new OutputNode[outputs];
        for (int o = 0; o < outputs; o++)
        {
            var sink = OutputNode.CreateForTest((mix, length) =>
            {
                System.Threading.Interlocked.Add(ref framesMixed, length / 2);
            });

            for (int i = 0; i < sources; i++)
            {
                sink.Inputs.Add(new OutputNode.Route { Source = src[i], Gain = 1f });
            }

            sink.UnpacedTestSink = true;
            sink.RefreshRoutes();
            sink.Start();
            sinks[o] = sink;
        }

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
        { IsBackground = true, Name = "BenchFeed" };
        feeder.Start();

        long allocBefore = GC.GetTotalAllocatedBytes(precise: false);
        var cpuBefore = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;

        Thread.Sleep((int)(seconds * 1000));
        Volatile.Write(ref feedStop, 1);
        feeder.Join();


        var cpuAfter = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
        long allocAfter = GC.GetTotalAllocatedBytes(precise: false);

        for (int o = 0; o < outputs; o++)
        {
            sinks[o].Stop();
            sinks[o].Dispose();
        }

        for (int i = 0; i < sources; i++)
        {
            src[i].Dispose();
        }

        double cpuMs = (cpuAfter - cpuBefore).TotalMilliseconds;
        return new BenchResult(sources, outputs, seconds, framesMixed, cpuMs, allocAfter - allocBefore);
    }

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

        bool contained = hotPeak < 1f && hotPeak > 0.9f && guard.Engaged;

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
                        using WaveStream reader = info.Format is AudioFileFormat.Mp3 or AudioFileFormat.Flac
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
