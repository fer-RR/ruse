using NAudio.CoreAudioApi;

namespace Ruse.App.Audio;

public sealed partial class AudioGraph : IDisposable
{
    // ---------- Modifier wiring ----------

    /// <summary>Routes a source through a modifier (source â†’ modifier).</summary>
    public void ConnectSourceToModifier(SourceNode source, ModifierNode modifier)
    {
        WithEngineLock(() =>
        {
            if (!modifier.Inputs.Contains(source))
            {
                modifier.Inputs.Add(source);
            }

            // If the modifier is already wired to outputs, make sure those
            // outputs now render this source through it.
            foreach (var output in ReachableOutputs(modifier))
            {
                SyncOutputRoutes(output);
            }

            InvalidateEngine();
        });

        EnsureRunning(source);
    }

    /// <summary>Sends a modifier's output to an output node (modifier â†’ output).</summary>
    /// <summary>Routes a key signal from a source into a modifier without mixing it audibly.</summary>
    public void ConnectSourceToModifierSidechain(SourceNode source, ModifierNode modifier)
    {
        WithEngineLock(() =>
        {
            if (!modifier.SidechainInputs.Contains(source))
            {
                modifier.SidechainInputs.Add(source);
            }

            modifier.SidechainSourceSettings.TryAdd(source, new ModifierNode.SidechainKeySettings());
            InvalidateEngine();
        });

        EnsureRunning(source);
    }

    public void DisconnectSourceFromModifierSidechain(SourceNode source, ModifierNode modifier)
    {
        WithEngineLock(() =>
        {
            modifier.SidechainInputs.Remove(source);
            modifier.SidechainSourceSettings.Remove(source);
            InvalidateEngine();
        });
    }

    public void SetSourceSidechainSettings(
        SourceNode source,
        ModifierNode modifier,
        float gain,
        bool inverted,
        bool enabled)
    {
        WithEngineLock(() =>
        {
            if (!modifier.SidechainInputs.Contains(source))
            {
                return;
            }

            if (!modifier.SidechainSourceSettings.TryGetValue(source, out var settings))
            {
                settings = new ModifierNode.SidechainKeySettings();
                modifier.SidechainSourceSettings[source] = settings;
            }

            settings.Gain = float.IsFinite(gain) ? Math.Clamp(gain, 0f, 1.5f) : 1f;
            settings.Inverted = inverted;
            settings.Enabled = enabled;
            InvalidateEngine();
        });
    }

    /// <summary>Routes a processed modifier block into another modifier's sidechain key.</summary>
    public void ConnectModifierToModifierSidechain(ModifierNode source, ModifierNode modifier)
    {
        var upstreamSources = new List<SourceNode>();
        WithEngineLock(() =>
        {
            if (ReferenceEquals(source, modifier))
            {
                return;
            }

            if (!modifier.SidechainModifiers.Contains(source))
            {
                modifier.SidechainModifiers.Add(source);
            }

            modifier.SidechainModifierSettings.TryAdd(source, new ModifierNode.SidechainKeySettings());
            upstreamSources = UpstreamSources(source).ToList();
            InvalidateEngine();
        });

        foreach (var upstreamSource in upstreamSources)
        {
            EnsureRunning(upstreamSource);
        }
    }

    public void DisconnectModifierFromModifierSidechain(ModifierNode source, ModifierNode modifier)
    {
        WithEngineLock(() =>
        {
            modifier.SidechainModifiers.Remove(source);
            modifier.SidechainModifierSettings.Remove(source);
            InvalidateEngine();
        });
    }

    public void SetModifierSidechainSettings(
        ModifierNode source,
        ModifierNode modifier,
        float gain,
        bool inverted,
        bool enabled)
    {
        WithEngineLock(() =>
        {
            if (!modifier.SidechainModifiers.Contains(source))
            {
                return;
            }

            if (!modifier.SidechainModifierSettings.TryGetValue(source, out var settings))
            {
                settings = new ModifierNode.SidechainKeySettings();
                modifier.SidechainModifierSettings[source] = settings;
            }

            settings.Gain = float.IsFinite(gain) ? Math.Clamp(gain, 0f, 1.5f) : 1f;
            settings.Inverted = inverted;
            settings.Enabled = enabled;
            InvalidateEngine();
        });
    }

