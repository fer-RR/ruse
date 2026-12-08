namespace Ruse.App.Audio;

/// <summary>
/// Applies parameter writes that were queued while the render thread was busy.
/// Called at block boundaries, before an effect reads its configuration.
/// </summary>
internal static class RealtimeParameters
{
    internal static void Apply(IAudioProcessor processor)
    {
        if (processor is IParameterizedProcessor parameterized)
        {
            var parameters = parameterized.Parameters;
            for (int i = 0; i < parameters.Count; i++)
            {
                parameters[i].ApplyPending();
            }
        }

        if (processor is ChainProcessor chain)
        {
            var processors = chain.Processors;
            for (int i = 0; i < processors.Count; i++)
            {
                Apply(processors[i]);
            }
        }
        else if (processor is ParallelChainProcessor parallel)
        {
            var processors = parallel.Processors;
            for (int i = 0; i < processors.Count; i++)
            {
                Apply(processors[i]);
            }
        }
    }
}
