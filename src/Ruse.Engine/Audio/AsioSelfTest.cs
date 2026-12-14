using System.Text;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>
/// Headless ASIO check used by <c>--asio-test</c>. With no driver installed it
/// reports a skip instead of failing, so the regression suite stays portable.
/// With a driver it opens a real output, plays a quiet tone and reports the
/// granted buffer, latency and underruns.
/// </summary>
public static class AsioSelfTest
{
    /// <summary>Pure surface checks that do not need a driver.</summary>
    public static (bool Ok, string Summary) TestSurface()
    {
        var notes = new List<string>();
        bool ok = true;

        static void Check(bool condition, string name, List<string> notes, ref bool ok)
        {
            if (!condition)
            {
                ok = false;
                notes.Add(name);
            }
        }

        string id = AsioIds.For("Test Driver");
        Check(id == "asio:Test Driver", "id format", notes, ref ok);
        Check(AsioIds.IsAsio(id), "id prefix", notes, ref ok);
        Check(!AsioIds.IsAsio("speaker-id"), "id negative", notes, ref ok);
        Check(AsioIds.NameFromId(id) == "Test Driver", "id round-trip", notes, ref ok);
        Check(AsioIds.IsAsio("ASIO:Test Driver"), "id case-insensitive", notes, ref ok);

        var descriptor = new AsioDriverDescriptor
        {
            Name = "policy",
            BufferMinSize = 64,
            BufferMaxSize = 1024,
            BufferPreferredSize = 256,
            BufferGranularity = 64,
            Supports48k = true,
            OutputChannels = 2,
        };
        Check(AsioBufferPolicy.Choose(descriptor, 128) == 128, "buffer 128", notes, ref ok);
        Check(AsioBufferPolicy.Choose(descriptor, 32) == 64, "buffer min clamp", notes, ref ok);
        Check(AsioBufferPolicy.Choose(descriptor, 5000) == 1024, "buffer max clamp", notes, ref ok);
        Check(AsioBufferPolicy.Choose(descriptor, 100) == 128, "buffer granularity", notes, ref ok);
        Check(AsioBufferPolicy.Choose(descriptor, 0) == AsioBufferPolicy.DefaultRequestedFrames,
            "buffer default", notes, ref ok);
        Check(AsioBufferPolicy.EngineTargetFrames(128) == 256, "engine target two buffers", notes, ref ok);
        Check(AsioBufferPolicy.EngineTargetFrames(0) == 2, "engine target guard", notes, ref ok);

        var powerOfTwo = new AsioDriverDescriptor
        {
            Name = "policy-pow2",
            BufferMinSize = 64,
            BufferMaxSize = 2048,
            BufferPreferredSize = 256,
            BufferGranularity = -1,
            Supports48k = true,
            OutputChannels = 2,
        };
        Check(AsioBufferPolicy.Choose(powerOfTwo, 100) == 128, "buffer power-of-two", notes, ref ok);
        Check(AsioBufferPolicy.Choose(powerOfTwo, 300) == 256, "buffer power-of-two 300", notes, ref ok);
        var oddMinimum = new AsioDriverDescriptor
        {
            Name = "policy-pow2-odd",
            BufferMinSize = 48,
            BufferMaxSize = 1536,
            BufferPreferredSize = 192,
            BufferGranularity = -1,
            Supports48k = true,
            OutputChannels = 2,
        };
        Check(AsioBufferPolicy.Choose(oddMinimum, 100) == 96, "buffer power-of-two min base", notes, ref ok);
        Check(AsioBufferPolicy.Choose(oddMinimum, 300) == 384, "buffer power-of-two min base 300", notes, ref ok);
        var narrowGrid = new AsioDriverDescriptor
        {
            Name = "policy-grid",
            BufferMinSize = 100,
            BufferMaxSize = 120,
            BufferPreferredSize = 100,
            BufferGranularity = 64,
            Supports48k = true,
            OutputChannels = 2,
        };
        Check(AsioBufferPolicy.Choose(narrowGrid, 100) == 100, "buffer grid below min", notes, ref ok);
        var grid = new AsioDriverDescriptor
        {
            Name = "policy-grid2",
            BufferMinSize = 100,
            BufferMaxSize = 1000,
            BufferPreferredSize = 100,
            BufferGranularity = 64,
            Supports48k = true,
            OutputChannels = 2,
        };
        Check(AsioBufferPolicy.Choose(grid, 100) == 128, "buffer grid first step", notes, ref ok);

        Check(AsioChannelMap.Outputs(descriptor).Length == 2, "channel outputs stereo", notes, ref ok);
        Check(AsioChannelMap.Inputs(descriptor).Length == 0, "channel inputs none", notes, ref ok);
        var monoDescriptor = new AsioDriverDescriptor { InputChannels = 1, OutputChannels = 1 };
        Check(AsioChannelMap.Inputs(monoDescriptor).SequenceEqual(new[] { 0 }), "channel mono input", notes, ref ok);
        Check(AsioChannelMap.Outputs(monoDescriptor).Length == 0, "channel mono output rejected", notes, ref ok);
        var stereoDescriptor = new AsioDriverDescriptor { InputChannels = 8, OutputChannels = 8 };
        Check(AsioChannelMap.Inputs(stereoDescriptor).SequenceEqual(new[] { 0, 1, 2, 3, 4, 5, 6, 7 }),
            "channel multichannel input", notes, ref ok);
        var quadDescriptor = new AsioDriverDescriptor { InputChannels = 4, OutputChannels = 2 };
        Check(AsioChannelMap.Inputs(quadDescriptor).SequenceEqual(new[] { 0, 1, 2, 3 }),
            "channel quad input", notes, ref ok);

        // The planar copy path used by the ASIO callback, without a driver.
        var node = OutputNode.CreateForAsio("surface-test", "ASIO surface");
        try
        {
            var block = new float[240 * 2];
            block[0] = 0.25f;
            block[1] = -0.25f;
            node.SubmitEngineBlock(block);
            var planar = new float[240 * 2];
            node.ReadDirectInto(planar);
            Check(Math.Abs(planar[0] - 0.25f) < 1e-6f &&
                  Math.Abs(planar[1] + 0.25f) < 1e-6f,
                "planar callback copy", notes, ref ok);
        }
        finally
        {
            node.Dispose();
        }

        // Fake-session lifecycle: buffer retry, reset, duplex input, teardown.
        var fakeDescriptor = new AsioDriverDescriptor
        {
            Name = "Fake ASIO",
            OutputChannels = 2,
            InputChannels = 2,
            SampleRate = 48000,
            BufferMinSize = 128,
            BufferMaxSize = 512,
            BufferPreferredSize = 256,
            BufferGranularity = 1,
            Supports48k = true,
        };
        var fake = new FakeAsioSession { Frames = 256 };
        var fakeRunner = AsioRunner.CreateForTest(fakeDescriptor, _ => fake);
        var fakeNode = OutputNode.CreateForAsio("Fake ASIO", "Fake ASIO");
        try
        {
            var info = fakeRunner.EnsureOutput(new AsioOutputSink(fakeNode));
            Check(info.FramesPerBuffer == 256 && info.InputChannels == 0 &&
                  fake.ConfigureCount == 1 && fake.StartCount == 1,
                "fake output-only start", notes, ref ok);

            var inputInfo = fakeRunner.EnsureInput();
            Check(fakeRunner.Input != null && inputInfo.InputChannels == 2 &&
                  fake.ConfigureCount == 2 && fake.StartCount == 2,
                "fake duplex reopen", notes, ref ok);

            fake.RaiseReset();
            AsioThread.Invoke(() => { });
            Check(fake.ReinitializeCount == 1 && fake.StartCount == 3,
                "fake driver reset", notes, ref ok);

            fake.RaiseResync();
            Check(fakeRunner.Input!.ConsumeResetRequest(),
                "fake resync input reset", notes, ref ok);
            fake.RaiseLatency();
        }
        finally
        {
            fakeRunner.Dispose();
            fakeNode.Dispose();
        }

        Check(fake.DisposeCount >= 2 && fake.StopCount >= 1,
            "fake session teardown", notes, ref ok);

        var retrySessions = new List<FakeAsioSession>();
        FakeAsioSession RetryFactory(string _)
        {
            bool first = retrySessions.Count == 0;
            var session = new FakeAsioSession
            {
                Frames = first ? 256 : 192,
                ThrowRangeOnce = first,
                RangeMin = 192,
            };
            retrySessions.Add(session);
            return session;
        }

        var retryRunner = AsioRunner.CreateForTest(fakeDescriptor, RetryFactory);
        var retryNode = OutputNode.CreateForAsio("Fake ASIO retry", "Fake ASIO retry");
        try
        {
            var retryInfo = retryRunner.EnsureOutput(new AsioOutputSink(retryNode));
            Check(retrySessions.Count == 2 &&
                  retrySessions[0].DisposeCount == 1 &&
                  retrySessions[1].StartCount == 1 &&
                  retryInfo.FramesPerBuffer == 192,
                "fake buffer retry", notes, ref ok);
        }
        finally
        {
            retryRunner.Dispose();
            retryNode.Dispose();
        }

        return (ok, ok ? "ASIO surface OK" : "ASIO surface failed: " + string.Join(", ", notes));
    }