    public void ConnectModifierToOutput(ModifierNode modifier, OutputNode output, float gain = 1f)
    {
        var upstreamSources = new List<SourceNode>();
        WithEngineLock(() =>
        {
            if (!modifier.Outputs.Contains(output))
            {
                modifier.Outputs.Add(output);
            }

            modifier.OutputGains[output] = gain;

            // Ensure a route exists for every source that reaches this
            // modifier, including sources entering through upstream chains.
            upstreamSources = UpstreamSources(modifier).ToList();

            SyncOutputRoutes(output);
            InvalidateEngine();
        });

        foreach (var source in upstreamSources)
        {
            EnsureRunning(source);
        }

        EnsureRunning(output);
    }
    /// <summary>Chains two modifiers together (modifier â†’ modifier).</summary>
    public void ConnectModifierToModifier(ModifierNode from, ModifierNode to)
    {
        WithEngineLock(() =>
        {
            if (!from.Next.Contains(to))
            {
                from.Next.Add(to);
            }

            foreach (var output in ReachableOutputs(from).Concat(ReachableOutputs(to)).Distinct())
            {
                SyncOutputRoutes(output);
            }

            InvalidateEngine();
        });
    }

    public void DisconnectModifierFromModifier(ModifierNode from, ModifierNode to)
    {
        WithEngineLock(() =>
        {
            from.Next.Remove(to);

            foreach (var output in ReachableOutputs(to).Concat(ReachableOutputs(from)).Distinct())
            {
                SyncOutputRoutes(output);
            }

            InvalidateEngine();
        });
    }

    /// <summary>Every output reachable from a modifier by following Outputs and Next links.</summary>
    private static IEnumerable<OutputNode> ReachableOutputs(ModifierNode modifier)
    {
        var seen = new HashSet<ModifierNode>();
        var results = new List<OutputNode>();

        void Walk(ModifierNode node)
        {
            if (!seen.Add(node))
            {
                return;
            }

            foreach (var output in node.Outputs)
            {
                if (!results.Contains(output))
                {
                    results.Add(output);
                }
            }

            foreach (var next in node.Next)
            {
                Walk(next);
            }
        }

        Walk(modifier);
        return results;
    }

    /// <summary>Sources feeding a modifier, including via upstream modifier chains.</summary>
    private IEnumerable<SourceNode> UpstreamSources(ModifierNode target)
    {
        var results = new List<SourceNode>();
        foreach (var modifier in Modifiers)
        {
            if (!ReferenceEquals(modifier, target) && !CanReachForward(modifier, target))
            {
                continue;
            }

            foreach (var source in modifier.Inputs)
            {
                if (!results.Contains(source))
                {
                    results.Add(source);
                }
            }
        }

        return results;
    }

    /// <summary>True if <paramref name="from"/> reaches <paramref name="target"/> along Next links.</summary>
    private static bool CanReachForward(ModifierNode from, ModifierNode target)
    {
        var seen = new HashSet<ModifierNode>();

        bool Walk(ModifierNode node)
        {
            foreach (var next in node.Next)
            {
                if (ReferenceEquals(next, target))
                {
                    return true;
                }

                if (seen.Add(next) && Walk(next))
                {
                    return true;
                }
            }

            return false;
        }

        return Walk(from);
    }

    public void DisconnectModifierFromOutput(ModifierNode modifier, OutputNode output)
    {
        WithEngineLock(() =>
        {
            modifier.Outputs.Remove(output);
            modifier.OutputGains.Remove(output);
            SyncOutputRoutes(output);
            InvalidateEngine();
        });
    }

    public void DisconnectSourceFromModifier(SourceNode source, ModifierNode modifier)
    {
        WithEngineLock(() =>
        {
            modifier.Inputs.Remove(source);

            foreach (var output in ReachableOutputs(modifier))
            {
                SyncOutputRoutes(output);
            }

            InvalidateEngine();
        });
    }

