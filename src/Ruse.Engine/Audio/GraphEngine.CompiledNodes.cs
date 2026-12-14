using System.Diagnostics;
using System.Numerics;
using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

internal sealed partial class GraphEngine : IDisposable
{
    private sealed partial class CompiledGraph
    {
        public sealed class SourceState : IDisposable
        {

            private readonly SourceNode _source;
            private readonly SourceNode.Subscription _subscription;
            private readonly float[] _block;
            private float _lastLeft;
            private float _lastRight;
            private int _fadeInRemaining;
            private bool _starved;

            public SourceState(SourceNode source, int blockFrames)
            {
                _source = source;
                _subscription = source.Subscribe();
                _block = new float[Math.Max(1, blockFrames) * Channels];
                InputLatency = (int)Math.Round(
                    source.ResamplerLatencyMs * SampleRate / 1000.0);
                RefreshGroup();
            }

            public SourceNode Source => _source;
            public int InputLatency { get; }
            public float[] Block => _block;
            public float GroupGain { get; private set; } = 1f;
            public bool GroupMuted { get; private set; }
            public bool GroupSolo { get; private set; }

            public void RefreshGroup()
            {
                MixerGroupBus.Read(_source.GroupKey, out float gain, out bool muted, out bool solo);
                GroupGain = gain;
                GroupMuted = muted;
                GroupSolo = solo;
            }

            public bool IsFor(SourceNode source) => ReferenceEquals(_source, source);

            public void Read(bool anySoloSource)
            {
                int crossfadeFrames = AudioEngineConfig.CrossfadeFrames;
                if (_fadeInRemaining > crossfadeFrames)
                {
                    _fadeInRemaining = crossfadeFrames;
                }

                bool hadSignal = _lastLeft != 0f || _lastRight != 0f;
                int read = _subscription.Read(_block);
                if (read < _block.Length)
                {
                    int readFrames = read / Channels;
                    int missingFrames = (_block.Length - read) / Channels;
                    int fadeFrames = Math.Min(missingFrames, crossfadeFrames);
                    for (int frame = 0; frame < fadeFrames; frame++)
                    {
                        float fade = 1f - (frame / (float)crossfadeFrames);
                        int index = (readFrames + frame) * Channels;
                        _block[index] = _lastLeft * fade;
                        _block[index + 1] = _lastRight * fade;
                    }

                    int clearStart = (readFrames + fadeFrames) * Channels;
                    Array.Clear(_block, clearStart, _block.Length - clearStart);
                    _lastLeft = 0f;
                    _lastRight = 0f;
                    _starved = hadSignal;
                }
                else if (_starved)
                {
                    _fadeInRemaining = crossfadeFrames;
                    _starved = false;
                }

                if (_fadeInRemaining > 0)
                {
                    int fadeFrames = Math.Min(_block.Length / Channels, _fadeInRemaining);
                    for (int frame = 0; frame < fadeFrames; frame++)
                    {
                        float fade = 1f - (_fadeInRemaining / (float)crossfadeFrames);
                        int index = frame * Channels;
                        _block[index] *= fade;
                        _block[index + 1] *= fade;
                        _fadeInRemaining--;
                    }
                }

                if (read >= 2)
                {
                    _lastLeft = _block[read - 2];
                    _lastRight = _block[read - 1];
                }

                if (anySoloSource && !_source.Solo &&
                    (!MixerGroupBus.AnySourceSolo || !GroupSolo))
                {
                    Array.Clear(_block);
                    _lastLeft = 0f;
                    _lastRight = 0f;
                }
            }

            public void Dispose() => _subscription.Dispose();
        }

        public sealed class NodeInput
        {
            public SourceState? Source { get; init; }
            public NodeState? Upstream { get; init; }
            public DelayLine? Delay { get; set; }
            public volatile float LinkGain = 1f;
            public volatile float Pan;
            public volatile float DelayMs;
            public volatile bool Muted;
            public volatile bool Solo;
            public volatile bool BusB;
            public volatile bool Inverted;
            public VariableDelayLine? MixerDelay { get; init; }
            public volatile float AppliedGain = float.NaN;
            public volatile float AppliedPan = float.NaN;

            public int Latency => Source?.InputLatency ?? Upstream?.Latency ?? 0;
            public int UserDelayFrames => MixerDelay?.DelayFrames ?? 0;
        }

