using System.Diagnostics;
using System.Numerics;
using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

internal sealed partial class GraphEngine : IDisposable
{
    private sealed partial class CompiledGraph
    {
        public sealed class OutputContribution
        {
            public SourceState? Source { get; init; }
            public NodeState? Modifier { get; init; }
            public volatile float Gain;
            public DelayLine? Delay { get; set; }
            public volatile float AppliedGain = float.NaN;

            public int Latency => Source != null
                ? Source.InputLatency
                : Modifier?.Latency ?? 0;
        }

        public sealed class OutputState
        {
            private readonly OutputNode _output;
            private readonly int _blockFrames;
            private readonly float[] _mix;
            private readonly float[] _temp;
            private float _volumeGain;
            private float _soloGate = 1f;
            private float _groupGain = 1f;
            private bool _groupMuted;
            private bool _groupSolo;
            private bool _firstBlock = true;

            public OutputState(OutputNode output, int blockFrames, float[] mix, float[] temp)
            {
                _output = output;
                _blockFrames = Math.Max(1, blockFrames);
                _mix = mix;
                _temp = temp;
                RefreshGroup();
                _volumeGain = output.Muted || OutputNode.MasterMuted || _groupMuted
                    ? 0f
                    : output.Volume * OutputNode.MasterGain * _groupGain;
                _soloGate = MixerGroupBus.AnyOutputSolo && !output.Solo && !_groupSolo
                    ? 0f
                    : 1f;
            }

            public void RefreshGroup()
            {
                MixerGroupBus.Read(_output.GroupKey, out float gain, out bool muted, out bool solo);
                _groupGain = gain;
                _groupMuted = muted;
                _groupSolo = solo;
            }

            public OutputNode Output => _output;
            public List<OutputContribution> Contributions { get; } = new();
            public bool GroupSolo => _groupSolo;

