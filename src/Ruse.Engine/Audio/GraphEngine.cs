using System.Diagnostics;
using System.Numerics;
using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>
/// Single real-time graph renderer. One thread evaluates every source and
/// modifier once per block and fills one ring per output; output pumps only
/// consume those rings. Taps read the modifier's post-effect block through a
/// worker, so an analyser never causes the effect chain to run twice.
/// </summary>
internal sealed partial class GraphEngine : IDisposable
{
    private readonly AudioGraph _graph;

    // Structure lock: serializes graph mutation with CompiledGraph construction
    // and the snapshot pointer swap. The render loop never takes this lock; it
    // only leases the published snapshot, so audio is never blocked by edits.
    private readonly object _sync = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Action _wakeCallback;
    private System.Runtime.GCLatencyMode _previousLatencyMode = System.Runtime.GCLatencyMode.Interactive;
    private bool _latencyModeSet;
    private Thread? _thread;
    private volatile bool _running;
    private volatile CompiledGraph? _compiled;
    private long _lastTapTick;
    private bool _disposed;
    private AudioWatchdogToken? _watchdog;

    internal int TapWorkerCount
    {
        get
        {
            lock (_sync)
            {
                return _compiled?.TapWorkers.Count ?? 0;
            }
        }
    }

    internal long TapDroppedFrames
    {
        get
        {
            var compiled = _compiled;
            if (compiled == null)
            {
                return 0;
            }

            long total = 0;
            for (int i = 0; i < compiled.TapWorkers.Count; i++)
            {
                total += compiled.TapWorkers[i].DroppedFrames;
            }

            return total;
        }
    }

    internal GraphEngine(AudioGraph graph)
    {
        _graph = graph;
        _wakeCallback = () => _wake.Set();
    }

    internal void Start()
    {
        lock (_sync)
        {
            if (_running || _disposed)
            {
                return;
            }

            _running = true;
            AudioFaultLog.WarmUp();
            if (!_latencyModeSet)
            {
                try
                {
                    // Keep gen2 collections short while audio is live; a long
                    // pause can outlast the engine ring cushion.
                    _previousLatencyMode = System.Runtime.GCSettings.LatencyMode;
                    System.Runtime.GCSettings.LatencyMode =
                        System.Runtime.GCLatencyMode.SustainedLowLatency;
                    _latencyModeSet = true;
                }
                catch (InvalidOperationException)
                {
                }
            }
            CompileLocked();
            _watchdog = AudioThreadWatchdog.Register("GraphEngine", TimeSpan.FromSeconds(5), OnWatchdogStall);
            AudioRealtime.Activate();
            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "GraphEngine",
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.Start();
            _wake.Set();
        }
    }

    private void OnWatchdogStall()
    {
        AppLog.Error("The graph renderer stopped making progress.");
        OutputNode[] outputs;
        lock (_sync)
        {
            outputs = _graph.Outputs.ToArray();
        }

        foreach (OutputNode output in outputs)
        {
            output.NotifyStalled("The graph renderer stopped responding.");
        }
    }

    internal void RenderOnceForTest()
    {
        CompiledGraph? compiled;
        lock (_sync)
        {
            if (_compiled == null)
            {
                CompileLocked();
            }

            compiled = _compiled;
        }

        if (compiled == null || !compiled.TryAcquire())
        {
            return;
        }

        bool activated = false;
        if (!AudioRealtime.IsActive)
        {
            AudioRealtime.Activate();
            activated = true;
        }

        AudioRealtime.EnterRenderThread();
        try
        {
            compiled.ForceRenderForTest();
            compiled.Render();
        }
        finally
        {
            AudioRealtime.ExitRenderThread();
            compiled.Release();
            if (activated)
            {
                AudioRealtime.Deactivate();
                AudioRealtime.FlushPending();
            }
        }
    }

    internal bool Stop()
    {
        Thread? thread;
        CompiledGraph? old;
        lock (_sync)
        {
            if (!_running && _thread == null)
            {
                return true;
            }

            _running = false;
            thread = _thread;
            _thread = null;
            old = _compiled;
            _compiled = null;
            foreach (var output in _graph.Outputs)
            {
                if (ReferenceEquals(output.EngineWake, _wakeCallback))
                {
                    output.EngineWake = null;
                }

                output.EngineInvalidate = null;
            }

            _wake.Set();
            _watchdog?.Dispose();
            _watchdog = null;
        }

        if (old != null)
        {
            RetireCompiled(old, null);
        }

        if (_latencyModeSet)
        {
            try
            {
                System.Runtime.GCSettings.LatencyMode = _previousLatencyMode;
            }
            catch (InvalidOperationException)
            {
            }

            _latencyModeSet = false;
        }

        return thread == null || thread.Join(1000);
    }

    /// <summary>Rebuilds the processing snapshot after a graph change.</summary>
    /// <param name="afterDrain">
    /// Cleanup that must wait until no renderer still holds the old snapshot.
    /// Used to dispose removed nodes only after the audio thread has let go.
    /// </param>
    internal void Invalidate(Action? afterDrain = null)
    {
        // Compile under the same lock that serializes graph mutations. The
        // renderer never takes this lock; it only leases the published
        // snapshot, so this does not block audio.
        lock (_sync)
        {
            if (_running)
            {
                CompileLocked(afterDrain);
            }
            else
            {
                afterDrain?.Invoke();
            }
        }
    }