    public static string Run(double seconds = 2.0)
    {
        var (surfaceOk, surface) = TestSurface();
        if (!surfaceOk)
        {
            return surface;
        }

        var drivers = AsioCatalog.Discover(refresh: true);
        if (drivers.Count == 0)
        {
            return "No ASIO drivers installed; skipped.";
        }

        var report = new StringBuilder();
        report.Append(surface).Append(". ");
        foreach (var driver in drivers)
        {
            report.Append(driver.Name).Append(": ");
            if (driver.Error != null)
            {
                report.Append("unavailable (").Append(driver.Error).Append("). ");
                continue;
            }

            report.Append(driver.OutputChannels).Append(" out / ")
                .Append(driver.InputChannels).Append(" in, ")
                .Append(driver.SampleRate).Append(" Hz, buffer ")
                .Append(driver.BufferMinSize).Append('-')
                .Append(driver.BufferMaxSize)
                .Append(" (preferred ").Append(driver.BufferPreferredSize)
                .Append(", granularity ").Append(driver.BufferGranularity)
                .Append("), latency in/out ")
                .Append(driver.InputLatencySamples).Append('/')
                .Append(driver.OutputLatencySamples).Append(" frames. ");
        }

        AsioDriverDescriptor? usable = drivers.FirstOrDefault(driver => driver.CanOutput);
        if (usable == null)
        {
            return report.Append("No usable 48 kHz ASIO output; catalog only.").ToString();
        }

        int oldBlock = AudioEngineConfig.BlockFrames;
        int oldCushion = AudioEngineConfig.EngineCushionFrames;
        int oldPeriods = AudioEngineConfig.OutputBufferPeriods;
        int oldManual = AudioEngineConfig.OutputBufferManualMs;
        int buffer = AsioBufferPolicy.Choose(usable, AsioBufferPolicy.DefaultRequestedFrames);
        if (buffer >= AudioEngineConfig.MinBlockFrames &&
            buffer <= AudioEngineConfig.MaxBlockFrames)
        {
            AudioEngineConfig.Configure(buffer, buffer, oldPeriods, oldManual);
        }

        int underruns = 0;
        double latency = 0;
        int granted = 0;
        long trimEvents = 0;
        long trimmedFrames = 0;
        bool running = false;
        try
        {
            using var graph = new AudioGraph { AutoRun = false };
            var source = new SourceNode("ASIO test", SourceKind.Tone);
            source.SetTone(1000, ToneWaveform.Sine, -40);
            var output = OutputNode.CreateForAsio(usable.Name, usable.Name);
            output.AsioAlignedBlockFrames = buffer;
            graph.AddSource(source);
            graph.AddOutputNode(output);
            graph.Connect(source, output);

            // Match the app: the renderer is already running when the device
            // starts, so the first callback is not counted as an underrun.
            graph.StartEngine();
            output.Start();
            source.Start();
            running = output.IsRunning;
            // Allow long hardware soaks; the command-line caller controls the
            // duration and the default remains short.
            Thread.Sleep((int)Math.Clamp(seconds * 1000, 250, 600_000));
            underruns = (int)output.Underruns;
            latency = output.EstimatedLatencyMs;
            granted = output.AsioBufferFrames;
            trimEvents = output.DirectTrimEvents;
            trimmedFrames = output.DirectTrimmedFrames;
            output.Stop();
            source.Stop();
            graph.StopEngine();
        }
        catch (Exception ex)
        {
            return report.Append("Playback FAILED: ").Append(ex.Message).ToString();
        }
        finally
        {
            AudioEngineConfig.Configure(oldBlock, oldCushion, oldPeriods, oldManual);
        }

        report.Append("Played ").Append(seconds.ToString("0.0")).Append(" s: ")
            .Append(running ? "running" : "not running")
            .Append(", ").Append(granted).Append(" frames (")
            .Append((granted * 1000.0 / 48000).ToString("0.00")).Append(" ms)")
            .Append(", underruns ").Append(underruns)
            .Append(", direct trims ").Append(trimEvents)
            .Append(" (").Append(trimmedFrames).Append(" frames)")
            .Append(", estimated latency ").Append(latency.ToString("0.0")).Append(" ms.");
        return report.ToString();
    }
}
