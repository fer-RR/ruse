using System.Collections.Concurrent;
using NAudio.Wave;
using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>
/// Dedicated STA thread that owns every ASIO driver object. ASIO drivers are
/// in-process COM servers registered with an apartment threading model; opening
/// them from an MTA thread fails with <c>E_NOINTERFACE</c>. All device calls
/// (open, init, start, stop, reinitialize, dispose) are marshalled here.
/// </summary>
internal static class AsioThread
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private static readonly BlockingCollection<Action> Queue = new();
    private static readonly Thread Host;
    private static int _abandoned;

    static AsioThread()
    {
        Host = new Thread(Loop)
        {
            IsBackground = true,
            Name = "AsioHost",
            Priority = ThreadPriority.AboveNormal,
        };

        try
        {
            Host.SetApartmentState(ApartmentState.STA);
        }
        catch (PlatformNotSupportedException)
        {
            // Non-Windows hosts cannot load ASIO anyway; keep the thread alive
            // so callers get a normal failure from AsioDevice.Open.
        }

        Host.Start();
    }

    public static bool IsHostThread => Thread.CurrentThread == Host;

    public static T Invoke<T>(Func<T> action, TimeSpan? timeout = null)
    {
        if (IsHostThread)
        {
            return action();
        }

        if (Volatile.Read(ref _abandoned) != 0)
        {
            throw new AsioHostTimeoutException(
                "The ASIO host thread was abandoned after a driver stopped responding. Restart Ruse to use ASIO again.");
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Queue.Add(() =>
            {
                try
                {
                    completion.TrySetResult(action());
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            });
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Could not queue an ASIO host command.", ex);
        }

        TimeSpan wait = timeout ?? DefaultTimeout;
        try
        {
            return completion.Task.WaitAsync(wait).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            if (Interlocked.Exchange(ref _abandoned, 1) == 0)
            {
                AppLog.Error(
                    $"The ASIO host did not respond within {wait.TotalSeconds:0.#} s; " +
                    "abandoning it. Restart Ruse to use ASIO again.");
            }

            throw new AsioHostTimeoutException(
                $"The ASIO host did not respond within {wait.TotalSeconds:0.#} s.");
        }
    }

    public static void Invoke(Action action, TimeSpan? timeout = null) =>
        Invoke<object?>(() =>
        {
            action();
            return null;
        }, timeout);

    public static void Post(Action action)
    {
        if (IsHostThread)
        {
            action();
            return;
        }

        if (Volatile.Read(ref _abandoned) != 0)
        {
            return;
        }

        try
        {
            Queue.Add(action);
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not queue an ASIO reset command: " + ex.Message);
        }
    }

    private static void Loop()
    {
        foreach (Action action in Queue.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                AppLog.Warning("ASIO host command failed: " + ex.Message);
            }
        }
    }
}

internal sealed class AsioHostTimeoutException : TimeoutException
{
    public AsioHostTimeoutException(string message)
        : base(message)
    {
    }
}

/// <summary>Facts about a running ASIO session, copied to managed state after Init.</summary>
public sealed record AsioStartInfo(
    int FramesPerBuffer,
    int SampleRate,
    int InputChannels,
    int InputLatencyFrames,
    int OutputLatencyFrames);

/// <summary>
/// Owns one ASIO driver per driver name. A driver is exclusive, so every
/// output and input that names it leases this runner instead of opening the
/// device again. The device is always configured as duplex (with inputs when
/// the driver has them) so adding an input later does not reopen it.
/// </summary>
public sealed class AsioRunner : IDisposable
{
    private static readonly object Gate = new();
    private static readonly TimeSpan TeardownTimeout = TimeSpan.FromSeconds(3);
    private static readonly Dictionary<string, AsioRunner> Runners =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _driverName;
    private readonly AsioDriverDescriptor _descriptor;
    private readonly int _requestedBufferFrames;
    private readonly Func<string, IAsioSession> _sessionFactory;
    private readonly object _faultGate = new();

    private IAsioSession? _device;
    private AsioOutputSink? _output;
    private AsioInputRing? _input;
    private object? _outputOwner;
    private int _outputLeases;
    private int _inputLeases;
    private bool _started;
    private volatile bool _stopping;
    private int _disposed;
    private int _recoveryAttempts;
    private long _lastRecoveryTick;

