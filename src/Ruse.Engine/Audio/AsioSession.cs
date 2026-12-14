using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>Everything the runner needs to configure one ASIO session.</summary>
internal sealed record AsioSessionConfig(
    string DriverName,
    int[] OutputChannels,
    int[] InputChannels,
    int SampleRate,
    int? BufferSize);

/// <summary>
/// Test seam around the NAudio ASIO device. The real implementation is
/// <see cref="NaudioAsioSession"/>; tests supply a fake that records the
/// lifecycle and can inject buffer-range and reset failures.
/// </summary>
internal interface IAsioSession : IDisposable
{
    AsioStartInfo Configure(AsioSessionConfig config, AsioProcessCallback processor);
    void Start();
    void Stop();
    void Reinitialize();
    int FramesPerBuffer { get; }
    int SampleRate { get; }
    int InputLatencySamples { get; }
    int OutputLatencySamples { get; }
    event Action<string>? Stopped;
    event Action? ResetRequested;
    event Action? ResyncRequested;
    event Action? LatenciesChanged;
}

/// <summary>Raised when the driver rejects the requested buffer size.</summary>
internal sealed class AsioBufferRangeException : Exception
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

/// <summary>ASIO channel selection used by Ruse: stereo out, all available inputs.</summary>
internal static class AsioChannelMap
{
    /// <summary>Inputs opened by default; enough for common 4/8-channel interfaces.</summary>
    public const int MaxInputChannels = 8;

    public static int[] Outputs(AsioDriverDescriptor descriptor) =>
        descriptor.OutputChannels >= 2 ? new[] { 0, 1 } : Array.Empty<int>();

    public static int[] Inputs(AsioDriverDescriptor descriptor)
    {
        int count = Math.Min(descriptor.InputChannels, MaxInputChannels);
        if (count <= 0)
        {
            return Array.Empty<int>();
        }

        var channels = new int[count];
        for (int i = 0; i < channels.Length; i++)
        {
            channels[i] = i;
        }

        return channels;
    }
}

/// <summary>NAudio-backed ASIO session. All calls run on the ASIO host thread.</summary>
internal sealed class NaudioAsioSession : IAsioSession
{
    private readonly string _driverName;
    private AsioDevice? _device;
    private int _disposed;

    public NaudioAsioSession(string driverName) => _driverName = driverName;

    public event Action<string>? Stopped;
    public event Action? ResetRequested;
    public event Action? ResyncRequested;
    public event Action? LatenciesChanged;

    public AsioStartInfo Configure(AsioSessionConfig config, AsioProcessCallback processor)
    {
        var device = AsioDevice.Open(_driverName);
        try
        {
            device.Stopped += OnStopped;
            device.DriverResetRequest += OnReset;
            device.ResyncOccurred += OnResync;
            device.LatenciesChanged += OnLatencies;

            var options = new AsioDuplexOptions
            {
                OutputChannels = config.OutputChannels,
                InputChannels = config.InputChannels,
                SampleRate = config.SampleRate,
                BufferSize = config.BufferSize,
                Processor = processor,
            };

            try
            {
                device.InitDuplex(options);
            }
            catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "requestedBufferSize")
            {
                // The driver changed its range after applying the sample rate.
                // Report the new range so the runner can retry on a fresh device.
                int min = device.Capabilities.BufferMinSize;
                int max = device.Capabilities.BufferMaxSize;
                throw new AsioBufferRangeException(min, max, ex);
            }

            _device = device;
            int rate = SafeRate(device, config.SampleRate);
            int frames = device.FramesPerBuffer > 0
                ? device.FramesPerBuffer
                : config.BufferSize ?? 0;
            return new AsioStartInfo(
                frames,
                rate,
                config.InputChannels.Length,
                device.InputLatencySamples,
                device.OutputLatencySamples);
        }
        catch
        {
            Detach();
            try
            {
                device.Dispose();
            }
            catch
            {
            }

            _device = null;
            throw;
        }
    }

    public void Start()
    {
        if (_device == null)
        {
            throw new InvalidOperationException("The ASIO session has not been configured.");
        }

        _device.Start();
    }

    public void Stop()
    {
        var device = _device;
        if (device == null)
        {
            return;
        }

        // NAudio raises Stopped for an intentional Stop too. Detach first so a
        // reset or teardown stop is not reported as a driver fault, then
        // reattach if the session is still live.
        device.Stopped -= OnStopped;
        try
        {
            device.Stop();
        }
        catch
        {
            // A driver that is already gone must not prevent teardown.
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                device.Stopped += OnStopped;
            }
        }
    }

    public void Reinitialize()
    {
        if (_device == null)
        {
            throw new InvalidOperationException("The ASIO session has not been configured.");
        }

        _device.Reinitialize();
    }

    public int FramesPerBuffer => _device?.FramesPerBuffer ?? 0;
    public int SampleRate => _device == null ? 0 : SafeRate(_device, 0);
    public int InputLatencySamples => _device?.InputLatencySamples ?? 0;
    public int OutputLatencySamples => _device?.OutputLatencySamples ?? 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Detach();
        Stop();
        try
        {
            _device?.Dispose();
        }
        catch
        {
        }

        _device = null;
    }

    private void Detach()
    {
        if (_device == null)
        {
            return;
        }

        _device.Stopped -= OnStopped;
        _device.DriverResetRequest -= OnReset;
        _device.ResyncOccurred -= OnResync;
        _device.LatenciesChanged -= OnLatencies;
    }

    private void OnStopped(object? sender, StoppedEventArgs e) =>
        Stopped?.Invoke(e.Exception?.Message ?? "The ASIO driver stopped.");

    private void OnReset(object? sender, EventArgs e) => ResetRequested?.Invoke();

    private void OnResync(object? sender, EventArgs e) => ResyncRequested?.Invoke();

    private void OnLatencies(object? sender, EventArgs e) => LatenciesChanged?.Invoke();

    private static int SafeRate(AsioDevice device, int fallback)
    {
        try
        {
            int rate = device.CurrentSampleRate;
            return rate > 0 ? rate : fallback;
        }
        catch
        {
            return fallback;
        }
    }
}
