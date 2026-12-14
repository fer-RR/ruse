using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>
/// Captures a physical capture endpoint (microphone, line-in, etc).
/// </summary>
public sealed class DeviceCapture : IDisposable
{
    private readonly WasapiRecorder _capture;
    private readonly string _deviceFriendlyName;
    private readonly MMDevice? _ownedDevice;

    public event EventHandler<AudioPacketEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public WaveFormat WaveFormat => _capture.WaveFormat;
    public string DeviceId { get; }
    public string Name => _deviceFriendlyName;

    /// <summary>True when the endpoint is actually running in IAudioClient3 low-latency mode.</summary>
    public bool LowLatencyActive => _capture.LowLatencyActive;

    public double LatencyMilliseconds => _capture.LatencyMilliseconds;
    public double AverageLatencyMilliseconds => _capture.AverageLatency.TotalMilliseconds;
    public double CurrentLatencyMilliseconds => _capture.CurrentLatency.TotalMilliseconds;
    public string? LowLatencyUnavailableReason => _capture.LowLatencyUnavailableReason;

    public DeviceCapture(string deviceId)
    {
        DeviceId = deviceId;
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDevice(deviceId);
        _deviceFriendlyName = device.FriendlyName;
        _ownedDevice = device;
        _capture = BuildRecorder(device);
        _packetBuffer = new byte[Math.Max(16384, _capture.WaveFormat.AverageBytesPerSecond / 5)];
        _capture.DataAvailable += OnRecorderData;
        _capture.RecordingStopped += OnCaptureStopped;
    }

    public DeviceCapture(MMDevice device)
    {
        DeviceId = device.ID;
        _deviceFriendlyName = device.FriendlyName;
        _ownedDevice = null;
        _capture = BuildRecorder(device);
        _packetBuffer = new byte[Math.Max(16384, _capture.WaveFormat.AverageBytesPerSecond / 5)];
        _capture.DataAvailable += OnRecorderData;
        _capture.RecordingStopped += OnCaptureStopped;
    }

    private void OnCaptureStopped(object? sender, StoppedEventArgs e) =>
        RecordingStopped?.Invoke(this, e);

    // The new recorder hands us a span, but the rest of the pipeline (and the
    // process-loopback capture) speaks packet events, so bridge the two here
    // using a reusable buffer to keep the steady state allocation-free.
    private byte[] _packetBuffer = new byte[16384];
    private readonly AudioPacketEventArgs _packetArgs = new();

    private void OnRecorderData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        if (buffer.Length == 0)
        {
            return;
        }

        if (_packetBuffer.Length < buffer.Length)
        {
            _packetBuffer = new byte[Math.Max(buffer.Length, _packetBuffer.Length * 2)];
            _packetArgs.Set(_packetBuffer, 0);
        }

        if ((flags & AudioClientBufferFlags.Silent) != 0)
        {
            Array.Clear(_packetBuffer, 0, buffer.Length);
        }
        else
        {
            buffer.CopyTo(_packetBuffer);
        }

        _packetArgs.Set(
            _packetBuffer,
            buffer.Length,
            (flags & AudioClientBufferFlags.DataDiscontinuity) != 0,
            devicePosition,
            qpcPosition,
            qpcPosition > 0);
        DataAvailable?.Invoke(this, _packetArgs);
    }

    private static WasapiRecorder BuildRecorder(MMDevice device)
    {
        // Capture endpoints use event-driven shared mode. Low latency is only
        // honoured when the capture format matches the device mix format, which
        // is exactly what we capture, so request it and let the recorder fall
        // back silently if the device won't grant it.
        return new WasapiRecorderBuilder()
            .WithDevice(device)
            .WithSharedMode()
            .WithEventSync()
            .WithBufferLength(10)
            .WithLowLatency()
            .WithMmcssThreadPriority("Pro Audio")
            .Build();
    }

    public void Start() => _capture.StartRecording();

    public void Stop()
    {
        try
        {
            _capture.StopRecording();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        Stop();
        _capture.DataAvailable -= OnRecorderData;
        _capture.RecordingStopped -= OnCaptureStopped;
        _capture.Dispose();
        _ownedDevice?.Dispose();
    }
}