    private AsioRunner(
        string driverName,
        AsioDriverDescriptor descriptor,
        int requestedBufferFrames,
        Func<string, IAsioSession>? sessionFactory = null)
    {
        _driverName = driverName;
        _descriptor = descriptor;
        _requestedBufferFrames = requestedBufferFrames;
        _sessionFactory = sessionFactory ?? (name => new NaudioAsioSession(name));
        StartInfo = new AsioStartInfo(
            AsioBufferPolicy.Choose(descriptor, requestedBufferFrames),
            48000,
            descriptor.CanInput
                ? Math.Min(descriptor.InputChannels, AsioChannelMap.MaxInputChannels)
                : 0,
            descriptor.InputLatencySamples,
            descriptor.OutputLatencySamples);
    }

    /// <summary>Creates an unregistered runner with a fake session for tests.</summary>
    internal static AsioRunner CreateForTest(
        AsioDriverDescriptor descriptor,
        Func<string, IAsioSession> sessionFactory,
        int requestedBufferFrames = AsioBufferPolicy.DefaultRequestedFrames) =>
        new(descriptor.Name, descriptor, requestedBufferFrames, sessionFactory);

    public string DriverName => _driverName;
    public AsioDriverDescriptor Descriptor => _descriptor;
    public AsioStartInfo StartInfo { get; private set; }
    public AsioInputRing? Input => _input;
    public bool IsStarted => _started;
    public int FramesPerBuffer => StartInfo.FramesPerBuffer;
    public int SampleRate => StartInfo.SampleRate;
    public int InputLatencyFrames => StartInfo.InputLatencyFrames;
    public int OutputLatencyFrames => StartInfo.OutputLatencyFrames;

    /// <summary>Raised when the driver stops or cannot recover. May run on any thread.</summary>
    public event Action<string>? Faulted;

    /// <summary>Raised after the driver reports new latencies.</summary>
    public event Action? LatencyChanged;

    public static AsioRunner AcquireOutput(
        string driverName,
        object owner,
        int requestedBufferFrames = AsioBufferPolicy.DefaultRequestedFrames)
    {
        AsioRunner? runner;
        lock (Gate)
        {
            Runners.TryGetValue(driverName, out runner);
        }

        if (runner == null)
        {
            // Probe only when no runner owns the driver. Opening a driver that
            // is already in use would fail and poison the catalog cache.
            var descriptor = AsioCatalog.Find(driverName, refreshUnavailable: true) ??
                throw new InvalidOperationException($"ASIO driver '{driverName}' is not installed.");
            if (!descriptor.CanOutput)
            {
                throw new InvalidOperationException(
                    descriptor.Error ??
                    $"ASIO driver '{driverName}' does not expose two output channels at 48 kHz.");
            }

            lock (Gate)
            {
                if (!Runners.TryGetValue(driverName, out runner))
                {
                    runner = new AsioRunner(driverName, descriptor, requestedBufferFrames);
                    Runners[driverName] = runner;
                }
            }
        }

        lock (Gate)
        {
            if (Volatile.Read(ref runner._disposed) != 0)
            {
                throw new InvalidOperationException(
                    $"ASIO driver '{driverName}' is shutting down; retry in a moment.");
            }

            if (runner._outputOwner != null && !ReferenceEquals(runner._outputOwner, owner))
            {
                throw new InvalidOperationException(
                    $"ASIO driver '{driverName}' is already used by another output. " +
                    "ASIO drivers are exclusive; use one Ruse output per driver.");
            }

            runner._outputOwner = owner;
            runner._outputLeases++;
            return runner;
        }
    }

    public static AsioRunner AcquireInput(string driverName)
    {
        AsioRunner? runner;
        lock (Gate)
        {
            Runners.TryGetValue(driverName, out runner);
        }

        if (runner == null)
        {
            var descriptor = AsioCatalog.Find(driverName, refreshUnavailable: true) ??
                throw new InvalidOperationException($"ASIO driver '{driverName}' is not installed.");
            if (!descriptor.CanInput)
            {
                throw new InvalidOperationException(
                    descriptor.Error ??
                    $"ASIO driver '{driverName}' does not expose an input at 48 kHz.");
            }

            lock (Gate)
            {
                if (!Runners.TryGetValue(driverName, out runner))
                {
                    runner = new AsioRunner(
                        driverName, descriptor, AsioBufferPolicy.DefaultRequestedFrames);
                    Runners[driverName] = runner;
                }
            }
        }

        lock (Gate)
        {
            if (Volatile.Read(ref runner._disposed) != 0)
            {
                throw new InvalidOperationException(
                    $"ASIO driver '{driverName}' is shutting down; retry in a moment.");
            }

            if (runner._inputLeases > 0)
            {
                throw new InvalidOperationException(
                    $"The ASIO input on '{driverName}' is already used by another source. " +
                    "Route the existing input node instead of adding a second one.");
            }

            runner._inputLeases++;
            return runner;
        }
    }

