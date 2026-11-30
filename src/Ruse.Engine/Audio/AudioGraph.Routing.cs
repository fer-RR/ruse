using NAudio.CoreAudioApi;

namespace Ruse.App.Audio;

public sealed partial class AudioGraph : IDisposable
{
    /// <summary>
    /// Points each source converter at its device clock when the source reaches
    /// exactly one real output. Fan-out sources keep the shared clock fallback.
    /// </summary>
    public void UpdateSourceClocks()
    {
        WithEngineLock(() =>
        {
            var targets = new Dictionary<SourceNode, List<OutputNode>>();
            var needsResampler = new Dictionary<OutputNode, bool>();

            foreach (var source in Sources)
            {
                var list = new List<OutputNode>();
                foreach (var output in Outputs)
                {
                    if (output.IsFileRecorder || output.IsNetworkOutput || output.IsNativePassthrough)
                    {
                        continue;
                    }

                    if (DirectlyConnected(source, output) || ReachesThroughModifier(source, output))
                    {
                        list.Add(output);
                    }
                }

                targets[source] = list;
                if (list.Count > 1)
                {
                    foreach (var output in list)
                    {
                        needsResampler[output] = true;
                    }
                }
            }

            foreach (var source in Sources)
            {
                var list = targets[source];
                bool coveredByOutputResampler = list.Any(output => needsResampler.TryGetValue(output, out bool needed) && needed);
                source.SetOutputClockPpm(
                    list.Count == 1 && !coveredByOutputResampler && list[0].ClockPpmReady
                        ? list[0].ClockPpm
                        : 0.0);
            }

            foreach (var output in Outputs)
            {
                output.SetOutputClockResampler(needsResampler.TryGetValue(output, out bool needed) && needed);
            }
        });
    }

    public void Connect(SourceNode source, OutputNode output, float gain = 1.0f)
    {
        WithEngineLock(() =>
        {
            if (!_directLinks.TryGetValue(output, out var links))
            {
                links = new HashSet<SourceNode>();
                _directLinks[output] = links;
            }

            links.Add(source);

            // Keep the existing route object when there is one, so per-route
            // gain and effect state survive a re-connect.
            var route = output.Inputs.FirstOrDefault(r => r.Source == source);
            if (route == null)
            {
                output.Inputs.Add(new OutputNode.Route { Source = source, Gain = gain });
            }

            RebuildRouteProcessors(output);
        });

        // Auto-run: start the output first so capture does not build a
        // permanent backlog while the endpoint is still initializing.
        EnsureRunning(output);
        EnsureRunning(source);
    }

    public void Disconnect(SourceNode source, OutputNode output)
    {
        WithEngineLock(() =>
        {
            if (_directLinks.TryGetValue(output, out var links))
            {
                links.Remove(source);
            }

            SyncOutputRoutes(output);
        });
    }

    /// <summary>
    /// Recomputes which sources reach an output. A source belongs to the output
    /// when it is wired straight to it, or when it reaches it through a chain of
    /// modifiers. Anything else is removed, so unplugging or deleting a node
    /// actually stops the audio it was carrying.
    /// </summary>
    public void SyncOutputRoutes(OutputNode output)
    {
        WithEngineLock(() =>
        {
            var wanted = new HashSet<SourceNode>();
            foreach (var source in Sources)
            {
                if (DirectlyConnected(source, output) || ReachesThroughModifier(source, output))
                {
                    wanted.Add(source);
                }
            }

            output.Inputs.RemoveAll(r => r.Source == null || !wanted.Contains(r.Source));

            foreach (var source in wanted)
            {
                if (!output.Inputs.Any(r => r.Source == source))
                {
                    output.Inputs.Add(new OutputNode.Route { Source = source });
                }
            }

            RebuildRouteProcessors(output);
        });
    }

    private bool DirectlyConnected(SourceNode source, OutputNode output)
    {
        return _directLinks.TryGetValue(output, out var links) && links.Contains(source);
    }

    /// <summary>True when a modifier fed by the source can still reach the output.</summary>
    private bool ReachesThroughModifier(SourceNode source, OutputNode output)
    {
        foreach (var modifier in Modifiers)
        {
            if (modifier.Inputs.Contains(source) && IsReachableToOutput(modifier, output, new HashSet<ModifierNode>()))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Updates the source-to-output gain for a direct route.</summary>
    public void SetRouteGain(SourceNode source, OutputNode output, float gain)
    {
        WithEngineLock(() =>
        {
            var route = output.Inputs.FirstOrDefault(item => item.Source == source);
            if (route != null)
            {
                route.Gain = gain;
            }

            _engine?.UpdateRouteGain(source, output, gain);
        });
    }

    /// <summary>
    /// Switches one output between the normal 48 kHz graph and a raw native
    /// source stream. Returns null on success or a user-facing reason.
    /// </summary>
    public string? SetNativePassthrough(
        OutputNode output, SourceNode source, bool enabled,
        IAudioProcessor[]? processors = null)
    {
        return WithEngineLock(() =>
        {
            if (!Outputs.Contains(output) || !Sources.Contains(source))
            {
                return "The source or output is no longer in the graph.";
            }

            bool wasRunning = output.IsRunning;
            if (enabled && output.IsNativePassthrough &&
                ReferenceEquals(output.NativeSource, source))
            {
                output.SetNativeChain(source, processors ?? Array.Empty<IAudioProcessor>());
                return null;
            }

            if (enabled)
            {
                if (!output.CanNativePassthrough(source, out string reason))
                {
                    return reason;
                }

                if (wasRunning)
                {
                    output.Stop();
                }

                output.UseGraphEngine = false;
                output.SetNativeChain(source, processors ?? Array.Empty<IAudioProcessor>());
                InvalidateEngine();

                if (wasRunning)
                {
                    if (!source.IsRunning)
                    {
                        EnsureRunning(source);
                    }

                    try
                    {
                        output.Start();
                    }
                    catch (Exception ex)
                    {
                        output.SetNativeSource(null);
                        output.UseGraphEngine = true;
                        InvalidateEngine();
                        return "Could not start native passthrough: " + ex.Message;
                    }
                }

                return null;
            }

            if (wasRunning)
            {
                output.Stop();
            }

            output.SetNativeChain(null, Array.Empty<IAudioProcessor>());
            output.UseGraphEngine = true;
            SyncOutputRoutes(output);
            InvalidateEngine();
            if (wasRunning)
            {
                try
                {
                    output.Start();
                }
                catch (Exception ex)
                {
                    return "Could not restart the normal route: " + ex.Message;
                }
            }

            return null;
        });
    }
}
