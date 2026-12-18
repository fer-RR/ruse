using System.Diagnostics;
using System.Numerics;
using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

internal sealed partial class GraphEngine : IDisposable
{
    private sealed partial class CompiledGraph : IDisposable
    {
        private static int SampleRate => AudioEngineConfig.SampleRate;
        private const int Channels = 2;
        private readonly AudioGraph _audioGraph;
        private readonly Action? _invalidate;

        private static int UserDelayFrames(float delayMs) =>
            float.IsFinite(delayMs)
                ? (int)MathF.Round(Math.Clamp(delayMs, 0f, ModifierNode.MixerMaxDelayMs) * SampleRate / 1000f)
                : 0;
        private readonly int _blockFrames;
        private readonly RenderTimeTracker _renderTime;
        private readonly float[] _scratchTemp;
        private readonly float[] _scratchSidechain;
        private readonly float[] _scratchDry;
        private readonly float[] _scratchInput;
        private readonly float[] _scratchMix;

        public List<SourceState> Sources { get; } = new();
        public List<NodeState> Nodes { get; } = new();
        public List<OutputState> Outputs { get; } = new();
        public List<GraphTapWorker> TapWorkers { get; } = new();
        public bool HasNative { get; private set; }
        private readonly object _leaseGate = new();
        private readonly List<Action> _retireActions = new();
        private int _leases;
        private int _disposeRequested;
        private int _disposed;
        private int _groupVersion = -1;
        private bool _forceRenderForTest;

        internal void ForceRenderForTest() => _forceRenderForTest = true;

        /// <summary>Claims the snapshot for one render pass.</summary>
        public bool TryAcquire()
        {
            if (Volatile.Read(ref _disposeRequested) != 0)
            {
                return false;
            }

            Interlocked.Increment(ref _leases);
            if (Volatile.Read(ref _disposeRequested) == 0)
            {
                return true;
            }

            Release();
            return false;
        }

        public void Release()
        {
            int leases = Interlocked.Decrement(ref _leases);
            if (leases == 0 &&
                Volatile.Read(ref _disposeRequested) != 0 &&
                Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                // The last lease is normally released on the render thread.
                // Disposing tap workers joins them, so move teardown off the
                // audio path instead of stalling the callback.
                ThreadPool.QueueUserWorkItem(
                    static state => ((CompiledGraph)state!).DisposeCore(), this);
            }
        }

        /// <summary>Schedules cleanup that may only run after the last lease ends.</summary>
        public void Retire(Action action)
        {
            lock (_leaseGate)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    _retireActions.Add(action);
                    return;
                }
            }