    /// <summary>Descriptor of a runner that is currently open, for the catalog probe.</summary>
    public static AsioDriverDescriptor? ActiveDescriptor(string driverName)
    {
        lock (Gate)
        {
            return Runners.TryGetValue(driverName, out var runner)
                ? runner._descriptor
                : null;
        }
    }

    public static AsioRunner? Find(string driverName)
    {
        lock (Gate)
        {
            return Runners.GetValueOrDefault(driverName);
        }
    }

    /// <summary>Opens the driver if needed and attaches an output sink.</summary>
    public AsioStartInfo EnsureOutput(AsioOutputSink sink)
    {
        return AsioThread.Invoke(() =>
        {
            ThrowIfDisposed();
            _output = sink;
            if (_device == null)
            {
                OpenLocked();
            }
            else
            {
                sink.Prepare(FramesPerBuffer);
                if (!_started)
                {
                    _device.Start();
                    _started = true;
                }
            }

            return StartInfo;
        });
    }

    /// <summary>Opens the driver if needed for capture only.</summary>
    public AsioStartInfo EnsureInput()
    {
        return AsioThread.Invoke(() =>
        {
            ThrowIfDisposed();
            if (_device == null)
            {
                OpenLocked(withInputs: true);
            }
            else if (StartInfo.InputChannels <= 0)
            {
                // The runner was opened output-only. Reopen with inputs now
                // that an input source exists. This happens at route start or
                // when an ASIO input node is added to a running graph.
                AppLog.Info(
                    $"ASIO '{_driverName}': reopening to add input channels.");
                var old = _device;
                _device = null;
                _started = false;
                _input = null;
                try
                {
                    old?.Dispose();
                }
                catch
                {
                }

                OpenLocked(withInputs: true);
            }
            else if (!_started)
            {
                _device.Start();
                _started = true;
            }

            return StartInfo;
        });
    }

    public void ReleaseOutput(object owner)
    {
        AsioRunner? toDispose = null;
        lock (Gate)
        {
            if (!ReferenceEquals(_outputOwner, owner))
            {
                return;
            }

            _outputOwner = null;
            _output = null;
            _outputLeases = Math.Max(0, _outputLeases - 1);
            if (_outputLeases == 0 && _inputLeases == 0 &&
                Runners.TryGetValue(_driverName, out var current) &&
                ReferenceEquals(current, this))
            {
                Runners.Remove(_driverName);
                toDispose = this;
            }
        }

        if (toDispose != null)
        {
            Dispose();
        }
    }

    public void ReleaseInput()
    {
        AsioRunner? toDispose = null;
        lock (Gate)
        {
            _inputLeases = Math.Max(0, _inputLeases - 1);
            if (_outputLeases == 0 && _inputLeases == 0 &&
                Runners.TryGetValue(_driverName, out var current) &&
                ReferenceEquals(current, this))
            {
                Runners.Remove(_driverName);
                toDispose = this;
            }
        }

        if (toDispose != null)
        {
            Dispose();
        }
    }

    private void OpenLocked(bool withInputs = false)
    {
        ThrowIfDisposed();
        int[] inputChannels = withInputs || Volatile.Read(ref _inputLeases) > 0
            ? AsioChannelMap.Inputs(_descriptor)
            : Array.Empty<int>();
        int requestedBuffer = AsioBufferPolicy.Choose(_descriptor, _requestedBufferFrames);

        if (inputChannels.Length > 0)
        {
            if (TryOpenWithBufferRetry(inputChannels, requestedBuffer, out string inputError))
            {
                return;
            }

            // Some interfaces fail duplex when an input has no clock
            // (ADAT/S-PDIF with nothing connected). Output-only still works.
            AppLog.Warning(
                $"ASIO '{_driverName}': duplex open failed ({inputError}); " +
                "retrying output-only.");
            Thread.Sleep(50);
        }

        if (!TryOpenWithBufferRetry(Array.Empty<int>(), requestedBuffer, out string outputError))
        {
            // A few drivers refuse an output-only stream because they need a
            // clock source. Fall back to a duplex open before giving up.
            int[] fallbackInputs = AsioChannelMap.Inputs(_descriptor);
            if (fallbackInputs.Length > 0 &&
                TryOpenWithBufferRetry(fallbackInputs, requestedBuffer, out _))
            {
                AppLog.Info(
                    $"ASIO '{_driverName}': output-only open failed ({outputError}); " +
                    "using a duplex open for the clock.");
                return;
            }

            throw new InvalidOperationException(
                $"ASIO driver '{_driverName}' could not open: {outputError}");
        }
    }

