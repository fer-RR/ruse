using System.Text;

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
        Check(AsioBufferPolicy.Choose(descriptor, 0) == 128, "buffer default", notes, ref ok);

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
            Thread.Sleep((int)Math.Clamp(seconds * 1000, 250, 30_000));
            underruns = (int)output.Underruns;
            latency = output.EstimatedLatencyMs;
            granted = output.AsioBufferFrames;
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
            .Append(", estimated latency ").Append(latency.ToString("0.0")).Append(" ms.");
        return report.ToString();
    }
}
