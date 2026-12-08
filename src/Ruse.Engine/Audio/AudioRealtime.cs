using System.Collections.Concurrent;

namespace Ruse.App.Audio;

/// <summary>
/// Marks the thread that renders audio and collects parameter writes made from
/// other threads. Effect parameters are usually tiny volatile fields, but some
/// setters (NAudio effects, native plugins, EQ tables) are not safe to run while
/// the render thread is inside <c>Process</c>. Those writes are applied at the
/// next block boundary instead.
/// </summary>
internal static class AudioRealtime
{
    [ThreadStatic]
    private static bool _onRenderThread;

    private static int _renderers;
    private static readonly ConcurrentDictionary<AudioParameter, byte> Pending = new();

    internal static bool OnRenderThread => _onRenderThread;

    /// <summary>True while a graph renderer owns audio processors.</summary>
    internal static bool IsActive => Volatile.Read(ref _renderers) > 0;

    internal static void EnterRenderThread() => _onRenderThread = true;

    internal static void ExitRenderThread() => _onRenderThread = false;

    internal static void Activate() => Interlocked.Increment(ref _renderers);

    internal static void Deactivate() => Interlocked.Decrement(ref _renderers);

    internal static void Track(AudioParameter parameter) => Pending.TryAdd(parameter, 0);

    /// <summary>
    /// Applies deferred writes without a live renderer. Only call after the
    /// render thread has stopped (or before it starts).
    /// </summary>
    internal static void FlushPending()
    {
        foreach (AudioParameter parameter in Pending.Keys)
        {
            parameter.ApplyPending();
        }
    }
}