        public sealed class NodeState
        {
            private readonly ModifierNode _modifier;
            private readonly int _blockFrames;
            private readonly float[] _block;
            private readonly float[] _temp;
            private readonly float[] _sidechain;
            private readonly float[] _dry;
            private readonly float[] _input;
            private readonly Action? _latencyChanged;
            private int _latencyChangeSignaled;
            private IAudioProcessor[] _chain = Array.Empty<IAudioProcessor>();
            private float _wet;
            private float _appliedWidth = 1f;
            private bool _nonFiniteLogged;
            private int[] _effectRetry = Array.Empty<int>();
            private bool[] _effectReported = Array.Empty<bool>();

            public ModifierNode Modifier => _modifier;

            public NodeState(
                ModifierNode modifier,
                int blockFrames,
                float[] temp,
                float[] sidechain,
                float[] dry,
                float[] input,
                Action? latencyChanged = null)
            {
                _modifier = modifier;
                _blockFrames = Math.Max(1, blockFrames);
                int floats = _blockFrames * Channels;
                _block = new float[floats];
                _temp = temp;
                _sidechain = sidechain;
                _dry = dry;
                _input = input;
                _wet = modifier.Enabled ? 1f : 0f;
                _latencyChanged = latencyChanged;
                modifier.ClearChainFault();
            }

            public List<NodeInput> Inputs { get; } = new();
            public List<NodeInput> SidechainKeys { get; } = new();
            public bool IsFor(ModifierNode modifier) => ReferenceEquals(_modifier, modifier);
            public float SmoothedTimelineGate { get; set; } = 1f;
            public IAudioProcessor[] Chain
            {
                get => _chain;
                set
                {
                    _chain = value;
                    for (int i = 0; i < value.Length; i++)
                    {
                        (value[i] as INativeProcessor)?.ConfigureNative(
                            AudioEngineConfig.SampleRate, Channels);
                    }
                    if (_effectRetry.Length != value.Length)
                    {
                        _effectRetry = new int[value.Length];
                        _effectReported = new bool[value.Length];
                    }
                }
            }
            public int Latency { get; set; }
            public int ChainLatency { get; set; }
            public DelayLine? BypassDelay { get; set; }
            public bool HasNative { get; set; }
            public GraphTapWorker? TapWorker { get; set; }
            public bool HasSidechain { get; set; }
            public ParallelChainProcessor? ParallelChain { get; set; }
            public float[] Block => _block;