    /// <summary>
    /// Opens with the requested buffer, then retries once with the driver's
    /// post-sample-rate minimum if the driver changed its range during Init.
    /// Realtek reports one range before 48 kHz and a different one after, so
    /// the first request can be valid before SetSampleRate and invalid after it.
    /// </summary>
    private bool TryOpenWithBufferRetry(int[] inputChannels, int requestedBuffer, out string error)
    {
        error = string.Empty;
        try
        {
            OpenDeviceLocked(inputChannels, requestedBuffer);
            return true;
        }
        catch (AsioBufferRangeException range)
        {
            try
            {
                OpenDeviceLocked(inputChannels, range.Min);
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = ex.Message;
                return false;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = ex.Message;
            return false;
        }
    }

    private void OpenDeviceLocked(int[] inputChannels, int requestedBuffer)
    {
        IAsioSession session = _sessionFactory(_driverName);
        try
        {
            session.Stopped += OnDeviceStopped;
            session.ResetRequested += OnDriverResetRequest;
            session.ResyncRequested += OnResyncOccurred;
            session.LatenciesChanged += OnLatenciesChanged;

            var config = new AsioSessionConfig(
                _driverName,
                AsioChannelMap.Outputs(_descriptor),
                inputChannels,
                48000,
                requestedBuffer > 0 ? requestedBuffer : null);

            AsioStartInfo info = session.Configure(config, Process);
            _device = session;
            _input = inputChannels.Length > 0
                ? new AsioInputRing(inputChannels.Length, info.SampleRate, info.FramesPerBuffer)
                : null;
            StartInfo = info;
            _output?.Prepare(info.FramesPerBuffer);
            _input?.Prepare(info.FramesPerBuffer);

            session.Start();
            _started = true;
            _recoveryAttempts = 0;
            AppLog.Info(
                $"ASIO '{_driverName}': started at {info.SampleRate} Hz, {info.FramesPerBuffer} frames " +
                $"({info.FramesPerBuffer * 1000.0 / Math.Max(1, info.SampleRate):0.00} ms), " +
                $"channels {inputChannels.Length} in / 2 out, " +
                $"latency {info.InputLatencyFrames}/{info.OutputLatencyFrames} frames.");
        }
        catch
        {
            session.Stopped -= OnDeviceStopped;
            session.ResetRequested -= OnDriverResetRequest;
            session.ResyncRequested -= OnResyncOccurred;
            session.LatenciesChanged -= OnLatenciesChanged;
            try
            {
                session.Dispose();
            }
            catch
            {
            }

            _device = null;
            _input = null;
            throw;
        }
    }

    private void Process(in AsioProcessBuffers buffers)
    {
        try
        {
            Volatile.Read(ref _output)?.Render(in buffers);
            Volatile.Read(ref _input)?.Capture(in buffers);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The callback must never throw into the driver. The output sink
            // already zeroes its buffers on failure; log once through the
            // deferred fault log so the audio thread does not block.
            AudioFaultLog.ReportGraphFault(ex);
        }
    }

    private void OnDeviceStopped(string message)
    {
        _started = false;
        if (_stopping)
        {
            return;
        }

        RaiseFault(message);
    }

    private void OnDriverResetRequest()
    {
        if (_stopping)
        {
            return;
        }

        AsioThread.Post(() => Recover("driver reset request"));
    }

    private void OnResyncOccurred()
    {
        // The driver lost its clock alignment. Drop pre-resync capture audio;
        // the engine ring already trims overfill with a crossfade.
        _input?.RequestReset();
        AppLog.Info($"ASIO '{_driverName}': driver requested a resync.");
    }

    private void OnLatenciesChanged()
    {
        if (_device == null)
        {
            return;
        }

        try
        {
            StartInfo = StartInfo with
            {
                InputLatencyFrames = _device.InputLatencySamples,
                OutputLatencyFrames = _device.OutputLatencySamples,
            };
            RaiseLatencyChanged();
        }
        catch
        {
        }
    }

    /// <summary>
    /// Latency handlers touch the engine config and may recompile, so they must
    /// not run on the ASIO host thread. A handler that waits for the host while
    /// the host waits for a graph lock would deadlock.
    /// </summary>
    private void RaiseLatencyChanged()
    {
        Action? handler = LatencyChanged;
        if (handler == null)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                handler();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppLog.Warning($"ASIO '{_driverName}' latency handler failed: {ex.Message}");
            }
        });
    }

    private void Recover(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stopping || _device == null)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - _lastRecoveryTick > 30_000)
        {
            _recoveryAttempts = 0;
        }

        if (_recoveryAttempts >= 3)
        {
            RaiseFault($"ASIO '{_driverName}' requested a reset repeatedly; stop and restart routing.");
            return;
        }

        _recoveryAttempts++;
        _lastRecoveryTick = now;
        AppLog.Warning($"ASIO '{_driverName}': {reason}; reinitializing (attempt {_recoveryAttempts}).");

        try
        {
            _device.Stop();
            _device.Reinitialize();
            int frames = _device.FramesPerBuffer > 0
                ? _device.FramesPerBuffer
                : StartInfo.FramesPerBuffer;
            int rate = _device.SampleRate > 0 ? _device.SampleRate : StartInfo.SampleRate;
            StartInfo = new AsioStartInfo(
                frames,
                rate,
                StartInfo.InputChannels,
                _device.InputLatencySamples,
                _device.OutputLatencySamples);

            // A reset can change the granted buffer size. Pre-size the callback
            // scratches and drop any pre-reset capture audio before restarting.
            _output?.Prepare(frames);
            _input?.Prepare(frames);
            _input?.RequestReset();
            _device.Start();
            _started = true;
            RaiseLatencyChanged();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Reinitialize reuses the old buffer request. If the driver changed
            // its range, reopen the device so the normal buffer retry applies.
            AppLog.Warning(
                $"ASIO '{_driverName}': reinitialize failed ({ex.Message}); reopening.");
            try
            {
                var old = _device;
                _device = null;
                _started = false;
                _input?.RequestReset();
                try
                {
                    old?.Dispose();
                }
                catch
                {
                }

                OpenLocked();
                RaiseLatencyChanged();
                return;
            }
            catch (Exception reopenEx) when (reopenEx is not OutOfMemoryException)
            {
                _started = false;
                RaiseFault($"ASIO '{_driverName}' could not recover: {reopenEx.Message}");
                return;
            }
        }
    }

    private void RaiseFault(string message)
    {
        lock (_faultGate)
        {
            AppLog.Warning(message);
        }

        // Never run user handlers on the ASIO callback or host thread.
        ThreadPool.QueueUserWorkItem(_ => Faulted?.Invoke(message));
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(AsioRunner));
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var device = _device;
        _device = null;
        _input = null;
        _output = null;
        _started = false;
        if (device == null)
        {
            return;
        }

        _stopping = true;
        try
        {
            AsioThread.Invoke(() =>
            {
                device.Stopped -= OnDeviceStopped;
                device.ResetRequested -= OnDriverResetRequest;
                device.ResyncRequested -= OnResyncOccurred;
                device.LatenciesChanged -= OnLatenciesChanged;
                try
                {
                    device.Stop();
                }
                catch (Exception ex)
                {
                    AppLog.Warning($"ASIO '{_driverName}' stop failed: {ex.Message}");
                }

                try
                {
                    device.Dispose();
                }
                catch (Exception ex)
                {
                    AppLog.Warning($"ASIO '{_driverName}' dispose failed: {ex.Message}");
                }
            }, TeardownTimeout);
        }
        catch (AsioHostTimeoutException ex)
        {
            // The host is wedged in native code. Do not block the caller or
            // touch the device again; the driver stays loaded until exit.
            AppLog.Error($"ASIO '{_driverName}' was left running: {ex.Message}");
        }
        catch (Exception ex)
        {
            AppLog.Warning($"ASIO '{_driverName}' teardown failed: {ex.Message}");
        }
    }
}

