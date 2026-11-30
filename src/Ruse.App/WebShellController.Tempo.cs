using Ruse.App.Audio;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    /// <summary>
    /// Pushes the current project tempo into effects that follow it (for
    /// example the granular delay's synced division).
    /// </summary>
    private void SyncTempoToProcessors()
    {
        double bpm = Math.Clamp(_timeline?.Project.Tempo ?? 120.0, 20.0, 300.0);
        foreach (var entry in _nodes.Values)
        {
            if (entry.Modifier != null)
            {
                SyncTempoToProcessors(entry.Modifier.Processors, bpm);
            }
        }
    }

    private static void SyncTempoToProcessors(IEnumerable<IAudioProcessor> processors, double bpm)
    {
        foreach (var processor in processors)
        {
            if (processor is ITempoAwareProcessor tempo)
            {
                tempo.SetTempo(bpm);
            }
            else if (processor is ChainProcessor chain)
            {
                SyncTempoToProcessors(chain.Processors, bpm);
            }
        }
    }
}