            public void Process()
            {
                bool firstInput = true;
                bool mixer = _modifier.IsMixer;
                bool anySolo = false;
                if (mixer)
                {
                    for (int i = 0; i < Inputs.Count; i++)
                    {
                        if (Inputs[i].Solo)
                        {
                            anySolo = true;
                            break;
                        }
                    }
                }

                float crossfade = mixer ? Math.Clamp(_modifier.MixerCrossfade, 0f, 1f) : 0f;
                float crossfadeAngle = crossfade * MathF.PI * 0.5f;
                float busAGain = MathF.Cos(crossfadeAngle);
                float busBGain = MathF.Sin(crossfadeAngle);
                int audibleInputs = 0;
                for (int i = 0; i < Inputs.Count; i++)
                {
                    var input = Inputs[i];
                    var source = input.Source;
                    ReadOnlySpan<float> block;
                    if (source != null)
                    {
                        float targetGain = source.Source.Muted || source.GroupMuted
                            ? 0f
                            : source.Source.Gain * source.GroupGain;
                        if (mixer)
                        {
                            targetGain *= input.LinkGain * (input.BusB ? busBGain : busAGain);
                            if (input.Muted || (anySolo && !input.Solo))
                            {
                                targetGain = 0f;
                            }

                            if (targetGain > 0.0001f)
                            {
                                audibleInputs++;
                            }

                            if (input.Inverted)
                            {
                                targetGain = -targetGain;
                            }
                        }

                        float targetPan = mixer ? Math.Clamp(input.Pan, -1f, 1f) : 0f;
                        float appliedPan = float.IsNaN(input.AppliedPan) ? targetPan : input.AppliedPan;
                        float panL = appliedPan > 0f ? 1f - appliedPan : 1f;
                        float panR = appliedPan < 0f ? 1f + appliedPan : 1f;

                        float applied = float.IsNaN(input.AppliedGain) ? targetGain : input.AppliedGain;
                        if (input.Delay != null)
                        {
                            source.Block.AsSpan().CopyTo(_temp);
                            input.Delay.Process(_temp, Channels);
                            block = _temp;
                        }
                        else
                        {
                            block = source.Block;
                        }

                        if (mixer && input.MixerDelay != null)
                        {
                            if (input.Delay == null)
                            {
                                block.CopyTo(_temp);
                            }

                            input.MixerDelay.Process(_temp, Channels);
                            block = _temp;
                        }

                        if (!mixer)
                        {
                            if (applied == targetGain)
                            {
                                if (targetGain == 1f)
                                {
                                    if (firstInput) block.CopyTo(_block);
                                    else Add(block);
                                }
                                else if (firstInput)
                                {
                                    CopyScaled(block, _block, targetGain);
                                }
                                else
                                {
                                    AddScaled(block, _block, targetGain);
                                }
                            }
                            else
                            {
                                float step = (targetGain - applied) / _blockFrames;
                                for (int frame = 0; frame < _blockFrames; frame++)
                                {
                                    applied += step;
                                    int index = frame * Channels;
                                    if (firstInput)
                                    {
                                        _block[index] = block[index] * applied;
                                        _block[index + 1] = block[index + 1] * applied;
                                    }
                                    else
                                    {
                                        _block[index] += block[index] * applied;
                                        _block[index + 1] += block[index + 1] * applied;
                                    }
                                }
                            }
                        }
                        else if (applied == targetGain && appliedPan == targetPan)
                        {
                            for (int frame = 0; frame < _blockFrames; frame++)
                            {
                                int index = frame * Channels;
                                float left = block[index] * targetGain * panL;
                                float right = block[index + 1] * targetGain * panR;
                                if (firstInput)
                                {
                                    _block[index] = left;
                                    _block[index + 1] = right;
                                }
                                else
                                {
                                    _block[index] += left;
                                    _block[index + 1] += right;
                                }
                            }
                        }
                        else
                        {
                            float step = (targetGain - applied) / _blockFrames;
                            float panStep = (targetPan - appliedPan) / _blockFrames;
                            for (int frame = 0; frame < _blockFrames; frame++)
                            {
                                applied += step;
                                appliedPan += panStep;
                                float framePanL = appliedPan > 0f ? 1f - appliedPan : 1f;
                                float framePanR = appliedPan < 0f ? 1f + appliedPan : 1f;
                                int index = frame * Channels;
                                float left = block[index] * applied * framePanL;
                                float right = block[index + 1] * applied * framePanR;
                                if (firstInput)
                                {
                                    _block[index] = left;
                                    _block[index + 1] = right;
                                }
                                else
                                {
                                    _block[index] += left;
                                    _block[index + 1] += right;
                                }
                            }
                        }

                        firstInput = false;
                        input.AppliedGain = targetGain;
                        input.AppliedPan = targetPan;
                    }
                    else if (input.Upstream is { } upstream)
                    {
                        if (input.Delay != null)
                        {
                            upstream.Block.AsSpan().CopyTo(_temp);
                            input.Delay.Process(_temp, Channels);
                            block = _temp;
                        }
                        else
                        {
                            block = upstream.Block;
                        }

                        if (mixer && input.MixerDelay != null)
                        {
                            if (input.Delay == null)
                            {
                                block.CopyTo(_temp);
                            }

                            input.MixerDelay.Process(_temp, Channels);
                            block = _temp;
                        }

                        if (!mixer)
                        {
                            if (firstInput) block.CopyTo(_block);
                            else Add(block);
                        }
                        else
                        {
                            float targetGain = input.LinkGain * (input.BusB ? busBGain : busAGain);
                            if (input.Muted || (anySolo && !input.Solo))
                            {
                                targetGain = 0f;
                            }

                            if (targetGain > 0.0001f)
                            {
                                audibleInputs++;
                            }

                            if (input.Inverted)
                            {
                                targetGain = -targetGain;
                            }

                            float targetPan = Math.Clamp(input.Pan, -1f, 1f);
                            float appliedPan = float.IsNaN(input.AppliedPan) ? targetPan : input.AppliedPan;
                            float panL = appliedPan > 0f ? 1f - appliedPan : 1f;
                            float panR = appliedPan < 0f ? 1f + appliedPan : 1f;
                            float applied = float.IsNaN(input.AppliedGain)
                                ? targetGain
                                : input.AppliedGain;
                            if (applied == targetGain && appliedPan == targetPan)
                            {
                                for (int frame = 0; frame < _blockFrames; frame++)
                                {
                                    int index = frame * Channels;
                                    float left = block[index] * targetGain * panL;
                                    float right = block[index + 1] * targetGain * panR;
                                    if (firstInput)
                                    {
                                        _block[index] = left;
                                        _block[index + 1] = right;
                                    }
                                    else
                                    {
                                        _block[index] += left;
                                        _block[index + 1] += right;
                                    }
                                }
                            }
                            else
                            {
                                float step = (targetGain - applied) / _blockFrames;
                                float panStep = (targetPan - appliedPan) / _blockFrames;
                                for (int frame = 0; frame < _blockFrames; frame++)
                                {
                                    applied += step;
                                    appliedPan += panStep;
                                    float framePanL = appliedPan > 0f ? 1f - appliedPan : 1f;
                                    float framePanR = appliedPan < 0f ? 1f + appliedPan : 1f;
                                    int index = frame * Channels;
                                    float left = block[index] * applied * framePanL;
                                    float right = block[index + 1] * applied * framePanR;
                                    if (firstInput)
                                    {
                                        _block[index] = left;
                                        _block[index + 1] = right;
                                    }
                                    else
                                    {
                                        _block[index] += left;
                                        _block[index + 1] += right;
                                    }
                                }
                            }

                            input.AppliedGain = targetGain;
                            input.AppliedPan = targetPan;
                        }

                        firstInput = false;
                    }
                }

                if (firstInput)
                {
                    Array.Clear(_block);
                }

                bool hasChainLatency = ChainLatency > 0;
                if (hasChainLatency)
                {
                    Array.Copy(_block, _dry, _block.Length);
                    BypassDelay?.Process(_dry, Channels);
                }

                float targetWet = _modifier.Enabled ? 1f : 0f;
                bool fade = Math.Abs(_wet - targetWet) > 1e-6f;
                if (targetWet == 0f && !fade)
                {
                    if (hasChainLatency)
                    {
                        Array.Copy(_dry, _block, _block.Length);
                    }

                    if (mixer)
                    {
                        _modifier.UpdateMixerMeter(_block, _blockFrames);
                    }

                    return;
                }

                if (fade && !hasChainLatency)
                {
                    Array.Copy(_block, _dry, _block.Length);
                }

                if (SidechainKeys.Count > 0 || HasSidechain)
                {
                    Array.Clear(_sidechain);
                }

                for (int i = 0; i < SidechainKeys.Count; i++)
                {
                    var key = SidechainKeys[i];
                    var keyBlock = key.Source?.Block ?? key.Upstream?.Block;
                    if (keyBlock == null)
                    {
                        continue;
                    }

                    float gain = key.Muted ? 0f : key.LinkGain * (key.Inverted ? -1f : 1f);
                    if (key.Delay != null)
                    {
                        keyBlock.AsSpan().CopyTo(_temp);
                        key.Delay.Process(_temp, Channels);
                        for (int s = 0; s < _sidechain.Length; s++)
                        {
                            _sidechain[s] += _temp[s] * gain;
                        }
                    }
                    else
                    {
                        for (int s = 0; s < _sidechain.Length; s++)
                        {
                            _sidechain[s] += keyBlock[s] * gain;
                        }
                    }
                }

                if (Chain.Length > 0)
                {
                    Array.Copy(_block, _input, _block.Length);
                }

                for (int i = 0; i < Chain.Length; i++)
                {
                    RealtimeParameters.Apply(Chain[i]);
                    if (_effectRetry[i] > 0)
                    {
                        // Bypass only the failing effect for a few blocks, then
                        // retry instead of leaving the whole chain dead until a
                        // recompile.
                        _effectRetry[i]--;
                        continue;
                    }

                    try
                    {
                        Array.Copy(_block, _temp, _block.Length);
                        if (Chain[i] is ISidechainProcessor sidechain)
                        {
                            sidechain.SetSidechain(_sidechain, _blockFrames);
                        }

                        Chain[i].Process(_block, _blockFrames);
                        _effectReported[i] = false;
                    }
                    catch (Exception ex)
                    {
                        // Restore the block before this effect so one broken
                        // instance cannot take the rest of the chain down.
                        Array.Copy(_temp, _block, _block.Length);
                        _effectRetry[i] = 64;
                        Chain[i].Reset();
                        _modifier.ReportChainFault();
                        if (!_effectReported[i])
                        {
                            _effectReported[i] = true;
                            AudioFaultLog.ReportEffectFault(_modifier.Title, ex);
                        }
                    }
                }

                int chainLatency = 0;
                for (int i = 0; i < Chain.Length; i++)
                {
                    chainLatency += Chain[i].LatencySamples;
                }

                if (chainLatency != ChainLatency &&
                    _latencyChanged != null &&
                    Interlocked.Exchange(ref _latencyChangeSignaled, 1) == 0)
                {
                    // A runtime latency change invalidates the graph's delay
                    // compensation. Rebuild off the render thread.
                    _latencyChanged();
                }
                else if (chainLatency == ChainLatency)
                {
                    Volatile.Write(ref _latencyChangeSignaled, 0);
                }

                if (mixer)
                {
                    if (_modifier.MixerAutoGain && audibleInputs > 1)
                    {
                        float norm = 1f / MathF.Sqrt(audibleInputs);
                        for (int s = 0; s < _block.Length; s++)
                        {
                            _block[s] *= norm;
                        }
                    }

                    float width = Math.Clamp(_modifier.MixerWidth, 0f, 2f);
                    if (Math.Abs(width - _appliedWidth) > 1e-6f)
                    {
                        float step = (width - _appliedWidth) / _blockFrames;
                        for (int frame = 0; frame < _blockFrames; frame++)
                        {
                            _appliedWidth += step;
                            int index = frame * Channels;
                            float mid = (_block[index] + _block[index + 1]) * 0.5f;
                            float side = (_block[index] - _block[index + 1]) * 0.5f * _appliedWidth;
                            _block[index] = mid + side;
                            _block[index + 1] = mid - side;
                        }

                        _appliedWidth = width;
                    }
                    else if (Math.Abs(_appliedWidth - 1f) > 1e-4f)
                    {
                        for (int frame = 0; frame < _blockFrames; frame++)
                        {
                            int index = frame * Channels;
                            float mid = (_block[index] + _block[index + 1]) * 0.5f;
                            float side = (_block[index] - _block[index + 1]) * 0.5f * _appliedWidth;
                            _block[index] = mid + side;
                            _block[index + 1] = mid - side;
                        }
                    }
                }

                bool finite = true;
                for (int s = 0; s < _block.Length; s++)
                {
                    if (!float.IsFinite(_block[s]))
                    {
                        finite = false;
                        break;
                    }
                }

                if (!finite)
                {
                    // A recursive effect that hits NaN would otherwise stay
                    // poisoned forever. Reset the chain and emit one silent block.
                    for (int i = 0; i < Chain.Length; i++)
                    {
                        Chain[i].Reset();
                    }

                    Array.Clear(_block);
                    if (!_nonFiniteLogged)
                    {
                        _nonFiniteLogged = true;
                        AudioFaultLog.ReportEffectWarning(_modifier.Title);
                    }
                }

                if (fade)
                {
                    float step = (targetWet - _wet) / _blockFrames;
                    for (int frame = 0; frame < _blockFrames; frame++)
                    {
                        _wet += step;
                        int index = frame * Channels;
                        _block[index] = _dry[index] + (_block[index] - _dry[index]) * _wet;
                        _block[index + 1] = _dry[index + 1] + (_block[index + 1] - _dry[index + 1]) * _wet;
                    }

                    _wet = targetWet;
                }

                if (mixer)
                {
                    _modifier.UpdateMixerMeter(_block, _blockFrames);
                }

                TapWorker?.Feed(_block);
            }

            /// <summary>Measures the post-gate block used by VST activity cables.</summary>
            public void MeasureOutput()
            {
                if (!_modifier.MeterOutput)
                {
                    return;
                }

                float peak = 0f;
                for (int i = 0; i < _block.Length; i++)
                {
                    float sample = _block[i];
                    if (!float.IsFinite(sample))
                    {
                        peak = 0f;
                        break;
                    }

                    float absolute = sample < 0f ? -sample : sample;
                    if (absolute > peak)
                    {
                        peak = absolute;
                    }
                }

                _modifier.UpdateOutputLevel(peak, _blockFrames);
            }

            private void Add(ReadOnlySpan<float> source) => AddInto(_block, source);
        }
    }
}
