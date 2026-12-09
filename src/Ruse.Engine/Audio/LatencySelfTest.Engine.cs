using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NAudio.Wave;

namespace Ruse.App.Audio;

public static partial class LatencySelfTest
{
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

    public static bool TestParallelSendLiveUpdate()
    {
        var graph = new AudioGraph { AutoRun = false };
        var source = new SourceNode("parallel send live", SourceKind.Application);
        var modifier = new ModifierNode("parallel send live")
        {
            Parallel = true,
            Send = 1f,
        };
        modifier.Add(new GainProcessor { Gain = 0.5f });

        var output = graph.AddOutputForTest(static (_, _) => { });
        output.UseGraphEngine = true;
        graph.AddSource(source);
        graph.AddModifier(modifier);
        graph.ConnectSourceToModifier(source, modifier);
        graph.ConnectModifierToOutput(modifier, output);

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
        float wet = output.DrainEngineLevelForTest(240);

        graph.UpdateModifierSend(modifier, 0f);
        for (int i = 0; i < 8; i++)
        {
            source.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
            output.ClearEngineAudio();
        }

        source.WriteTestSamples(block);
        graph.RenderEngineOnceForTest();
        float dry = output.DrainEngineLevelForTest(240);

        graph.Dispose();
        return wet > dry * 1.2f;
    }

    public static bool TestOutputWaveBuffer()
    {
        var buffer = new OutputWaveBuffer(
            NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), 120);
        var payloadSamples = new float[240];
        Array.Fill(payloadSamples, 0.5f);
        var source = new byte[payloadSamples.Length * sizeof(float)];
        Buffer.BlockCopy(payloadSamples, 0, source, 0, source.Length);
        int written = buffer.Write(source, 0, source.Length);
        var destination = new byte[1920];
        int read = buffer.Read(destination, 0, destination.Length);
        var readSamples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(destination);
        bool payload = written == source.Length && read == destination.Length &&
                       readSamples.Length == 480;
        for (int i = 0; i < payloadSamples.Length && payload; i++)
        {
            payload = Math.Abs(readSamples[i] - payloadSamples[i]) < 1e-6f;
        }

        // The missing half fades from the last payload sample to silence
        // instead of ending in a hard step.
        bool faded = payload &&
                     Math.Abs(readSamples[payloadSamples.Length] - 0.5f) < 0.02f &&
                     Math.Abs(readSamples[^1]) < 1e-6f;
        for (int i = payloadSamples.Length + 2; i < readSamples.Length && faded; i += 2)
        {
            faded = Math.Abs(readSamples[i]) <= Math.Abs(readSamples[i - 2]) + 1e-6f;
        }

        bool starvation = buffer.StarvedBytes == 960 && buffer.StarvedReads == 1;
        buffer.Clear();

