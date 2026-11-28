using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NAudio.Wave;

namespace Ruse.App.Audio;

public static partial class LatencySelfTest
{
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

}