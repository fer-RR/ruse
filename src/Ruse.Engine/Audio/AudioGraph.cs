using NAudio.CoreAudioApi;

namespace Ruse.App.Audio;

/// <summary>Owns the routing graph and rebuilds route processor chains.</summary>
public sealed class AudioGraph : IDisposable
{
    /// <summary>Start capture/render threads as soon as a route exists.</summary>
    public bool AutoRun { get; set; } = true;

    public List<SourceNode> Sources { get; } = new();
    public List<OutputNode> Outputs { get; } = new();
    public List<ModifierNode> Modifiers { get; } = new();
    public TimelineService? Timeline { get; set; }

    // Direct source â†’ output links. Routes that only exist because a modifier
    // chain reaches the output are derived from the modifier graph instead, so
    // removing a modifier really does remove the audio it carried.
    private readonly Dictionary<OutputNode, HashSet<SourceNode>> _directLinks = new();

    // Single-clock renderer shared by every output; see GraphEngine.
    private GraphEngine? _engine;

    /// <summary>Starts the graph renderer (idempotent).</summary>
    public void StartEngine()
    {
        if (_engine == null)
        {
            _engine = new GraphEngine(this);
        }

        _engine.Start();
    }

    /// <summary>Stops the graph renderer and releases its subscriptions.</summary>
    public void StopEngine() => _engine?.Stop();

    /// <summary>Rebuilds the renderer snapshot after latency-affecting mixer changes.</summary>
    public void RefreshEngine() => InvalidateEngine();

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

    /// <summary>Updates one live mixer input without rebuilding the graph.</summary>
    public void UpdateMixerInput(ModifierNode mixer, SourceNode? source, ModifierNode? upstream,
        ModifierNode.MixerInputSettings settings)
    {
        WithEngineLock(() =>
        {
            if (source != null)
            {
                mixer.MixerSourceInputs[source] = settings;
            }
            else if (upstream != null)
            {
                mixer.MixerModifierInputs[upstream] = settings;
            }

            _engine?.UpdateMixerInput(mixer, source, upstream, settings);
        });
    }

    /// <summary>Removes one live mixer input's saved settings.</summary>
    public void RemoveMixerInput(ModifierNode mixer, SourceNode? source, ModifierNode? upstream)
    {
        WithEngineLock(() =>
        {
            if (source != null)
            {
                mixer.MixerSourceInputs.Remove(source);
            }
            else if (upstream != null)
            {
                mixer.MixerModifierInputs.Remove(upstream);
            }
        });
    }

    internal void RenderEngineOnceForTest()
    {
        _engine ??= new GraphEngine(this);
        _engine.RenderOnceForTest();
    }

    /// <summary>Renders one block offline for timeline bounce/freeze.</summary>
    public void RenderOfflineBlock() => RenderEngineOnceForTest();

    /// <summary>Number of tap workers (diagnostics/self-test).</summary>
    public int TapWorkerCount => _engine?.TapWorkerCount ?? 0;

    /// <summary>Frames dropped by lagging tap workers since the process started.</summary>
    public long TapDroppedFrames => _engine?.TapDroppedFrames ?? 0;

    private void RetireCurrent(Action action)
    {
        if (_engine != null)
        {
            _engine.RetireCurrent(action);
        }
        else
        {
            action();
        }
    }

    /// <summary>
    /// Schedules cleanup after the snapshot that is currently published has
    /// been retired. Use this before recompiling when the cleanup disposes
    /// processors the old snapshot may still be rendering.
    /// </summary>
    public void RetireAfterCurrentSnapshot(Action action) => RetireCurrent(action);

    private void InvalidateEngine(Action? afterDrain = null)
    {
        if (_engine != null)
        {
            _engine.Invalidate(afterDrain);
        }
        else
        {
            afterDrain?.Invoke();
        }
    }

    /// <summary>Serializes a graph mutation with snapshot rebuilds.</summary>
    public void WithEngineLock(Action action)
    {
        if (_engine != null)
        {
            _engine.RunExclusive(action);
        }
        else
        {
            action();
        }
    }

    /// <summary>Runs a graph mutation and returns its result under the same lock.</summary>
    public T WithEngineLock<T>(Func<T> action)
    {
        if (_engine != null)
        {
            T result = default!;
            _engine.RunExclusive(() => result = action());
            return result;
        }

        return action();
    }

    /// <summary>Sources wired directly to an output.</summary>
    internal IEnumerable<SourceNode> DirectSources(OutputNode output) =>
        _directLinks.TryGetValue(output, out var links) ? links : Enumerable.Empty<SourceNode>();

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

        source.Start();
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

    /// <summary>Updates a modifier's parallel-send amount without a recompile.</summary>
    public void UpdateModifierSend(ModifierNode modifier, float send)
    {
        WithEngineLock(() =>
        {
            modifier.Send = Math.Clamp(send, 0f, 1f);

            // Non-graph routes keep a cached wrapper on the live modifier.
            if (modifier.ParallelChain != null)
            {
                modifier.ParallelChain.Send = modifier.Send;
            }

            // Graph snapshots own their wrappers and update in place.
            _engine?.UpdateModifierSend(modifier, modifier.Send);
        });
    }

    /// <summary>Updates the send gain for a modifier-to-output route.</summary>
    public void SetModifierOutputGain(ModifierNode modifier, OutputNode output, float gain)
    {
        WithEngineLock(() =>
        {
            modifier.OutputGains[output] = gain;
            _engine?.UpdateModifierOutputGain(modifier, output, gain);
        });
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

    public void Dispose()
    {
        WithEngineLock(() =>
        {
            _engine?.Dispose();
            _engine = null;

            foreach (var output in Outputs)
            {
                output.Dispose();
            }

            foreach (var source in Sources)
            {
                source.Dispose();
            }

            foreach (var modifier in Modifiers)
            {
                modifier.Dispose();
            }

            _directLinks.Clear();
            Outputs.Clear();
            Sources.Clear();
            Modifiers.Clear();
        });
    }
}