        // The pump waits for endpoint consumption instead of polling. An idle
        // queue must time out, and a real read must wake the wait.
        var waitBuffer = new OutputWaveBuffer(
            NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), 120);
        bool idleWait = !waitBuffer.WaitForConsumption(10);
        waitBuffer.Write(source, 0, source.Length);
        var reader = new Thread(() =>
        {
            Thread.Sleep(20);
            waitBuffer.Read(destination, 0, destination.Length);
        })
        { IsBackground = true, Name = "OutputWaveBufferWaitTest" };
        reader.Start();
        bool signalled = waitBuffer.WaitForConsumption(1000);
        reader.Join(1000);
        waitBuffer.Dispose();
        return payload && starvation && buffer.BufferedBytes == 0 && idleWait && signalled;
    }

    public static bool TestCaptureJitterBuffer()
    {
        const int framesPerPacket = 480; // 10 ms at 48 kHz
        const int blockFrames = 240;     // 5 ms engine block
        var source = new SourceNode("jitter buffer", SourceKind.Device)
        {
            CaptureBufferMs = SourceNode.LiveCaptureBufferMs,
        };

        try
        {
            using var subscription = source.Subscribe();
            var block = new float[blockFrames * 2];

            // The consumer must wait for the prefill instead of reading half a
            // block and fading the rest.
            source.WriteTestSamples(new float[framesPerPacket * 2]);
            if (subscription.Read(block) != 0)
            {
                return false;
            }

            source.WriteTestSamples(new float[framesPerPacket * 2]);
            if (subscription.Read(block) != block.Length)
            {
                return false;
            }

            // Steady state with 10 ms bursts and 5 ms reads: the jitter buffer
            // must absorb packet-centre timing without a single short read.
            int shortReads = 0;
            for (int packet = 0; packet < 20; packet++)
            {
                source.WriteTestSamples(new float[framesPerPacket * 2]);
                for (int b = 0; b < 2; b++)
                {
                    if (subscription.Read(block) != block.Length)
                    {
                        shortReads++;
                    }
                }
            }

            return shortReads == 0;
        }
        finally
        {
            source.Dispose();
        }
    }

    public static bool TestSubscriptionOverflowCounter()
    {
        using var source = new SourceNode("overflow counter", SourceKind.Tone);
        using var subscription = source.Subscribe();
        // Capacity is 192000 floats; one larger write must drop the tail and
        // report it instead of silently losing samples.
        subscription.Write(new float[200_000]);
        return subscription.OverflowedFrames > 0 &&
            source.OverflowedFrames == subscription.OverflowedFrames;
    }

    public static bool TestFileStartWindow()
    {
        using var graph = new AudioGraph { AutoRun = false };
        long first = graph.NextFileStartTimestamp();
        long second = graph.NextFileStartTimestamp();
        return first == second &&
            first > System.Diagnostics.Stopwatch.GetTimestamp();
    }

    public static bool TestCaptureBufferFloor()
    {
        // A manual target below the capture packet must be raised: otherwise
        // the consumer drains the ring before the next packet and fades every
        // packet boundary.
        bool oldManual = AudioEngineConfig.ManualCaptureBuffer;
        int oldBuffer = AudioEngineConfig.CaptureBufferMs;
        try
        {
            AudioEngineConfig.ManualCaptureBuffer = true;
            AudioEngineConfig.CaptureBufferMs = 5;
            using var source = new SourceNode("capture floor", SourceKind.Application);
            source.ApplyCaptureBufferPolicy(10.0);
            double floor = SourceNode.CaptureFloorMs(10.0);
            double blockMs = AudioEngineConfig.BlockFrames * 1000.0 /
                AudioEngineConfig.SampleRate;
            double expected = Math.Ceiling(Math.Max(15.0, 10.0 + blockMs));

            return source.CaptureBufferMs >= expected &&
                Math.Abs(floor - expected) < 0.01 &&
                SourceNode.CaptureFloorMs(2.5) > 2.5;
        }
        finally
        {
            AudioEngineConfig.ManualCaptureBuffer = oldManual;
            AudioEngineConfig.CaptureBufferMs = oldBuffer;
        }
    }

    public static bool TestRingFrameAlignment()
    {
        var ring = new FloatRingBuffer(1026, 2);
        ring.Write(new float[1022]);
        int written = ring.Write(new[] { 1000f, 2000f, 3000f, 4000f });
        ring.Skip(1022);
        var read = new float[2];
        int got = ring.Read(read);
        return written == 2 && got == 2 && read[0] == 1000f && read[1] == 2000f;
    }

    public static bool TestOutputWaveFrameAlignment()
    {
        var buffer = new OutputWaveBuffer(
            NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), 20);
        buffer.Write(new byte[7664]);
        int written = buffer.Write(new byte[16]);
        return written == 8;
    }

    public static bool TestSubscriptionResetReplacesRing()
    {
        using var source = new SourceNode("ring reset", SourceKind.Application);
        using var subscription = source.Subscribe();
        int frames = 4096;
        var oldBlock = new float[frames * 2];
        Array.Fill(oldBlock, 1f);
        subscription.Write(oldBlock);
        var read = new float[frames * 2];
        subscription.Read(read);
        subscription.Reset();
        var fresh = new float[frames * 2];
        Array.Fill(fresh, 0.25f);
        subscription.Write(fresh);

        int readFrames = subscription.Read(read) / 2;
        int probe = Math.Min(readFrames - 1, AudioEngineConfig.CrossfadeFrames + 10);
        return readFrames > probe &&
               Math.Abs(read[probe * 2] - 0.25f) < 0.001f;
    }

    public static bool TestElasticRestartReset()
    {
        using var output = OutputNode.CreateForTest(static (_, _) => { });
        output.ElasticTargetFrames = 512;
        output.ElasticUnderrunMark = 42;
        output.ElasticVersion = 7;
        output.Start();
        bool reset = output.ElasticTargetFrames == 0 &&
                     output.ElasticUnderrunMark == 0 &&
                     output.ElasticVersion == -1;
        output.Stop();
        return reset;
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

    public static bool TestGraphMutationCompileRace()
    {
        var graph = new AudioGraph { AutoRun = false };
        var source = new SourceNode("mutation race", SourceKind.Tone);
        source.SetTone(440f, ToneWaveform.Sine, -36f);
        var modifier = new ModifierNode("mutation race");
        modifier.Add(new GainProcessor());
        var output = OutputNode.CreateForTest(static (_, _) => { });
        output.EnableGraphEngine();

        graph.AddSource(source);
        graph.AddModifier(modifier);
        graph.AddOutputNode(output);
        graph.ConnectSourceToModifier(source, modifier);
        graph.ConnectModifierToOutput(modifier, output);

        source.Start();
        graph.StartEngine();
        output.Start();

        int errors = 0;
        var mutator = new Thread(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                try
                {
                    if ((i & 1) == 0)
                    {
                        graph.DisconnectSourceFromModifier(source, modifier);
                        graph.ConnectSourceToModifier(source, modifier);
                    }
                    else
                    {
                        graph.DisconnectModifierFromOutput(modifier, output);
                        graph.ConnectModifierToOutput(modifier, output);
                    }

                    graph.RefreshEngine();
                    graph.RefreshModifiers();
                    Thread.Sleep(1);
                }
                catch
                {
                    Interlocked.Increment(ref errors);
                    break;
                }
            }
        })
        { IsBackground = true, Name = "GraphMutationRaceTest" };

        mutator.Start();
        bool joined = mutator.Join(15000);
        graph.StopEngine();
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

            // Solo A's target group and settle the compiled cache before
            // changing membership. The reassignment alone must invalidate the
            // cache; no further group writes are allowed here.
            MixerGroupBus.SetSolo(soloGroup, false);
            MixerGroupBus.SetSolo(otherGroup, true);
            sourceA.WriteTestSamples(block);
            sourceB.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
            output.DrainEngineLevelForTest(240);

            sourceA.GroupKey = otherGroup;
            sourceA.WriteTestSamples(block);
            sourceB.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
            float movedGroupPeak = output.DrainEngineLevelForTest(240);

            return soloPeak > 0.1f && combinedPeak > soloPeak * 1.4f &&
                   directSoloPeak > 0.1f && directSoloPeak < combinedPeak * 0.75f &&
                   movedGroupPeak > combinedPeak * 0.75f;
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

        // A delay change crossfades instead of jumping. Let the 64-frame
        // crossfade finish, then the line must be a clean pass-through.
        delay.SetDelayFrames(0);
        var passThrough = new float[80 * 2];
        for (int frame = 0; frame < 80; frame++)
        {
            passThrough[frame * 2] = frame + 1;
            passThrough[frame * 2 + 1] = frame + 1;
        }

        delay.Process(passThrough, 2);
        int last = 79 * 2;
        return Math.Abs(passThrough[last] - 80f) < 1e-6 &&
               Math.Abs(passThrough[last + 1] - 80f) < 1e-6;
    }

    public static bool TestOutputDriftResampler()
    {
        var ring = new FloatRingBuffer(4096 * 2, 2);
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

    public static bool TestEngineBlockBoundaryFade()
    {
        var output = OutputNode.CreateForTest(static (_, _) => { });
        try
        {
            var previous = new float[240 * 2];
            Array.Fill(previous, 0.5f);
            output.SubmitEngineBlock(previous);

            var next = new float[240 * 2];
            output.SubmitEngineBlock(next, fadeFromPrevious: true);

            var discard = new float[240 * 2];
            var read = new float[240 * 2];
            if (output.ReadOfflineBlock(discard) != discard.Length ||
                output.ReadOfflineBlock(read) != read.Length)
            {
                return false;
            }

            int fadeFrames = Math.Min(240, AudioEngineConfig.CrossfadeFrames);
            float middle = read[(Math.Max(1, fadeFrames) / 2) * 2];
            return Math.Abs(read[0] - 0.5f) < 1e-4f &&
                   Math.Abs(read[1] - 0.5f) < 1e-4f &&
                   middle > 0.15f && middle < 0.35f &&
                   Math.Abs(read[^2]) < 1e-3f &&
                   Math.Abs(read[^1]) < 1e-3f;
        }
        finally
        {
            output.Dispose();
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
            outputA.ClearEngineAudio();
            outputB.ClearEngineAudio();
            source.WriteTestSamples(block);
            graph.RenderEngineOnceForTest();
            float levelBFaded = outputB.DrainEngineLevelForTest(240);
            return levelA > 0.1f && levelB < levelA * 0.75f && levelBFaded == 0f;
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


}