            public void Render(bool anySoloOutput)
            {
                bool suppressed = anySoloOutput && !_output.Solo &&
                    (!MixerGroupBus.AnyOutputSolo || !_groupSolo);
                if (suppressed && _soloGate <= 0.0001f)
                {
                    Array.Clear(_mix);
                    _output.SetMixResult(0f, 0f, -60f, -60f, false);
                    Submit();
                    return;
                }

                Array.Clear(_mix);
                for (int i = 0; i < Contributions.Count; i++)
                {
                    var contribution = Contributions[i];
                    if (contribution.Source is { } source)
                    {
                        float targetGain = source.Source.Muted || source.GroupMuted
                            ? 0f
                            : contribution.Gain * source.Source.Gain * source.GroupGain;
                        float applied = float.IsNaN(contribution.AppliedGain)
                            ? targetGain
                            : contribution.AppliedGain;
                        if (targetGain == 0f && applied == 0f && contribution.Delay == null)
                        {
                            contribution.AppliedGain = 0f;
                            continue;
                        }

                        source.Block.AsSpan().CopyTo(_temp);
                        contribution.Delay?.Process(_temp, Channels);
                        if (applied == targetGain)
                        {
                            if (targetGain == 1f)
                            {
                                Add(_temp);
                            }
                            else
                            {
                                AddScaled(_temp, _mix, targetGain);
                            }
                        }
                        else
                        {
                            float step = (targetGain - applied) / _blockFrames;
                            for (int frame = 0; frame < _blockFrames; frame++)
                            {
                                applied += step;
                                int index = frame * Channels;
                                _mix[index] += _temp[index] * applied;
                                _mix[index + 1] += _temp[index + 1] * applied;
                            }
                        }

                        contribution.AppliedGain = targetGain;
                    }
                    else if (contribution.Modifier is { } modifier)
                    {
                        float targetGain = contribution.Gain;
                        float applied = float.IsNaN(contribution.AppliedGain)
                            ? targetGain
                            : contribution.AppliedGain;
                        if (targetGain == 0f && applied == 0f && contribution.Delay == null)
                        {
                            contribution.AppliedGain = 0f;
                            continue;
                        }

                        modifier.Block.AsSpan().CopyTo(_temp);
                        contribution.Delay?.Process(_temp, Channels);
                        if (applied == targetGain)
                        {
                            if (targetGain == 1f)
                            {
                                Add(_temp);
                            }
                            else
                            {
                                AddScaled(_temp, _mix, targetGain);
                            }
                        }
                        else
                        {
                            float step = (targetGain - applied) / _blockFrames;
                            for (int frame = 0; frame < _blockFrames; frame++)
                            {
                                applied += step;
                                int index = frame * Channels;
                                _mix[index] += _temp[index] * applied;
                                _mix[index + 1] += _temp[index + 1] * applied;
                            }
                        }

                        contribution.AppliedGain = targetGain;
                    }
                }

                bool clipped = false;
                for (int i = 0; i < _mix.Length; i++)
                {
                    if (!float.IsFinite(_mix[i]))
                    {
                        _mix[i] = 0f;
                        clipped = true;
                    }
                }

                float targetVolume = _output.Muted || OutputNode.MasterMuted ||
                    _groupMuted
                    ? 0f
                    : _output.Volume * OutputNode.MasterGain * _groupGain;

                if (targetVolume != _volumeGain)
                {
                    float step = (targetVolume - _volumeGain) / _mix.Length;
                    for (int i = 0; i < _mix.Length; i++)
                    {
                        _volumeGain += step;
                        _mix[i] *= _volumeGain;
                    }

                    _volumeGain = targetVolume;
                }
                else if (targetVolume != 1f)
                {
                    ScaleInto(_mix, targetVolume);
                }

                // Ramp solo suppression instead of muting non-solo outputs
                // with a hard step.
                float targetSoloGate = suppressed ? 0f : 1f;
                if (Math.Abs(targetSoloGate - _soloGate) > 1e-6f)
                {
                    float step = (targetSoloGate - _soloGate) / _blockFrames;
                    for (int frame = 0; frame < _blockFrames; frame++)
                    {
                        _soloGate += step;
                        int index = frame * Channels;
                        _mix[index] *= _soloGate;
                        _mix[index + 1] *= _soloGate;
                    }

                    _soloGate = targetSoloGate;
                }
                else if (_soloGate != 1f)
                {
                    ScaleInto(_mix, _soloGate);
                }

                if (OutputNode.ClipGuardEnabled)
                {
                    _output.ApplyClipGuard(_mix, _blockFrames);
                }
                else
                {
                    _output.ClipGuardActive = false;
                }

                double sumLeft = 0;
                double sumRight = 0;
                int frames = Math.Max(1, _mix.Length / 2);
                for (int i = 0; i < _mix.Length; i++)
                {
                    float sample = _mix[i];
                    if (!float.IsFinite(sample))
                    {
                        sample = 0f;
                        _mix[i] = 0f;
                        clipped = true;
                    }
                    else if (sample > 1f)
                    {
                        sample = 1f;
                        _mix[i] = 1f;
                        clipped = true;
                    }
                    else if (sample < -1f)
                    {
                        sample = -1f;
                        _mix[i] = -1f;
                        clipped = true;
                    }

                    if ((i & 1) == 0) sumLeft += sample * sample;
                    else sumRight += sample * sample;
                }

                double meanLeft = sumLeft / frames;
                double meanRight = sumRight / frames;
                float meterLeft = Math.Min(1.0f, MathF.Sqrt((float)meanLeft) * 3f);
                float meterRight = Math.Min(1.0f, MathF.Sqrt((float)meanRight) * 3f);
                float dbLeft = (float)(10.0 * Math.Log10(Math.Max(1e-12, meanLeft)));
                float dbRight = (float)(10.0 * Math.Log10(Math.Max(1e-12, meanRight)));
                _output.SetMixResult(
                    float.IsFinite(meterLeft) ? meterLeft : 0f,
                    float.IsFinite(meterRight) ? meterRight : 0f,
                    float.IsFinite(dbLeft) ? dbLeft : -60f,
                    float.IsFinite(dbRight) ? dbRight : -60f,
                    clipped);
                Submit();
            }

            private void Submit()
            {
                _output.SubmitEngineBlock(_mix, _firstBlock);
                _firstBlock = false;
            }

            private void Add(float[] source) => AddInto(_mix, source);
        }
    }
}