    private static void RetireCompiled(CompiledGraph graph, Action? afterDrain)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            graph.Dispose();
            if (afterDrain != null)
            {
                graph.Retire(afterDrain);
            }
        });
    }

    /// <summary>Serializes a graph mutation with snapshot swaps.</summary>
    internal void RetireCurrent(Action action)
    {
        CompiledGraph? current;
        lock (_sync)
        {
            current = _compiled;
        }

        if (current != null)
        {
            current.Retire(action);
        }
        else
        {
            action();
        }
    }

    /// <summary>
    /// Serializes a graph mutation with snapshot construction and swaps. It does
    /// not stop the renderer; the renderer keeps using the current snapshot.
    /// </summary>
    internal void RunExclusive(Action action)
    {
        lock (_sync)
        {
            action();
        }
    }

    internal void UpdateModifierSend(ModifierNode modifier, float send)
    {
        lock (_sync)
        {
            _compiled?.UpdateModifierSend(modifier, send);
        }
    }

    internal void UpdateModifierOutputGain(ModifierNode modifier, OutputNode output, float gain)
    {
        lock (_sync)
        {
            _compiled?.UpdateModifierOutputGain(modifier, output, gain);
        }
    }

    internal void UpdateRouteGain(SourceNode source, OutputNode output, float gain)
    {
        lock (_sync)
        {
            _compiled?.UpdateRouteGain(source, output, gain);
        }
    }

    internal void UpdateMixerInput(ModifierNode mixer, SourceNode? source, ModifierNode? upstream,
        ModifierNode.MixerInputSettings settings)
    {
        lock (_sync)
        {
            _compiled?.UpdateMixerInput(mixer, source, upstream, settings);
        }
    }

    private void CompileLocked(Action? afterDrain = null)
    {
        try
        {
            var next = new CompiledGraph(_graph, _wakeCallback, AudioEngineConfig.BlockFrames, () => Invalidate());
            var old = _compiled;
            _compiled = next;
            if (old == null)
            {
                afterDrain?.Invoke();
            }
            else
            {
                // Disposing the old graph may join tap workers. Never do that
                // while the UI thread holds _sync; hand it to the pool.
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    old.Dispose();
                    if (afterDrain != null)
                    {
                        old.Retire(afterDrain);
                    }
                });
            }

            _wake.Set();
        }
        catch (Exception ex)
        {
            // Keep the previous graph running rather than silencing the app on
            // a transient compile error (for example a device removed mid-edit).
            AppLog.Error("The graph renderer could not build the processing graph.", ex);
            RetireAfterFailedCompile(afterDrain);
        }
    }

    private void RetireAfterFailedCompile(Action? afterDrain)
    {
        if (afterDrain == null)
        {
            return;
        }

        CompiledGraph? current;
        lock (_sync)
        {
            current = _compiled;
        }

        if (current != null)
        {
            current.Retire(afterDrain);
        }
        else
        {
            afterDrain();
        }
    }

    private void Loop()
    {
        TimeBeginPeriod(1);
        using var mmcss = MmcssScope.Enter(priority: AvrtPriority.Critical);
        AudioRealtime.EnterRenderThread();
        try
        {
            while (_running)
            {
                _watchdog?.Beat();
                bool rendered = false;
                int waitMs = 20;
                CompiledGraph? compiled = _compiled;
                if (!_running)
                {
                    break;
                }

                if (compiled == null)
                {
                    _wake.WaitOne(20);
                    continue;
                }

                if (!compiled.TryAcquire())
                {
                    Thread.Yield();
                    continue;
                }

                try
                {
                    if (compiled.HasRunningOutputs)
                    {
                        int guard = 0;
                        while (_running && compiled.NeedsData && guard++ < 8)
                        {
                            compiled.Render();
                            rendered = true;
                        }
                    }
                    else if (compiled.HasTapWorkers)
                    {
                        waitMs = 5;
                        long now = Environment.TickCount64;
                        if (now - _lastTapTick >= 5)
                        {
                            compiled.Render();
                            _lastTapTick = now;
                            rendered = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    AudioFaultLog.ReportGraphFault(ex);
                }
                finally
                {
                    compiled.Release();
                }

                if (rendered)
                {
                    continue;
                }

                _wake.WaitOne(waitMs);
            }
        }
        finally
        {
            TimeEndPeriod(1);
            AudioRealtime.ExitRenderThread();
            AudioRealtime.Deactivate();
            AudioRealtime.FlushPending();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (Stop())
        {
            _wake.Dispose();
        }
        else
        {
            // The render thread may still be inside WaitOne. Disposing the
            // event now would turn a slow stop into an ObjectDisposedException
            // on the audio thread, so keep it alive for this process.
            AppLog.Warning("Graph renderer did not stop in time; leaving its wake event undisposed.");
        }
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);
}

