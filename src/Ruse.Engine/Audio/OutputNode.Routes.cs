using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Ruse.App.Audio;

public sealed partial class OutputNode : IDisposable
{
    public sealed class Route : IDisposable
    {
        private RouteChain _chain = new(
            Array.Empty<IAudioProcessor>(),
            Array.Empty<ParameterBinding>(),
            compensation: null,
            ownsInstances: true);

        public required SourceNode Source { get; init; }
        public float Gain { get; set; } = 1.0f;
        public bool Muted { get; set; }

        /// <summary>
        /// This route's private copy of the source's audio. Taking a copy per
        /// route is what lets one source feed several outputs: without it the
        /// outputs would take turns pulling from the same queue and each would
        /// hear only part of the signal.
        /// </summary>
        private readonly object _subscriptionGate = new();
        private volatile SourceNode.Subscription? _subscription;
        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>
        /// Null after <see cref="Dispose"/>: a dead route must never lazily
        /// recreate a subscription, or it would steal audio from the source.
        /// </summary>
        public SourceNode.Subscription? Subscription
        {
            get
            {
                var subscription = _subscription;
                if (subscription != null)
                {
                    return subscription;
                }

                lock (_subscriptionGate)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return null;
                    }

                    return _subscription ??= Source.Subscribe();
                }
            }
        }

        public void Dispose()
        {
            SourceNode.Subscription? subscription;
            lock (_subscriptionGate)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                subscription = _subscription;
                _subscription = null;
            }

            RouteChain empty = new(
                Array.Empty<IAudioProcessor>(),
                Array.Empty<ParameterBinding>(),
                compensation: null,
                ownsInstances: true);
            RouteChain old = Interlocked.Exchange(ref _chain, empty);
            old.Retire(disposeInstances: true);
            subscription?.Dispose();
        }

        /// <summary>
        /// The chain's authoritative processors, owned by the modifiers. The UI
        /// edits their parameters; shared native processors are also processed
        /// directly, managed effects are cloned into per-route instances.
        /// </summary>
        public IAudioProcessor[] Templates { get; private set; } = Array.Empty<IAudioProcessor>();

        /// <summary>
        /// Per-route effect instances with private state, so a modifier feeding
        /// several routes no longer smears filter/delay state between them.
        /// Replaced (never mutated in place) when the chain changes.
        /// </summary>
        public IAudioProcessor[] Processors
        {
            get => Volatile.Read(ref _chain).Instances;
            set
            {
                var processors = value ?? Array.Empty<IAudioProcessor>();
                RouteChain replacement = new(
                    processors,
                    Array.Empty<ParameterBinding>(),
                    compensation: null,
                    ownsInstances: true);
                RouteChain old = Interlocked.Exchange(ref _chain, replacement);
                InherentLatencyFrames = SumLatency(processors);
                CompensationFrames = 0;
                old.Retire(disposeInstances: true);
            }
        }

        /// <summary>Latency this route's own effects introduce, in frames.</summary>
        public int InherentLatencyFrames { get; private set; }

        /// <summary>Extra alignment delay applied so parallel routes sum in phase.</summary>
        public int CompensationFrames { get; private set; }

        /// <summary>
        /// Installs a chain: clones managed effects into private instances, reuses
        /// shared native processors, mirrors parameters and inserts the alignment
        /// delay for this route.
        /// </summary>
        public void SetChain(IAudioProcessor[] templates, int compensationFrames)
        {
            var templateArray = templates ?? Array.Empty<IAudioProcessor>();
            int latency = SumLatency(templateArray);
            int compensation = Math.Max(0, compensationFrames);

            bool sameChain = Templates.Length == templateArray.Length;
            for (int i = 0; sameChain && i < templateArray.Length; i++)
            {
                sameChain = ReferenceEquals(Templates[i], templateArray[i]);
            }

            if (sameChain)
            {
                InherentLatencyFrames = latency;
                CompensationFrames = compensation;
                RouteChain current = Volatile.Read(ref _chain);
                if (current.CompensationFrames == compensation)
                {
                    return;
                }
            }

            var instances = new IAudioProcessor[templateArray.Length];
            for (int i = 0; i < templateArray.Length; i++)
            {
                // Native plugins own global state and are intentionally shared.
                instances[i] = templateArray[i] is ISharedProcessor
                    ? templateArray[i]
                    : Clone(templateArray[i]);
            }

            var bindings = BuildBindings(templateArray, instances);
            RouteChain replacement = new(
                instances,
                bindings,
                compensation > 0 ? new DelayLine(compensation, 2) : null,
                ownsInstances: true);
            Templates = templateArray;
            InherentLatencyFrames = latency;
            CompensationFrames = compensation;
            RouteChain old = Interlocked.Exchange(ref _chain, replacement);
            old.Retire(disposeInstances: true);
        }

        /// <summary>
        /// Runs the effect chain and any alignment delay on one block. Called on
        /// the output's render thread.
        /// </summary>
        public void Process(Span<float> block, int frames, int channels)
        {
            RouteChain? chain = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                RouteChain candidate = Volatile.Read(ref _chain);
                if (candidate.TryAcquire())
                {
                    chain = candidate;
                    break;
                }
            }

            if (chain == null)
            {
                return;
            }

            try
            {
                SyncParameters(chain.Bindings);

                var instances = chain.Instances;
                for (int i = 0; i < instances.Length; i++)
                {
                    // A null entry should never survive SetChain, but never take the
                    // audio thread down if a future chain builder publishes early.
                    instances[i]?.Process(block, frames);
                }

                chain.Compensation?.Process(block, channels);
            }
            finally
            {
                chain.Release();
            }
        }

        // Parameters are edited on the template, so mirror values that changed
        // across the block boundary — allocation-free and only on real edits.
        internal static void SyncParameters(ParameterBinding[] bindings)
        {
            for (int i = 0; i < bindings.Length; i++)
            {
                var binding = bindings[i];
                binding.Source.ApplyPending();
                float value = binding.Source.Get();
                if (value != binding.Last)
                {
                    binding.Target.Set(value);
                    binding.Last = value;
                }
            }
        }

        private static int SumLatency(IAudioProcessor[] processors)
        {
            int total = 0;
            for (int i = 0; i < processors.Length; i++)
            {
                total += processors[i].LatencySamples;
            }

            return total;
        }

        internal static IAudioProcessor Clone(IAudioProcessor template)
        {
            try
            {
                return PresetSerializer.CreateProcessor(PresetSerializer.SerializeProcessor(template)) ?? template;
            }
            catch
            {
                // Unregistered test-only processors fall back to being shared.
                return template;
            }
        }

        private static void DisposeInstances(IAudioProcessor[] instances)
        {
            if (instances.Length == 0)
            {
                return;
            }

            var seen = new HashSet<IAudioProcessor>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < instances.Length; i++)
            {
                var instance = instances[i];
                if (instance is null || instance is ISharedProcessor || !seen.Add(instance))
                {
                    continue;
                }

                (instance as IDisposable)?.Dispose();
            }
        }

        internal static ParameterBinding[] BuildBindings(IAudioProcessor[] templates, IAudioProcessor[] instances)
        {
            var bindings = new List<ParameterBinding>();
            for (int i = 0; i < templates.Length && i < instances.Length; i++)
            {
                if (ReferenceEquals(templates[i], instances[i]))
                {
                    continue;
                }

                if (templates[i] is not IParameterizedProcessor source ||
                    instances[i] is not IParameterizedProcessor target)
                {
                    continue;
                }

                foreach (var parameter in source.Parameters)
                {
                    var match = target.Parameters.FirstOrDefault(p => p.Name == parameter.Name);
                    if (match == null)
                    {
                        continue;
                    }

                    float value = parameter.Get();
                    match.Set(value);
                    bindings.Add(new ParameterBinding { Source = parameter, Target = match, Last = value });
                }
            }

            return bindings.ToArray();
        }

        private sealed class RouteChain
        {
            private int _leases = 1;
            private int _retired;
            private int _disposed;
            private bool _ownsInstances;

            public RouteChain(
                IAudioProcessor[] instances,
                ParameterBinding[] bindings,
                DelayLine? compensation,
                bool ownsInstances)
            {
                Instances = instances;
                Bindings = bindings;
                Compensation = compensation;
                CompensationFrames = compensation?.Frames ?? 0;
                _ownsInstances = ownsInstances;
            }

            public IAudioProcessor[] Instances { get; }
            public ParameterBinding[] Bindings { get; }
            public DelayLine? Compensation { get; }
            public int CompensationFrames { get; }

            public bool TryAcquire()
            {
                Interlocked.Increment(ref _leases);
                if (Volatile.Read(ref _retired) == 0)
                {
                    return true;
                }

                Release();
                return false;
            }

            public void Release()
            {
                if (Interlocked.Decrement(ref _leases) == 0 &&
                    Volatile.Read(ref _retired) != 0 &&
                    _ownsInstances &&
                    Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    // The last lease is normally released on a render thread.
                    // Disposing a reverb/pitch shifter there can free buffers
                    // or call native code; hand teardown to the pool.
                    ThreadPool.QueueUserWorkItem(
                        static state => DisposeInstances((IAudioProcessor[])state!),
                        Instances);
                }
            }

            public void Retire(bool disposeInstances)
            {
                _ownsInstances = disposeInstances;
                if (Interlocked.Exchange(ref _retired, 1) != 0)
                {
                    return;
                }

                Release();
            }
        }

        internal sealed class ParameterBinding
        {
            public required AudioParameter Source { get; init; }
            public required AudioParameter Target { get; init; }
            public float Last { get; set; }
        }
    }
}
