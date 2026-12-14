using NAudio.CoreAudioApi;

namespace Ruse.App.Audio;

/// <summary>Owns the routing graph and rebuilds route processor chains.</summary>
public sealed partial class AudioGraph : IDisposable
{
    /// <summary>Start capture/render threads as soon as a route exists.</summary>
    public bool AutoRun { get; set; } = true;

    public List<SourceNode> Sources { get; } = new();
    public List<OutputNode> Outputs { get; } = new();
    public List<ModifierNode> Modifiers { get; } = new();
    public TimelineService? Timeline { get; set; }

    // Direct source â†’ output links. Routes that only exist because a modifier
    // chain reaches the output are derived from the modifier graph instead, so
    // removing a modifier really does remove the audio it carried.
    private readonly Dictionary<OutputNode, HashSet<SourceNode>> _directLinks = new();

    private int _sourceClocksDirty = 1;
    [ThreadStatic]
    private static int _suppressClockDirty;
    private long _sourceClockSignature = long.MinValue;
    private readonly Dictionary<SourceNode, List<OutputNode>> _sourceClockTargets = new();
    private readonly HashSet<OutputNode> _sourceClockResamplers = new();

    private void MarkSourceClocksDirty()
    {
        if (Volatile.Read(ref _suppressClockDirty) == 0)
        {
            Volatile.Write(ref _sourceClocksDirty, 1);
        }
    }

    // Single-clock renderer shared by every output; see GraphEngine.
    private GraphEngine? _engine;

    /// <summary>
    /// Start a file player when it is connected or dropped into a running
    /// graph, and when routing starts normally. Explicit Play and group Play
    /// still start it when false; device-fault recovery resumes the file
    /// players that were already playing.
    /// </summary>
    public bool FileAutoplay { get; set; } = true;

    private readonly object _fileStartGate = new();
    private long _fileStartTimestamp;
    private long _fileStartWindowUntil;

    /// <summary>
    /// Shared future timestamp for file players started as a group. Sources
    /// requested within the window get the same anchor, so their first sample
    /// lands together instead of at each thread's wake time.
    /// </summary>
    public long NextFileStartTimestamp()
    {
        lock (_fileStartGate)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now > _fileStartWindowUntil)
            {
                long lead = System.Diagnostics.Stopwatch.Frequency * 30 / 1000;
                _fileStartTimestamp = now + lead;
                _fileStartWindowUntil = _fileStartTimestamp +
                    System.Diagnostics.Stopwatch.Frequency * 300 / 1000;
            }

            return _fileStartTimestamp;
        }
    }

    /// <summary>Starts the graph renderer (idempotent).</summary>
    public void StartEngine()
    {
        if (_engine == null)
        {
            _engine = new GraphEngine(this);
        }

        _engine.Start();
    }

    /// <summary>Stops the graph renderer and releases its subscriptions.</summary>
    public void StopEngine() => _engine?.Stop();

    /// <summary>Rebuilds the renderer snapshot after latency-affecting mixer changes.</summary>
    public void RefreshEngine() => InvalidateEngine();
    internal void RenderEngineOnceForTest()
    {
        _engine ??= new GraphEngine(this);
        _engine.RenderOnceForTest();
    }

    /// <summary>Renders one block offline for timeline bounce/freeze.</summary>
    public void RenderOfflineBlock() => RenderEngineOnceForTest();

    /// <summary>Number of tap workers (diagnostics/self-test).</summary>
    public int TapWorkerCount => _engine?.TapWorkerCount ?? 0;

    /// <summary>Frames dropped by lagging tap workers since the process started.</summary>
    public long TapDroppedFrames => _engine?.TapDroppedFrames ?? 0;

    /// <summary>Smoothed worst-case graph render time (diagnostics).</summary>
    public double GraphRenderMs => _engine?.RenderMilliseconds ?? 0;

    private void RetireCurrent(Action action)
    {
        if (_engine != null)
        {
            _engine.RetireCurrent(action);
        }
        else
        {
            action();
        }
    }

    /// <summary>
    /// Schedules cleanup after the snapshot that is currently published has
    /// been retired. Use this before recompiling when the cleanup disposes
    /// processors the old snapshot may still be rendering.
    /// </summary>
    public void RetireAfterCurrentSnapshot(Action action) => RetireCurrent(action);

    private void InvalidateEngine(Action? afterDrain = null)
    {
        if (_engine != null)
        {
            _engine.Invalidate(afterDrain);
        }
        else
        {
            afterDrain?.Invoke();
        }
    }

    /// <summary>Serializes a graph mutation with snapshot rebuilds.</summary>
    public void WithEngineLock(Action action)
    {
        if (_engine != null)
        {
            _engine.RunExclusive(action);
        }
        else
        {
            action();
        }

        MarkSourceClocksDirty();
    }

    /// <summary>Runs a graph mutation and returns its result under the same lock.</summary>
    public T WithEngineLock<T>(Func<T> action)
    {
        T result;
        if (_engine != null)
        {
            result = default!;
            _engine.RunExclusive(() => result = action());
        }
        else
        {
            result = action();
        }

        MarkSourceClocksDirty();
        return result;
    }

    /// <summary>Sources wired directly to an output.</summary>
    internal IEnumerable<SourceNode> DirectSources(OutputNode output) =>
        _directLinks.TryGetValue(output, out var links) ? links : Enumerable.Empty<SourceNode>();
    public void Dispose()
    {
        WithEngineLock(() =>
        {
            _engine?.Dispose();
            _engine = null;

            foreach (var output in Outputs)
            {
                output.Dispose();
            }

            foreach (var source in Sources)
            {
                source.Dispose();
            }

            foreach (var modifier in Modifiers)
            {
                modifier.Dispose();
            }

            _directLinks.Clear();
            Outputs.Clear();
            Sources.Clear();
            Modifiers.Clear();
        });
    }
}
