using NAudio.CoreAudioApi;

namespace Ruse.App.Audio;

public sealed partial class AudioGraph : IDisposable
{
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
}