    /// <summary>Rebuilds routes and the renderer after an in-place modifier edit.</summary>
    public void RefreshModifiers()
    {
        WithEngineLock(() =>
        {
            foreach (var output in Outputs)
            {
                RebuildRouteProcessors(output, invalidate: false);
            }

            InvalidateEngine();
        });
    }

    /// <summary>Rebuilds each route's private effect chain and alignment delay.</summary>
    public void RebuildRouteProcessors(OutputNode output, bool invalidate = true)
    {
        WithEngineLock(() =>
        {
            // A plugin joining or leaving changes whether the graph can run at
            // the device period; settle the block size before rebuilding the
            // chains so their latency is computed from the final size.
            output.RefreshGraphBlockAlignment();
            if (output.UseGraphEngine)
            {
                // The graph renderer processes modifiers once and computes its
                // own latency/alignment; per-route clones would run effects
                // twice.
                output.RefreshRoutes();
                if (invalidate)
                {
                    InvalidateEngine();
                }

                return;
            }

            var chains = new List<(OutputNode.Route Route, IAudioProcessor[] Templates, int Latency)>();
            int maxLatency = 0;

            foreach (var route in output.Inputs)
            {
                if (route.Source == null)
                {
                    continue;
                }

                var chain = new List<IAudioProcessor>();
                CollectChain(route.Source, output, chain, new HashSet<ModifierNode>());
                var templates = chain.ToArray();

                int latency = 0;
                for (int i = 0; i < templates.Length; i++)
                {
                    latency += templates[i].LatencySamples;
                }

                maxLatency = Math.Max(maxLatency, latency);
                chains.Add((route, templates, latency));
            }

            foreach (var (route, templates, latency) in chains)
            {
                route.SetChain(templates, maxLatency - latency);
            }

            output.RefreshRoutes();
            if (invalidate)
            {
                InvalidateEngine();
            }
        });
    }

    /// <summary>Walks modifiers in signal order from source to output.</summary>
    private void CollectChain(SourceNode source, OutputNode output, List<IAudioProcessor> chain, HashSet<ModifierNode> visited)
    {
        foreach (var modifier in Modifiers)
        {
            if (!modifier.Inputs.Contains(source))
            {
                continue;
            }

            AppendModifier(modifier, output, chain, visited);
        }
    }

    /// <summary>Appends a modifier's effects when it reaches the output.</summary>
    private static void AppendModifier(ModifierNode modifier, OutputNode output, List<IAudioProcessor> chain, HashSet<ModifierNode> visited)
    {
        if (!visited.Add(modifier) || !IsReachableToOutput(modifier, output, new HashSet<ModifierNode>()))
        {
            return;
        }

        if (modifier.Enabled)
        {
            var processors = new List<IAudioProcessor>();
            foreach (var processor in modifier.Processors)
            {
                // Taps are fed from the modifier's post-effect block by the renderer.
                if (processor is not ITapProcessor)
                {
                    processors.Add(processor);
                }
            }

            if (modifier.Parallel && processors.Count > 0)
            {
                var parallel = modifier.ParallelChain;
                if (parallel == null)
                {
                    parallel = new ParallelChainProcessor(processors.ToArray(), modifier.Send);
                    modifier.ParallelChain = parallel;
                }
                else
                {
                    parallel.Send = modifier.Send;
                }

                chain.Add(parallel);
            }
            else
            {
                chain.AddRange(processors);
            }
        }

        foreach (var next in modifier.Next)
        {
            AppendModifier(next, output, chain, visited);
        }
    }

    /// <summary>True when a modifier can reach the output directly or via chained modifiers.</summary>
    private static bool IsReachableToOutput(ModifierNode modifier, OutputNode output, HashSet<ModifierNode> visited)
    {
        if (!visited.Add(modifier))
        {
            return false;
        }

        if (modifier.Outputs.Contains(output))
        {
            return true;
        }

        foreach (var next in modifier.Next)
        {
            if (IsReachableToOutput(next, output, visited))
            {
                return true;
            }
        }

        return false;
    }
}