            action();
        }

        public void UpdateModifierSend(ModifierNode modifier, float send)
        {
            for (int i = 0; i < Nodes.Count; i++)
            {
                var node = Nodes[i];
                if (node.IsFor(modifier) && node.ParallelChain != null)
                {
                    node.ParallelChain.Send = send;
                }
            }
        }

        public void UpdateModifierOutputGain(ModifierNode modifier, OutputNode output, float gain)
        {
            for (int i = 0; i < Outputs.Count; i++)
            {
                var state = Outputs[i];
                if (!ReferenceEquals(state.Output, output))
                {
                    continue;
                }

                for (int j = 0; j < state.Contributions.Count; j++)
                {
                    var contribution = state.Contributions[j];
                    if (contribution.Modifier?.IsFor(modifier) == true)
                    {
                        contribution.Gain = gain;
                    }
                }
            }
        }

        public void UpdateRouteGain(SourceNode source, OutputNode output, float gain)
        {
            for (int i = 0; i < Outputs.Count; i++)
            {
                var state = Outputs[i];
                if (!ReferenceEquals(state.Output, output))
                {
                    continue;
                }

                for (int j = 0; j < state.Contributions.Count; j++)
                {
                    var contribution = state.Contributions[j];
                    if (contribution.Source?.IsFor(source) == true)
                    {
                        contribution.Gain = gain;
                    }
                }
            }
        }

        public void UpdateMixerInput(ModifierNode mixer, SourceNode? source, ModifierNode? upstream,
            ModifierNode.MixerInputSettings settings)
        {
            NodeState? node = null;
            for (int i = 0; i < Nodes.Count; i++)
            {
                if (ReferenceEquals(Nodes[i].Modifier, mixer))
                {
                    node = Nodes[i];
                    break;
                }
            }

            if (node == null)
            {
                return;
            }

            for (int i = 0; i < node.Inputs.Count; i++)
            {
                var input = node.Inputs[i];
                bool matches = source != null
                    ? input.Source?.IsFor(source) == true
                    : input.Upstream != null && ReferenceEquals(input.Upstream.Modifier, upstream);
                if (!matches)
                {
                    continue;
                }

                input.LinkGain = settings.Gain;
                input.Pan = settings.Pan;
                input.DelayMs = settings.DelayMs;
                input.Muted = settings.Muted;
                input.Solo = settings.Solo;
                input.BusB = settings.BusB;
                input.Inverted = settings.Inverted;
                input.MixerDelay?.SetDelayFrames(UserDelayFrames(settings.DelayMs));
                return;
            }
        }

        public bool HasTapWorkers => TapWorkers.Count > 0;

        /// <summary>Smoothed worst-case render time (diagnostics).</summary>
        public double RenderMilliseconds => _renderTime.Milliseconds;

        public bool HasRunningOutputs
        {
            get
            {
                for (int i = 0; i < Outputs.Count; i++)
                {
                    if (Outputs[i].Output.IsRunning)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        private int TargetBufferFrames => Math.Max(_blockFrames, AudioEngineConfig.EngineCushionFrames);

        private int OutputTargetFrames(OutputNode output)
        {
            int floor = Math.Max(TargetBufferFrames, output.MinimumEngineTargetFrames);
            floor = AdaptiveFloorFrames(floor, RenderMilliseconds);
            if (!AudioEngineConfig.ElasticRing)
            {
                output.AdaptiveTargetFrames = floor;
                return floor;
            }

            int max = floor + _blockFrames * 3;
            int target = output.ElasticTargetFrames <= 0 ? floor : output.ElasticTargetFrames;
            target = Math.Clamp(target, floor, max);
            long now = Environment.TickCount64;

            if (output.Underruns > output.ElasticUnderrunMark ||
                output.ShortReadFrames > output.ElasticShortReadMark)
            {
                output.ElasticUnderrunMark = output.Underruns;
                output.ElasticShortReadMark = output.ShortReadFrames;
                int previous = target;
                target = Math.Min(max, target + _blockFrames);
                if (target > previous)
                {
                    output.NoteElasticGrowth();
                }
                output.ElasticLastAdjust = now;
            }
            else if (target > floor && now - output.ElasticLastAdjust >= 10_000)
            {
                target = Math.Max(floor, target - _blockFrames);
                output.ElasticLastAdjust = now;
            }

            output.ElasticTargetFrames = target;
            output.AdaptiveTargetFrames = target;
            return target;
        }

        public bool NeedsData
        {
            get
            {
                // A direct or ASIO callback output is the graph clock. A
                // recorder that follows it must not ask for extra render
                // passes: every pass writes to every output, so a recorder
                // target would overfill the callback ring and force trims.
                bool producerRunning = false;
                for (int i = 0; i < Outputs.Count; i++)
                {
                    var output = Outputs[i];
                    if (output.Output.IsRunning && !output.Output.FollowGraphClock)
                    {
                        producerRunning = true;
                        break;
                    }
                }

                for (int i = 0; i < Outputs.Count; i++)
                {
                    var output = Outputs[i];
                    // Keep a small ring ahead of the device. Do not count the
                    // device buffer here: at startup the pump may have filled it
                    // with pre-engine silence, which would otherwise stop the
                    // renderer from ever producing real audio.
                    if (!output.Output.IsRunning)
                    {
                        continue;
                    }

                    if (producerRunning && output.Output.FollowGraphClock)
                    {
                        continue;
                    }

                    if (output.Output.EngineBufferedFrames < OutputTargetFrames(output.Output))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        public CompiledGraph(
            AudioGraph graph,
            Action wake,
            int blockFrames,
            RenderTimeTracker renderTime,
            Action? invalidate = null)
        {
            _audioGraph = graph;
            _blockFrames = Math.Max(1, blockFrames);
            _renderTime = renderTime;
            _invalidate = invalidate;
            int scratchFloats = _blockFrames * Channels;
            _scratchTemp = new float[scratchFloats];
            _scratchSidechain = new float[scratchFloats];
            _scratchDry = new float[scratchFloats];
            _scratchInput = new float[scratchFloats];
            _scratchMix = new float[scratchFloats];
            var engineOutputs = graph.Outputs.Where(output => output.UseGraphEngine).ToList();

            var seeds = new HashSet<ModifierNode>();
            foreach (var modifier in graph.Modifiers)
            {
                if (HasTap(modifier) || modifier.Outputs.Any(engineOutputs.Contains))
                {
                    seeds.Add(modifier);
                }
            }

            // Pull in every modifier upstream of a tap or an output.
            bool changed;
            do
            {
                changed = false;
                foreach (var modifier in graph.Modifiers)
                {
                    if (seeds.Contains(modifier))
                    {
                        continue;
                    }

                    if (modifier.Next.Any(seeds.Contains) ||
                        graph.Modifiers.Any(candidate =>
                            seeds.Contains(candidate) && candidate.SidechainModifiers.Contains(modifier)))
                    {
                        seeds.Add(modifier);
                        changed = true;
                    }
                }
            }
            while (changed);

            var order = new List<ModifierNode>();
            var visitState = new Dictionary<ModifierNode, int>();
            void Visit(ModifierNode modifier)
            {
                visitState.TryGetValue(modifier, out int state);
                if (state != 0)
                {
                    return;
                }

                visitState[modifier] = 1;
                foreach (var upstream in graph.Modifiers)
                {
                    if (seeds.Contains(upstream) &&
                        (upstream.Next.Contains(modifier) || modifier.SidechainModifiers.Contains(upstream)))
                    {
                        Visit(upstream);
                    }
                }

                visitState[modifier] = 2;
                order.Add(modifier);
            }

            foreach (var modifier in graph.Modifiers)
            {
                if (seeds.Contains(modifier))
                {
                    Visit(modifier);
                }
            }

            var sourceNodes = new HashSet<SourceNode>();
            foreach (var modifier in order)
            {
                foreach (var source in modifier.Inputs)
                {
                    sourceNodes.Add(source);
                }

                foreach (var source in modifier.SidechainInputs)
                {
                    sourceNodes.Add(source);
                }
            }

            foreach (var output in engineOutputs)
            {
                foreach (var source in graph.DirectSources(output))
                {
                    sourceNodes.Add(source);
                }
            }

            var sourceStates = new Dictionary<SourceNode, SourceState>();
            foreach (var source in sourceNodes)
            {
                var state = new SourceState(source, _blockFrames);
                sourceStates[source] = state;
                Sources.Add(state);
            }

            var nodeStates = new Dictionary<ModifierNode, NodeState>();
            foreach (var modifier in order)
            {
                var node = new NodeState(modifier, _blockFrames, _scratchTemp, _scratchSidechain, _scratchDry, _scratchInput,
                    _invalidate == null ? null : () => ThreadPool.QueueUserWorkItem(_ => _invalidate()));
                foreach (var source in modifier.Inputs)
                {
                    modifier.MixerSourceInputs.TryGetValue(source, out var settings);
                    int userDelayFrames = UserDelayFrames(settings?.DelayMs ?? 0f);
                    var userDelay = modifier.IsMixer && userDelayFrames > 0
                        ? new VariableDelayLine(Math.Max(1, userDelayFrames + 1), Channels)
                        : null;
                    userDelay?.SetDelayFrames(userDelayFrames);
                    node.Inputs.Add(new NodeInput
                    {
                        Source = sourceStates[source],
                        LinkGain = settings?.Gain ?? 1f,
                        Pan = settings?.Pan ?? 0f,
                        DelayMs = settings?.DelayMs ?? 0f,
                        Muted = settings?.Muted ?? false,
                        Solo = settings?.Solo ?? false,
                        BusB = settings?.BusB ?? false,
                        Inverted = settings?.Inverted ?? false,
                        MixerDelay = userDelay,
                    });
                }

                foreach (var upstream in graph.Modifiers)
                {
                    if (seeds.Contains(upstream) && upstream.Next.Contains(modifier) &&
                        nodeStates.TryGetValue(upstream, out var upstreamState))
                    {
                        modifier.MixerModifierInputs.TryGetValue(upstream, out var settings);
                        int userDelayFrames = UserDelayFrames(settings?.DelayMs ?? 0f);
                            var userDelay = modifier.IsMixer && userDelayFrames > 0
                            ? new VariableDelayLine(Math.Max(1, userDelayFrames + 1), Channels)
                            : null;
                        userDelay?.SetDelayFrames(userDelayFrames);
                        node.Inputs.Add(new NodeInput
                        {
                            Upstream = upstreamState,
                            LinkGain = settings?.Gain ?? 1f,
                            Pan = settings?.Pan ?? 0f,
                            DelayMs = settings?.DelayMs ?? 0f,
                            Muted = settings?.Muted ?? false,
                            Solo = settings?.Solo ?? false,
                            BusB = settings?.BusB ?? false,
                            Inverted = settings?.Inverted ?? false,
                            MixerDelay = userDelay,
                        });
                    }
                }

                int maxInputLatency = 0;
                int maxInputWithUserDelay = 0;
                foreach (var input in node.Inputs)
                {
                    maxInputLatency = Math.Max(maxInputLatency, input.Latency);
                    maxInputWithUserDelay = Math.Max(
                        maxInputWithUserDelay, input.Latency + input.UserDelayFrames);
                }

                foreach (var input in node.Inputs)
                {
                    int delay = maxInputLatency - input.Latency;
                    if (delay > 0)
                    {
                        input.Delay = new DelayLine(delay, Channels);
                    }
                }

                foreach (var source in modifier.SidechainInputs)
                {
                    if (!sourceStates.TryGetValue(source, out var keyState))
                    {
                        continue;
                    }

                    modifier.SidechainSourceSettings.TryGetValue(source, out var settings);
                    node.SidechainKeys.Add(new NodeInput
                    {
                        Source = keyState,
                        Delay = maxInputLatency > 0 ? new DelayLine(maxInputLatency, Channels) : null,
                        LinkGain = settings?.Gain ?? 1f,
                        Inverted = settings?.Inverted ?? false,
                        Muted = settings?.Enabled == false,
                    });
                }

                foreach (var keyModifier in modifier.SidechainModifiers)
                {
                    if (!nodeStates.TryGetValue(keyModifier, out var keyState))
                    {
                        continue;
                    }

                    int delay = maxInputLatency - keyState.Latency;
                    modifier.SidechainModifierSettings.TryGetValue(keyModifier, out var settings);
                    node.SidechainKeys.Add(new NodeInput
                    {
                        Upstream = keyState,
                        Delay = delay > 0 ? new DelayLine(delay, Channels) : null,
                        LinkGain = settings?.Gain ?? 1f,
                        Inverted = settings?.Inverted ?? false,
                        Muted = settings?.Enabled == false,
                    });
                }

                var chain = new List<IAudioProcessor>();
                bool nodeHasNative = false;
                foreach (var processor in modifier.Processors)
                {
                    if (processor is ITapProcessor)
                    {
                        continue;
                    }

                    chain.Add(processor);
                    if (processor is ISharedProcessor)
                    {
                        nodeHasNative = true;
                    }

                    if (processor is ChainProcessor nested && HasNativeInChain(nested))
                    {
                        nodeHasNative = true;
                    }
                }

                if (modifier.Parallel && chain.Count > 0)
                {
                    // Build the wrapper per snapshot. The renderer may still be
                    // using the previous snapshot, so do not mutate or share the
                    // live ModifierNode.ParallelChain here.
                    var parallel = new ParallelChainProcessor(chain.ToArray(), modifier.Send);
                    node.ParallelChain = parallel;
                    chain.Clear();
                    chain.Add(parallel);
                }

                node.HasNative = nodeHasNative;
                if (nodeHasNative)
                {
                    HasNative = true;
                }

                node.Chain = chain.ToArray();
                node.HasSidechain = node.Chain.Any(processor => processor is ISidechainProcessor);
                int chainLatency = 0;
                for (int i = 0; i < node.Chain.Length; i++)
                {
                    chainLatency += node.Chain[i].LatencySamples;
                }

                node.ChainLatency = chainLatency;
                node.BypassDelay = chainLatency > 0 ? new DelayLine(chainLatency, Channels) : null;
                node.Latency = maxInputWithUserDelay + chainLatency;
                nodeStates[modifier] = node;
                Nodes.Add(node);

                if (HasTap(modifier))
                {
                    node.TapWorker = new GraphTapWorker(modifier);
                    TapWorkers.Add(node.TapWorker);
                }
            }

            foreach (var output in engineOutputs)
            {
                var state = new OutputState(output, _blockFrames, _scratchMix, _scratchTemp);
                foreach (var source in graph.DirectSources(output))
                {
                    if (!sourceStates.TryGetValue(source, out var sourceState))
                    {
                        continue;
                    }

                    float gain = output.Inputs.FirstOrDefault(route => route.Source == source)?.Gain ?? 1f;
                    state.Contributions.Add(new OutputContribution
                    {
                        Source = sourceState,
                        Gain = gain,
                    });
                }

                foreach (var modifier in order)
                {
                    if (!modifier.Outputs.Contains(output) || !nodeStates.TryGetValue(modifier, out var node))
                    {
                        continue;
                    }

                    state.Contributions.Add(new OutputContribution
                    {
                        Modifier = node,
                        Gain = modifier.OutputGains.TryGetValue(output, out float sendGain) ? sendGain : 1f,
                    });
                }

                int maxLatency = 0;
                foreach (var contribution in state.Contributions)
                {
                    maxLatency = Math.Max(maxLatency, contribution.Latency);
                }

                foreach (var contribution in state.Contributions)
                {
                    int delay = maxLatency - contribution.Latency;
                    if (delay > 0)
                    {
                        contribution.Delay = new DelayLine(delay, Channels);
                    }
                }

                bool outputHasNative = state.Contributions.Any(contribution =>
                    contribution.Modifier?.HasNative == true);
                output.SetCompiledState(
                    maxLatency * 1000.0 / SampleRate, outputHasNative);
                output.EngineWake = wake;
                output.EngineInvalidate = _invalidate;

                if (AudioEngineConfig.ElasticRing)
                {
                    if (output.ElasticVersion != AudioEngineConfig.Version ||
                        output.ElasticTargetFrames <= 0)
                    {
                        output.ElasticVersion = AudioEngineConfig.Version;
                        output.ElasticTargetFrames = _blockFrames;
                        output.ElasticUnderrunMark = output.Underruns;
                        output.ElasticShortReadMark = output.ShortReadFrames;
                        output.ElasticLastAdjust = Environment.TickCount64;
                        output.ResetElasticStats();
                    }
                }
                else
                {
                    output.ElasticTargetFrames = 0;
                }

                Outputs.Add(state);
            }
        }

        private static bool HasNativeInChain(ChainProcessor chain)
        {
            foreach (var processor in chain.Processors)
            {
                if (processor is ISharedProcessor)
                {
                    return true;
                }

                if (processor is ChainProcessor nested && HasNativeInChain(nested))
                {
                    return true;
                }
            }

            return false;
        }

        private static void AddInto(Span<float> destination, ReadOnlySpan<float> source)
        {
            int i = 0;
            int width = Vector<float>.Count;
            for (; i <= destination.Length - width; i += width)
            {
                var left = new Vector<float>(destination.Slice(i));
                var right = new Vector<float>(source.Slice(i));
                (left + right).CopyTo(destination.Slice(i));
            }

            for (; i < destination.Length; i++)
            {
                destination[i] += source[i];
            }
        }

        private static void ScaleInto(Span<float> destination, float gain)
        {
            int i = 0;
            int width = Vector<float>.Count;
            var gainVector = new Vector<float>(gain);
            for (; i <= destination.Length - width; i += width)
            {
                var block = new Vector<float>(destination.Slice(i));
                (block * gainVector).CopyTo(destination.Slice(i));
            }

            for (; i < destination.Length; i++)
            {
                destination[i] *= gain;
            }
        }

        private static void CopyScaled(ReadOnlySpan<float> source, Span<float> destination, float gain)
        {
            int i = 0;
            int width = Vector<float>.Count;
            var gainVector = new Vector<float>(gain);
            for (; i <= destination.Length - width; i += width)
            {
                var block = new Vector<float>(source.Slice(i));
                (block * gainVector).CopyTo(destination.Slice(i));
            }

            for (; i < destination.Length; i++)
            {
                destination[i] = source[i] * gain;
            }
        }

        private static void AddScaled(ReadOnlySpan<float> source, Span<float> destination, float gain)
        {
            int i = 0;
            int width = Vector<float>.Count;
            var gainVector = new Vector<float>(gain);
            for (; i <= destination.Length - width; i += width)
            {
                var block = new Vector<float>(source.Slice(i));
                var target = new Vector<float>(destination.Slice(i));
                (target + block * gainVector).CopyTo(destination.Slice(i));
            }

            for (; i < destination.Length; i++)
            {
                destination[i] += source[i] * gain;
            }
        }

        private static bool HasTap(ModifierNode modifier) =>
            modifier.Processors.Any(processor => processor is ITapProcessor);

        private void RefreshGroupsIfNeeded()
        {
            int version = MixerGroupBus.Version;
            if (version == _groupVersion)
            {
                return;
            }

            _groupVersion = version;
            for (int i = 0; i < Sources.Count; i++)
            {
                Sources[i].RefreshGroup();
            }

            for (int i = 0; i < Outputs.Count; i++)
            {
                Outputs[i].RefreshGroup();
            }
        }

        public void Render()
        {
            long renderStart = Stopwatch.GetTimestamp();
            ReportRenderGap(renderStart);            RefreshGroupsIfNeeded();
            _audioGraph.Timeline?.RenderBlock(_blockFrames);
            bool groupSoloSource = MixerGroupBus.AnySourceSolo;
            bool anySoloSource = false;
            for (int i = 0; i < Sources.Count; i++)
            {
                if (Sources[i].Source.Solo ||
                    (groupSoloSource && Sources[i].GroupSolo))
                {
                    anySoloSource = true;
                    break;
                }
            }

            for (int i = 0; i < Sources.Count; i++)
            {
                Sources[i].Read(anySoloSource);
            }

            for (int i = 0; i < Nodes.Count; i++)
            {
                Nodes[i].Process();

                var modifier = Nodes[i].Modifier;
                var block = Nodes[i].Block;
                float timelineGate = modifier.TimelineGate;
                if (timelineGate != Nodes[i].SmoothedTimelineGate)
                {
                    float gate = Nodes[i].SmoothedTimelineGate;
                    float gateAlpha = Math.Clamp(
                        1f - MathF.Exp(-1f / (0.002f * SampleRate)), 0.0001f, 0.5f);
                    for (int s = 0; s < block.Length; s++)
                    {
                        gate += (timelineGate - gate) * gateAlpha;
                        block[s] *= gate;
                    }

                    if (Math.Abs(timelineGate - gate) < 1e-4f)
                    {
                        gate = timelineGate;
                    }

                    Nodes[i].SmoothedTimelineGate = gate;
                }
                else if (timelineGate != 1f)
                {
                    for (int s = 0; s < block.Length; s++)
                    {
                        block[s] *= timelineGate;
                    }
                }

                Nodes[i].MeasureOutput();

                var observer = modifier.MixObserver;
                if (observer != null)
                {
                    try
                    {
                        observer(block, Channels);
                    }
                    catch
                    {
                    }
                }
            }

            bool groupSoloOutput = MixerGroupBus.AnyOutputSolo;
            bool anySoloOutput = false;
            for (int i = 0; i < Outputs.Count; i++)
            {
                if (Outputs[i].Output.Solo ||
                    (groupSoloOutput && Outputs[i].GroupSolo))
                {
                    anySoloOutput = true;
                    break;
                }
            }

            for (int i = 0; i < Outputs.Count; i++)
            {
                if (Outputs[i].Output.IsRunning || _forceRenderForTest)
                {
                    Outputs[i].Render(anySoloOutput);
                }
            }

            _renderTime.Report(renderStart);

            // A block that takes most of its own duration is what makes the
            // output ring run dry; record the outliers so a startup stall can
            // be traced instead of guessed.
            double renderMs = (Stopwatch.GetTimestamp() - renderStart) * 1000.0 /
                Stopwatch.Frequency;
            long now = Environment.TickCount64;
            if (renderMs > 4.0 && now - Interlocked.Read(ref _lastSlowRenderLog) >= 5000)
            {
                Interlocked.Exchange(ref _lastSlowRenderLog, now);
                AudioFaultLog.ReportWarning(
                    $"Graph render took {renderMs:0.0} ms for a {_blockFrames * 1000.0 / SampleRate:0.0} ms block.");
            }
        }

        private long _lastSlowRenderLog;
        private int _skipNextGapLog;

        /// <summary>
        /// The renderer is about to sleep because no output needs data. The
        /// next gap is an intentional idle wait, not a stall.
        /// </summary>
        public void MarkIdleWait() => Volatile.Write(ref _skipNextGapLog, 1);

        /// <summary>
        /// The output ring can only starve if the renderer stops for longer
        /// than the cushion. Log those gaps together with the managed pause
        /// time so a startup stall can be attributed instead of guessed.
        /// </summary>
        private void ReportRenderGap(long now)
        {
            TimeSpan pause = GC.GetTotalPauseDuration();
            double pauseMs = (pause - _lastGcPause).TotalMilliseconds;
            _lastGcPause = pause;

            long previous = Interlocked.Exchange(ref _lastRenderTicks, now);
            bool intentionalIdle = Interlocked.Exchange(ref _skipNextGapLog, 0) != 0;
            if (previous == 0 || !HasRunningOutputs)
            {
                return;
            }

            double gapMs = (now - previous) * 1000.0 / Stopwatch.Frequency;
            if (gapMs <= 6.0 || intentionalIdle)
            {
                return;
            }

            long stamp = Environment.TickCount64;
            if (stamp - Interlocked.Read(ref _lastGapLog) < 5000)
            {
                return;
            }

            Interlocked.Exchange(ref _lastGapLog, stamp);
            AudioFaultLog.ReportWarning(
                $"Graph renderer paused {gapMs:0.0} ms (managed pause {pauseMs:0.0} ms, " +
                $"GC {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}).");
        }

        private long _lastRenderTicks;
        private long _lastGapLog;
        private TimeSpan _lastGcPause;

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposeRequested, 1);
            if (Volatile.Read(ref _leases) == 0 &&
                Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                DisposeCore();
            }
        }

        private void DisposeCore()
        {
            for (int i = 0; i < Sources.Count; i++)
            {
                Sources[i].Dispose();
            }

            for (int i = 0; i < TapWorkers.Count; i++)
            {
                TapWorkers[i].Dispose();
            }

            Action[] actions;
            lock (_leaseGate)
            {
                actions = _retireActions.ToArray();
                _retireActions.Clear();
            }

            for (int i = 0; i < actions.Length; i++)
            {
                actions[i]();
            }
        }
    }
}

