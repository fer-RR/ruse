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
    // A render spike larger than this is either a bad graph or an OS
    // suspension. Cap the feed-forward headroom so a single outlier cannot
    // add unbounded monitoring latency.
    internal const double MaxRenderHeadroomMs = 40.0;

    private readonly AudioGraph _graph;
    private readonly RenderTimeTracker _renderTime = new();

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

    /// <summary>Smoothed worst-case render time of the active snapshot.</summary>
    internal double RenderMilliseconds => _renderTime.Milliseconds;

    /// <summary>
    /// Feed-forward output target: the existing floor plus the measured render
    /// time. The floor already contains one block and the endpoint period, so
    /// this is the FastRoute-style "period + worst-case render" model.
    /// </summary>
    internal static int AdaptiveFloorFrames(int baseFloor, double renderMs)
    {
        if (!double.IsFinite(renderMs) || renderMs <= 0)
        {
            return baseFloor;
        }

        double clamped = Math.Min(renderMs, MaxRenderHeadroomMs);
        int renderFrames = (int)Math.Ceiling(clamped * AudioEngineConfig.SampleRate / 1000.0);
        return baseFloor + renderFrames;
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

                    // The startup burst (session restore, UI model, waveforms)
                    // becomes garbage right about now. Collect it while no audio
                    // is running instead of letting the first gen1 pause land
                    // on a live route a few seconds later.
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced,
                        blocking: true, compacting: true);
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
            var next = new CompiledGraph(
                _graph, _wakeCallback, AudioEngineConfig.BlockFrames, _renderTime,
                () => Invalidate());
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

    private long _lastWakeWaitLog;

    /// <summary>
    /// Distinguishes "the renderer had nothing to do" from "the renderer was
    /// not woken". With a running output the clock callback wakes us every
    /// device period, so a long unsignaled wait means the callback stopped.
    /// </summary>
    private void ReportWakeWait(long startTicks, bool signaled)
    {
        double waitedMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 /
            Stopwatch.Frequency;
        if (waitedMs <= 4.0)
        {
            return;
        }

        CompiledGraph? compiled = _compiled;
        if (compiled == null || !compiled.HasRunningOutputs)
        {
            return;
        }

        long stamp = Environment.TickCount64;
        if (stamp - Interlocked.Read(ref _lastWakeWaitLog) < 5000)
        {
            return;
        }

        Interlocked.Exchange(ref _lastWakeWaitLog, stamp);
        AudioFaultLog.ReportWarning(
            $"Renderer waited {waitedMs:0.0} ms for the output clock " +
            $"({(signaled ? "woken late" : "no wake")}).");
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

                _compiled?.MarkIdleWait();
                long waitStart = Stopwatch.GetTimestamp();
                bool signaled = _wake.WaitOne(waitMs);
                ReportWakeWait(waitStart, signaled);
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

    /// <summary>
    /// Smoothed worst-case graph render time. It lives on the engine rather than
    /// a compiled snapshot so a graph edit does not briefly drop the adaptive
    /// headroom and underrun a heavy route.
    /// </summary>
    private sealed class RenderTimeTracker
    {
        private const double ReleasePerBlock = 0.002;

        private double _milliseconds;
        private long _firstTicks;

        public double Milliseconds => Volatile.Read(ref _milliseconds);

        public void Report(long startTicks)
        {
            long now = Stopwatch.GetTimestamp();
            long first = Interlocked.Read(ref _firstTicks);
            if (first == 0)
            {
                Interlocked.CompareExchange(ref _firstTicks, startTicks, 0);
                return;
            }

            // Ignore the first second: JIT, effect construction and the first
            // device callback produce render spikes that do not describe the
            // steady-state graph cost. The elastic ring covers that startup.
            if (now - first < Stopwatch.Frequency)
            {
                return;
            }

            double milliseconds = (now - startTicks) * 1000.0 / Stopwatch.Frequency;
            if (!double.IsFinite(milliseconds) || milliseconds < 0)
            {
                return;
            }

            // A 100 ms outlier is already far beyond real-time; clamp it so a
            // debugger pause or OS suspension cannot poison the target.
            milliseconds = Math.Min(milliseconds, 100.0);
            double current = Volatile.Read(ref _milliseconds);
            // Attack immediately, release slowly (half-life ~1.7 s at a 5 ms
            // block). A transient heavy block should leave headroom for a while,
            // while a permanently lighter graph still returns to the floor.
            double next = milliseconds >= current
                ? milliseconds
                : current + ((milliseconds - current) * ReleasePerBlock);
            Volatile.Write(ref _milliseconds, next);
        }
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);
}

