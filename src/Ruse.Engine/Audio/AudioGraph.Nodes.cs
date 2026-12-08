using NAudio.CoreAudioApi;

namespace Ruse.App.Audio;

public sealed partial class AudioGraph : IDisposable
{
    public OutputNode AddOutput(MMDevice device)
    {
        var node = new OutputNode(device);
        WithEngineLock(() => Outputs.Add(node));
        return node;
    }

    /// <summary>Creates a device-less output that pushes mixed frames to a sink (tests/benchmarks).</summary>
    public OutputNode AddOutputForTest(Action<float[], int> sink)
    {
        var node = OutputNode.CreateForTest(sink);
        WithEngineLock(() => Outputs.Add(node));
        return node;
    }

    /// <summary>Adds an output that records the mix to an audio file.</summary>
    public OutputNode AddOutputForFile(string path, AudioFileFormat format)
    {
        var node = OutputNode.CreateForFile(path, format);
        WithEngineLock(() => Outputs.Add(node));
        return node;
    }

    /// <summary>Adds an existing output node, invalidating the renderer if asked.</summary>
    public void AddOutputNode(OutputNode node, bool invalidate = false)
    {
        WithEngineLock(() =>
        {
            if (Outputs.Contains(node))
            {
                return;
            }

            Outputs.Add(node);
            if (invalidate)
            {
                InvalidateEngine();
            }
        });
    }

    public void RemoveOutput(OutputNode node, bool invalidateEngine = true)
    {
        bool removed = false;
        WithEngineLock(() =>
        {
            removed = Outputs.Remove(node);
            _directLinks.Remove(node);
            foreach (var modifier in Modifiers)
            {
                modifier.Outputs.Remove(node);
            }

            // Compile without the output before disposing it, so the renderer
            // can never call into a disposed endpoint.
            if (removed && invalidateEngine)
            {
                InvalidateEngine(node.Dispose);
            }
        });

        if (!removed || !invalidateEngine)
        {
            node.Dispose();
        }
    }

    public void AddSource(SourceNode source)
    {
        WithEngineLock(() => Sources.Add(source));
    }

    public void AddModifier(ModifierNode modifier)
    {
        WithEngineLock(() => Modifiers.Add(modifier));
    }

    public void RemoveModifier(ModifierNode modifier, bool invalidateEngine = true)
    {
        WithEngineLock(() =>
        {
            RetireCurrent(modifier.Dispose);
            modifier.Inputs.Clear();
            modifier.Outputs.Clear();
            Modifiers.Remove(modifier);

            // Drop dangling references so removed nodes can be collected.
            foreach (var other in Modifiers)
            {
                other.Next.Remove(modifier);
                other.SidechainModifiers.Remove(modifier);
                other.SidechainModifierSettings.Remove(modifier);
            }

            // Rebuild every output: the routes that only existed because this
            // modifier reached them are gone for good. An unconnected modifier
            // is absent from the compiled graph, so rebuilding would only reset
            // the running renderer and cause an audible click.
            if (invalidateEngine)
            {
                foreach (var output in Outputs)
                {
                    SyncOutputRoutes(output);
                }

                InvalidateEngine();
            }
        });
    }

    /// <summary>Starts a source's capture thread if it is not already running.</summary>
    public void EnsureRunning(SourceNode source)
    {
        if (!AutoRun || source.IsRunning)
        {
            return;
        }

        if (source.Kind == SourceKind.File)
        {
            if (!FileAutoplay)
            {
                return;
            }

            source.StartAt(NextFileStartTimestamp());
        }
        else
        {
            source.Start();
        }

        StartEngine();
    }

    /// <summary>Starts an output's render thread if it is not already running.</summary>
    public void EnsureRunning(OutputNode output)
    {
        if (!AutoRun || output.IsRunning || !output.AutoStart)
        {
            return;
        }

        if (output.IsFileRecorder && output.RecorderMode != RecorderMode.On)
        {
            return;
        }

        output.Start();
        StartEngine();
    }

    public void RemoveSource(SourceNode source, bool invalidateEngine = true)
    {
        WithEngineLock(() =>
        {
            RetireCurrent(source.Dispose);
            foreach (var output in Outputs)
            {
                if (_directLinks.TryGetValue(output, out var links))
                {
                    links.Remove(source);
                }
            }

            foreach (var modifier in Modifiers)
            {
                modifier.Inputs.Remove(source);
                modifier.SidechainInputs.Remove(source);
                modifier.SidechainSourceSettings.Remove(source);
            }

            Sources.Remove(source);

            if (invalidateEngine)
            {
                foreach (var output in Outputs)
                {
                    SyncOutputRoutes(output);
                }

                InvalidateEngine();
            }
        });
    }
}