/// <summary>Adapts one Ruse output to the ASIO duplex callback.</summary>
public sealed class AsioOutputSink
{
    private readonly OutputNode _owner;
    private float[] _interleaved = Array.Empty<float>();

    public AsioOutputSink(OutputNode owner)
    {
        _owner = owner;
    }

    /// <summary>Pre-sizes the interleaved scratch so the callback never allocates.</summary>
    public void Prepare(int frames)
    {
        int needed = Math.Max(1, frames) * 2;
        if (_interleaved.Length < needed)
        {
            _interleaved = new float[needed];
        }

        _owner.PrepareDirectMix(frames);
    }

    public void Render(in AsioProcessBuffers buffers)
    {
        int frames = buffers.Frames;
        int channels = buffers.OutputChannelCount;
        if (frames <= 0 || channels <= 0)
        {
            return;
        }

        int needed = frames * 2;
        if (_interleaved.Length < needed)
        {
            // Prepare() sizes this before Start. If a driver ever hands back a
            // larger block anyway, skip the copy (NAudio clears the output
            // float buffers first, so this is silence) instead of allocating
            // on the realtime callback thread.
            return;
        }

        var interleaved = _interleaved.AsSpan(0, needed);
        _owner.ReadDirectInto(interleaved);

        if (channels == 1)
        {
            var mono = buffers.GetOutput(0);
            for (int frame = 0; frame < frames; frame++)
            {
                int index = frame * 2;
                mono[frame] = (interleaved[index] + interleaved[index + 1]) * 0.5f;
            }

            return;
        }

        var left = buffers.GetOutput(0);
        var right = buffers.GetOutput(1);
        for (int frame = 0, index = 0; frame < frames; frame++, index += 2)
        {
            left[frame] = interleaved[index];
            right[frame] = interleaved[index + 1];
        }
    }
}

