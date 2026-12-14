using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NAudio.Wave;

namespace Ruse.App.Audio;

public static partial class LatencySelfTest
{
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
        var failures = new List<string>();

        try
        {
            int block = AudioEngineConfig.FramesForMs(2.5);
            int cushion = AudioEngineConfig.CushionFramesForMs(5.0);
            AudioEngineConfig.Configure(block, cushion, 1, 0);
            AudioEngineConfig.ElasticRing = true;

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

            // Flush the kernel's group-delay tail before comparing lengths.
            // The transparent kernel is twice as long as the balanced one, and
            // without the flush the output is legitimately a few frames short.
            var flush = new float[(converter.KernelTaps / 2) * 2];
            converter.Convert(flush, converted);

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
        }

        return new LowLatencyTestResult(false,
            "Low-latency profile FAILED: " + string.Join("; ", failures));
    }

    public sealed record ConverterTestResult(bool Passed, string Summary);

    /// <summary>
    /// Verifies FormatConverter: mono→stereo duplication, sample-rate length
    /// (44100→48000) and continuity of a sine wave across block boundaries.
    /// </summary>
    public static ConverterTestResult TestConverter()
    {
        var failures = new List<string>();

        // --- kernel selection: high-rate downsampling uses the transparent
        // profile; near-rate and upsampling keep the balanced kernel. ---
        {
            var upsampling = new FormatConverter(2, 44100);
            var highRate = new FormatConverter(2, 96000);
            var forcedBalanced = new FormatConverter(
                2, 96000, FormatConverter.TargetSampleRate, FormatConverterQuality.Balanced);
            if (upsampling.KernelTaps != FormatConverter.BalancedTaps ||
                highRate.KernelTaps != FormatConverter.TransparentTaps ||
                highRate.KernelPhases <= upsampling.KernelPhases ||
                forcedBalanced.KernelTaps != FormatConverter.BalancedTaps)
            {
                failures.Add(
                    $"kernel selection: 44.1k={upsampling.KernelTaps}, " +
                    $"96k={highRate.KernelTaps}/{highRate.KernelPhases}, " +
                    $"forced={forcedBalanced.KernelTaps}");
            }
        }

        // --- mono 48k → stereo 48k: each mono frame duplicated to L/R ---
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

        // --- stereo 44.1k → 48k: output length ≈ input * 48000/44100 ---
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

        // --- 5.1 (6ch) → stereo: first two channels kept ---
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
            float expectedLeft = (0.5f + 0.5f * 0.70710678f + 0.25f * 0.70710678f) * 0.70710678f;
            float expectedRight = (-0.5f + 0.5f * 0.70710678f - 0.25f * 0.70710678f) * 0.70710678f;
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
            float expectedLeft = (0.5f + 0.25f * 0.70710678f) * 0.70710678f;
            float expectedRight = (-0.5f - 0.25f * 0.70710678f) * 0.70710678f;
            if (output.Count != 2 ||
                Math.Abs(output[0] - expectedLeft) > 1e-4f ||
                Math.Abs(output[1] - expectedRight) > 1e-4f)
            {
                failures.Add("quad->stereo: downmix incorrect");
            }
        }

        // --- stereo 96k → 48k: half the frames, same pitch ---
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

        // --- drift mode activation/deactivation must not step ---
        {
            var conv = new FormatConverter(2, 48000);
            var output = new List<float>();
            const int blockFrames = 480;
            int global = 0;

            void Feed(int blocks)
            {
                for (int b = 0; b < blocks; b++)
                {
                    var block = new float[blockFrames * 2];
                    for (int f = 0; f < blockFrames; f++)
                    {
                        float sample = MathF.Sin(2f * MathF.PI * 1000f * global / 48000f);
                        block[f * 2] = sample;
                        block[f * 2 + 1] = sample;
                        global++;
                    }

                    conv.Convert(block, output);
                }
            }

            Feed(8);
            int beforeActivate = output.Count;
            conv.SetDriftPpm(10);
            Feed(4);
            float lastDirect = output[beforeActivate - 2];
            float firstResampled = output[beforeActivate];
            if (Math.Abs(firstResampled - lastDirect) > 1e-4f)
            {
                failures.Add(
                    $"drift activation stepped ({lastDirect:0.0000} -> {firstResampled:0.0000})");
            }

            int beforeDeactivate = output.Count;
            conv.SetDriftPpm(0);
            Feed(4);
            float lastResampled = output[beforeDeactivate - 2];
            float firstDirect = output[beforeDeactivate];
            if (Math.Abs(firstDirect - lastResampled) > 1e-4f)
            {
                failures.Add(
                    $"drift deactivation stepped ({lastResampled:0.0000} -> {firstDirect:0.0000})");
            }

            for (int i = 0; i < output.Count; i++)
            {
                if (!float.IsFinite(output[i]))
                {
                    failures.Add("drift mode transition produced a non-finite sample");
                    break;
                }
            }
        }

        bool passed = failures.Count == 0;
        string summary = passed
            ? "FormatConverter: all checks passed (mono→stereo, 44.1/96→48 kHz, 5.1→stereo, block continuity, ±1000 ppm drift, mode crossfade)."
            : "FormatConverter FAILED: " + string.Join("; ", failures);
        return new ConverterTestResult(passed, summary);
    }

    public sealed record ModifierTestResult(bool Passed, string Summary);

}