using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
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
    private static readonly BlockingCollection<Action> Queue = new();
    private static readonly Thread Host;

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

    public static T Invoke<T>(Func<T> action)
    {
        if (IsHostThread)
        {
            return action();
        }

        T result = default!;
        Exception? error = null;
        using var done = new ManualResetEventSlim(false);
        Queue.Add(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                done.Set();
            }
        });

        done.Wait();
        if (error != null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }

        return result;
    }

    public static void Invoke(Action action) => Invoke<object?>(() =>
    {
        action();
        return null;
    });

    public static void Post(Action action)
    {
        if (IsHostThread)
        {
            action();
            return;
        }

        Queue.Add(action);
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
    private static readonly Dictionary<string, AsioRunner> Runners =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _driverName;
    private readonly AsioDriverDescriptor _descriptor;
    private readonly int _requestedBufferFrames;
    private readonly object _faultGate = new();

    private AsioDevice? _device;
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

    private AsioRunner(string driverName, AsioDriverDescriptor descriptor, int requestedBufferFrames)
    {
        _driverName = driverName;
        _descriptor = descriptor;
        _requestedBufferFrames = requestedBufferFrames;
        StartInfo = new AsioStartInfo(
            AsioBufferPolicy.Choose(descriptor, requestedBufferFrames),
            48000,
            descriptor.CanInput ? Math.Min(2, descriptor.InputChannels) : 0,
            descriptor.InputLatencySamples,
            descriptor.OutputLatencySamples);
    }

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
                OpenLocked();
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

    private void OpenLocked()
    {
        ThrowIfDisposed();
        int[] inputChannels = _descriptor.InputChannels switch
        {
            >= 2 => new[] { 0, 1 },
            1 => new[] { 0 },
            _ => Array.Empty<int>(),
        };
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

    private sealed class AsioBufferRangeException : Exception
    {
        public AsioBufferRangeException(int min, int max, Exception inner)
            : base(inner.Message, inner)
        {
            Min = min;
            Max = max;
        }

        public int Min { get; }
        public int Max { get; }
    }

    private void OpenDeviceLocked(int[] inputChannels, int requestedBuffer)
    {
        var device = AsioDevice.Open(_driverName);
        try
        {
            device.Stopped += OnDeviceStopped;
            device.DriverResetRequest += OnDriverResetRequest;
            device.ResyncOccurred += OnResyncOccurred;
            device.LatenciesChanged += OnLatenciesChanged;

            var options = new AsioDuplexOptions
            {
                OutputChannels = new[] { 0, 1 },
                InputChannels = inputChannels,
                SampleRate = 48000,
                // The driver may change its buffer bounds when it applies the
                // requested sample rate. Try the catalog value first, then the
                // post-rate minimum on a fresh device (see TryOpenWithBufferRetry).
                BufferSize = requestedBuffer > 0 ? requestedBuffer : null,
                Processor = Process,
            };

            device.InitDuplex(options);

            int frames = device.FramesPerBuffer > 0
                ? device.FramesPerBuffer
                : requestedBuffer;
            int rate = device.CurrentSampleRate > 0 ? device.CurrentSampleRate : 48000;
            _input = inputChannels.Length > 0
                ? new AsioInputRing(inputChannels.Length, rate, frames)
                : null;
            _device = device;
            StartInfo = new AsioStartInfo(
                frames,
                rate,
                inputChannels.Length,
                device.InputLatencySamples,
                device.OutputLatencySamples);
            _output?.Prepare(frames);

            device.Start();
            _started = true;
            _recoveryAttempts = 0;
            AppLog.Info(
                $"ASIO '{_driverName}': started at {rate} Hz, {frames} frames " +
                $"({frames * 1000.0 / rate:0.00} ms), channels {inputChannels.Length} in / 2 out, " +
                $"latency {StartInfo.InputLatencyFrames}/{StartInfo.OutputLatencyFrames} frames.");
        }
        catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "requestedBufferSize")
        {
            int min = device.Capabilities.BufferMinSize;
            int max = device.Capabilities.BufferMaxSize;
            Cleanup();
            throw new AsioBufferRangeException(min, max, ex);
        }
        catch
        {
            Cleanup();
            throw;
        }

        void Cleanup()
        {
            device.Stopped -= OnDeviceStopped;
            device.DriverResetRequest -= OnDriverResetRequest;
            device.ResyncOccurred -= OnResyncOccurred;
            device.LatenciesChanged -= OnLatenciesChanged;
            try
            {
                device.Dispose();
            }
            catch
            {
            }

            _device = null;
            _input = null;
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

    private void OnDeviceStopped(object? sender, StoppedEventArgs e)
    {
        if (_stopping)
        {
            return;
        }

        _started = false;
        RaiseFault(e.Exception?.Message ?? "The ASIO driver stopped.");
    }

    private void OnDriverResetRequest(object? sender, EventArgs e)
    {
        if (_stopping)
        {
            return;
        }

        AsioThread.Post(() => Recover("driver reset request"));
    }

    private void OnResyncOccurred(object? sender, EventArgs e)
    {
        // The driver lost its clock alignment. The engine ring already trims
        // overfill with a crossfade; count the event through the fault log's
        // deferred path instead of touching the audio callback.
        AppLog.Info($"ASIO '{_driverName}': driver requested a resync.");
    }

    private void OnLatenciesChanged(object? sender, EventArgs e)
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
            LatencyChanged?.Invoke();
        }
        catch
        {
        }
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
            int rate = _device.CurrentSampleRate > 0 ? _device.CurrentSampleRate : StartInfo.SampleRate;
            StartInfo = new AsioStartInfo(
                frames,
                rate,
                StartInfo.InputChannels,
                _device.InputLatencySamples,
                _device.OutputLatencySamples);
            _device.Start();
            _started = true;
            LatencyChanged?.Invoke();
        }
        catch (Exception ex)
        {
            _started = false;
            RaiseFault($"ASIO '{_driverName}' could not recover: {ex.Message}");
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
        AsioThread.Invoke(() =>
        {
            device.Stopped -= OnDeviceStopped;
            device.DriverResetRequest -= OnDriverResetRequest;
            device.ResyncOccurred -= OnResyncOccurred;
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
        });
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
            _interleaved = new float[needed];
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

    internal AsioInputRing(int channels, int sampleRate, int framesPerBuffer)
    {
        // The graph path is stereo; a mono interface is duplicated here so the
        // capture never has to switch channel counts mid-stream.
        Channels = 2;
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
            _scratch = new float[needed * 2];
        }

        if (channels == 1)
        {
            var mono = buffers.GetInput(0);
            for (int frame = 0; frame < frames; frame++)
            {
                float sample = mono[frame];
                int index = frame * 2;
                _scratch[index] = sample;
                _scratch[index + 1] = sample;
            }
        }
        else
        {
            var left = buffers.GetInput(0);
            var right = buffers.GetInput(1);
            for (int frame = 0; frame < frames; frame++)
            {
                int index = frame * 2;
                _scratch[index] = left[frame];
                _scratch[index + 1] = right[frame];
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

    public void Reset()
    {
        _ring.Clear();
        _signal.Set();
    }
}