/// <summary>Lock-free input queue fed by the ASIO callback and drained by a capture thread.</summary>
public sealed class AsioInputRing
{
    private readonly FloatRingBuffer _ring;
    private readonly AutoResetEvent _signal = new(false);
    private float[] _scratch = Array.Empty<float>();
    private int _resetRequested;

    internal AsioInputRing(int channels, int sampleRate, int framesPerBuffer)
    {
        Channels = Math.Max(1, channels);
        SampleRate = sampleRate > 0 ? sampleRate : 48000;
        _ring = new FloatRingBuffer(
            Math.Max(16384, SampleRate / 2 * Channels),
            Channels);
        _scratch = new float[Math.Max(framesPerBuffer, 512) * Channels];
    }

    public int Channels { get; }
    public int SampleRate { get; }
    public int AvailableFrames => _ring.AvailableToRead / Channels;

    internal void Capture(in AsioProcessBuffers buffers)
    {
        int frames = buffers.Frames;
        int channels = Math.Min(Channels, buffers.InputChannelCount);
        if (frames <= 0 || channels <= 0)
        {
            return;
        }

        int needed = frames * Channels;
        if (_scratch.Length < needed)
        {
            // Prepare() sizes this before Start; never allocate on the ASIO
            // callback thread. Dropping one block is better than an RT alloc.
            return;
        }

        for (int channel = 0; channel < channels; channel++)
        {
            var input = buffers.GetInput(channel);
            for (int frame = 0; frame < frames; frame++)
            {
                _scratch[frame * Channels + channel] = input[frame];
            }
        }

        for (int channel = channels; channel < Channels; channel++)
        {
            for (int frame = 0; frame < frames; frame++)
            {
                _scratch[frame * Channels + channel] = 0f;
            }
        }

        _ring.Write(_scratch.AsSpan(0, frames * Channels));
        _signal.Set();
    }

    public int Read(Span<float> destination) => _ring.Read(destination);

    public int SkipOldest(int frames)
    {
        int skipped = _ring.Skip(Math.Max(0, frames) * Channels);
        return skipped / Channels;
    }

    public bool Wait(int milliseconds) => _signal.WaitOne(milliseconds);

    /// <summary>Asks the capture feeder to drop pre-reset audio at the live edge.</summary>
    public void RequestReset() => Interlocked.Exchange(ref _resetRequested, 1);

    /// <summary>True once per request; consumed on the capture feeder thread.</summary>
    public bool ConsumeResetRequest() => Interlocked.Exchange(ref _resetRequested, 0) != 0;

    /// <summary>Pre-sizes the conversion scratch after a driver buffer change.</summary>
    public void Prepare(int frames)
    {
        int needed = Math.Max(1, frames) * Channels;
        if (_scratch.Length < needed)
        {
            _scratch = new float[needed];
        }
    }
}
