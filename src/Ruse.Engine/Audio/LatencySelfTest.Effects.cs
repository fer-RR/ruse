using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NAudio.Wave;

namespace Ruse.App.Audio;

public static partial class LatencySelfTest
{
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

    public static bool TestNativePassthroughMultichannel()
    {
        const int channels = 6;
        const int sampleRate = 48000;
        const int frames = 2048;
        var source = new SourceNode("native-5.1-test", SourceKind.Application);
        source.SetTestNativeFormat(
            channels,
            sampleRate,
            (uint)(AudioChannelRole.FrontLeft | AudioChannelRole.FrontRight |
                   AudioChannelRole.FrontCenter | AudioChannelRole.LowFrequency |
                   AudioChannelRole.BackLeft | AudioChannelRole.BackRight));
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
                input[i] = ((i % channels) + 1) * 0.05f +
                           ((float)Math.Sin(i * 0.013) * 0.01f);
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

    private static bool TestDoppler()
    {
        const int sampleRate = 48000;
        const int channels = 2;
        const int frames = 240;
        const float frequency = 1000f;
        var processor = new DopplerProcessor();
        SetParameter(processor, "Speed", 120f);
        SetParameter(processor, "Closest", 2f);
        SetParameter(processor, "Doppler", 100f);
        SetParameter(processor, "Level", 0f);
        SetParameter(processor, "Mix", 100f);
        SetParameter(processor, "Width", 0f);
        SetParameter(processor, "Elevation", 8f);
        SetParameter(processor, "Air absorption", 25f);
        SetParameter(processor, "Loop", 0f);
        processor.Reset();

        var buffer = new float[frames * channels];
        double phase = 0;
        int approachCrossings = 0;
        int recedeCrossings = 0;
        int frameIndex = 0;
        for (int block = 0; block < sampleRate / frames * 2; block++)
        {
            for (int frame = 0; frame < frames; frame++)
            {
                float sample = 0.4f * MathF.Sin((float)phase);
                phase += 2 * Math.PI * frequency / sampleRate;
                buffer[frame * channels] = sample;
                buffer[frame * channels + 1] = sample;
            }

            processor.Process(buffer, frames);

            for (int frame = 0; frame < frames; frame++, frameIndex++)
            {
                float sample = buffer[frame * channels];
                if (frame > 0 && frameIndex > 0)
                {
                    float previous = buffer[(frame - 1) * channels];
                    bool rising = previous <= 0f && sample > 0f;
                    if (rising && frameIndex is > 4320 and < 9120) approachCrossings++;
                    if (rising && frameIndex is > 12480 and < 17280) recedeCrossings++;
                }
            }
        }

        processor.Reset();
        // The pass geometry compresses the approaching signal and stretches the
        // receding one; with the windows above the approach must have more
        // zero crossings for the same source tone.
        return approachCrossings > recedeCrossings * 1.15 && recedeCrossings > 0;
    }

    private static bool TestDopplerAirAbsorption()
    {
        static double Energy(float frequency, float absorption)
        {
            const int sampleRate = 48000;
            const int channels = 2;
            const int frames = 240;
            var processor = new DopplerProcessor();
            SetParameter(processor, "Speed", 40f);
            SetParameter(processor, "Closest", 2f);
            SetParameter(processor, "Doppler", 100f);
            SetParameter(processor, "Level", 0f);
            SetParameter(processor, "Mix", 100f);
            SetParameter(processor, "Width", 0f);
            SetParameter(processor, "Elevation", 0f);
            SetParameter(processor, "Air absorption", absorption);
            SetParameter(processor, "Loop", 0f);
            processor.Reset();

            var buffer = new float[frames * channels];
            double phase = 0;
            double energy = 0;
            for (int block = 0; block < 40; block++)
            {
                for (int frame = 0; frame < frames; frame++)
                {
                    float sample = 0.4f * MathF.Sin((float)phase);
                    phase += 2 * Math.PI * frequency / sampleRate;
                    buffer[frame * channels] = sample;
                    buffer[frame * channels + 1] = sample;
                }

                processor.Process(buffer, frames);
                for (int frame = 0; frame < frames; frame++)
                {
                    float sample = buffer[frame * channels];
                    energy += sample * sample;
                }
            }

            processor.Reset();
            return energy;
        }

        double dryHigh = Energy(6000f, 0f);
        double wetHigh = Energy(6000f, 100f);
        double dryLow = Energy(300f, 0f);
        double wetLow = Energy(300f, 100f);
        return dryHigh > 0 && dryLow > 0 &&
            wetHigh < dryHigh * 0.8 &&
            wetLow > dryLow * 0.5;
    }

    private static bool TestDoppler3D()
    {
        const int sampleRate = 48000;
        const int channels = 2;
        const int frames = 240;
        const float frequency = 1000f;
        var processor = new DopplerProcessor();
        SetParameter(processor, "Mode", 1f);
        SetParameter(processor, "Position X", -10f);
        SetParameter(processor, "Position Y", 0f);
        SetParameter(processor, "Position Z", 0f);
        SetParameter(processor, "Velocity X", 80f);
        SetParameter(processor, "Velocity Y", 0f);
        SetParameter(processor, "Velocity Z", 0f);
        SetParameter(processor, "Doppler", 100f);
        SetParameter(processor, "Level", 0f);
        SetParameter(processor, "Mix", 100f);
        SetParameter(processor, "Width", 0f);
        SetParameter(processor, "Air absorption", 0f);
        processor.Reset();

        var buffer = new float[frames * channels];
        double phase = 0;
        int approachCrossings = 0;
        int recedeCrossings = 0;
        int frameIndex = 0;
        for (int block = 0; block < sampleRate / frames; block++)
        {
            for (int frame = 0; frame < frames; frame++)
            {
                float sample = 0.4f * MathF.Sin((float)phase);
                phase += 2 * Math.PI * frequency / sampleRate;
                buffer[frame * channels] = sample;
                buffer[frame * channels + 1] = sample;
            }

            processor.Process(buffer, frames);
            for (int frame = 0; frame < frames; frame++, frameIndex++)
            {
                float sample = buffer[frame * channels];
                if (frame > 0 && frameIndex > 0)
                {
                    float previous = buffer[(frame - 1) * channels];
                    bool rising = previous <= 0f && sample > 0f;
                    if (rising && frameIndex is > 2000 and < 5500) approachCrossings++;
                    if (rising && frameIndex is > 7000 and < 10500) recedeCrossings++;
                }
            }
        }

        processor.Reset();
        return approachCrossings > recedeCrossings * 1.05 && recedeCrossings > 0;
    }

    private static bool TestCompressorClickFree()
    {
        const int sampleRate = 48000;
        const int channels = 2;
        const int frames = 240;
        var compressor = new CompressorProcessor();
        SetParameter(compressor, "Threshold", 0f);
        SetParameter(compressor, "Ratio", 4f);
        SetParameter(compressor, "Knee", 6f);
        SetParameter(compressor, "Lookahead", 0f);
        SetParameter(compressor, "Mix", 1f);
        compressor.Reset();

        var buffer = new float[frames * channels];
        double phase = 0;
        float previous = 0;
        double maxDelta = 0;
        int frameIndex = 0;
        for (int block = 0; block < 200; block++)
        {
            if (block == 100)
            {
                SetParameter(compressor, "Lookahead", 10f);
            }

            for (int frame = 0; frame < frames; frame++)
            {
                float sample = 0.35f * MathF.Sin((float)phase);
                phase += 2 * Math.PI * 440 / sampleRate;
                buffer[frame * channels] = sample;
                buffer[frame * channels + 1] = sample;
            }

            compressor.Process(buffer, frames);

            for (int frame = 0; frame < frames; frame++, frameIndex++)
            {
                if (frameIndex < 4800) continue;
                float sample = buffer[frame * channels];
                if (frameIndex > 4800)
                {
                    maxDelta = Math.Max(maxDelta, Math.Abs(sample - previous));
                }

                previous = sample;
            }
        }

        compressor.Reset();
        // A 440 Hz, 0.35-amplitude sine has a natural per-sample max delta of
        // about 0.020. The old discrete lookahead jump produced ~0.098.
        return maxDelta < 0.04;
    }

    private static void SetParameter(IAudioProcessor processor, string name, float value)
    {
        if (processor is IParameterizedProcessor parameterized)
        {
            parameterized.Parameters.FirstOrDefault(parameter => parameter.Name == name)?.Set(value);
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

        const int expectedEffectCount = 74;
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
            DopplerProcessor.Id,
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
            SpringReverbProcessor.Id,
            LeslieRotaryProcessor.Id,
            TapeSaturationProcessor.Id,
            GranularDelayProcessor.Id,
            DynamicEqProcessor.Id,
            HarmonizerProcessor.Id,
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

        if (!TestDoppler())
        {
            failures.Add("doppler did not pitch-shift the approach and recede directions");
        }

        if (!TestDopplerAirAbsorption())
        {
            failures.Add("doppler air absorption did not attenuate highs more than lows");
        }

        if (!TestDoppler3D())
        {
            failures.Add("doppler 3D movement did not pitch-shift the approach and recede directions");
        }

        if (!TestCompressorClickFree())
        {
            failures.Add("compressor produced a click when lookahead changed");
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
        "pitch-shift" or "auto-tune" or "auto-tune-experimental" or "harmonizer" or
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

}