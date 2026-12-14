using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>
/// Capture surface for an ASIO input. The driver callback writes into a
/// lock-free ring; this class drains it on its own MMCSS thread and raises the
/// same packet events as <see cref="DeviceCapture"/>. Keeping the decode and
/// resampler off the ASIO callback is what makes 64–128 frame blocks safe.
/// </summary>
public sealed class AsioCapture : IDisposable
{
    private const int PacketFrames = 480;      // 10 ms at 48 kHz
    private const int MaxBacklogFrames = 1920; // trim above 40 ms
    private const int KeepBacklogFrames = 480; // trim down to 10 ms
    private const int TrimFadeFrames = 240;    // 5 ms fade after a trim

    private readonly AsioRunner _runner;
    private readonly Thread _feeder;
    private readonly float[] _samples;
    private readonly byte[] _bytes;
    private readonly AudioPacketEventArgs _args = new();
    private volatile bool _stop;
    private volatile bool _faulted;
    private int _disposed;
    private int _fadeFrames;

    public event EventHandler<AudioPacketEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public AsioCapture(string driverName, string deviceId)
    {
        DeviceId = deviceId;
        Name = driverName;
        _runner = AsioRunner.AcquireInput(driverName);
        try
        {
            AsioStartInfo info = _runner.EnsureInput();
            if (_runner.Input == null || info.InputChannels <= 0)
            {
                throw new InvalidOperationException(
                    $"ASIO driver '{driverName}' did not expose an input channel.");
            }

            int channels = Math.Max(1, info.InputChannels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(info.SampleRate, channels);
            _samples = new float[PacketFrames * channels];
            _bytes = new byte[PacketFrames * channels * sizeof(float)];
            _feeder = new Thread(Feed)
            {
                IsBackground = true,
                Name = $"AsioCapture-{driverName}",
                Priority = ThreadPriority.AboveNormal,
            };
            _runner.Faulted += OnRunnerFaulted;
        }
        catch
        {
            _runner.ReleaseInput();
            throw;
        }
    }

    public WaveFormat WaveFormat { get; private set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    public string DeviceId { get; }
    public string Name { get; }

    /// <summary>True because the ASIO callback feeds the capture directly.</summary>
    public bool LowLatencyActive => true;
    public string? LowLatencyUnavailableReason => null;

    /// <summary>Driver input latency plus one buffer of host queueing.</summary>
    public double LatencyMilliseconds
    {
        get
        {
            int rate = Math.Max(1, _runner.SampleRate);
            int frames = Math.Max(_runner.InputLatencyFrames, _runner.FramesPerBuffer);
            return frames * 1000.0 / rate;
        }
    }

    public double AverageLatencyMilliseconds => LatencyMilliseconds;
    public double CurrentLatencyMilliseconds => LatencyMilliseconds;

    public int InputLatencyFrames => _runner.InputLatencyFrames;

    /// <summary>Frames dropped because the feeder fell behind (diagnostics).</summary>
    public long SkippedFrames { get; private set; }

    /// <summary>True while the feeder is draining the driver ring.</summary>
    public bool IsRunning => !_faulted && !_stop && _feeder.IsAlive;

    public void Start()
    {
        if (_faulted)
        {
            throw new InvalidOperationException("The ASIO input is no longer available.");
        }

        if (_feeder.IsAlive)
        {
            return;
        }

        _stop = false;
        _feeder.Start();
    }

    private void Feed()
    {
        using var mmcss = MmcssScope.Enter(priority: AvrtPriority.Critical);
        while (!_stop)
        {
            AsioInputRing? ring = _runner.Input;
            if (ring == null)
            {
                Thread.Sleep(5);
                continue;
            }

            ring.Wait(4);
            if (_stop)
            {
                break;
            }

            if (ring.ConsumeResetRequest())
            {
                // A driver reset/reinitialize invalidates the audio already in
                // the ring. The feeder is the consumer, so it can safely drop
                // the stale head and fade back in.
                ring.SkipOldest(ring.AvailableFrames);
                _fadeFrames = TrimFadeFrames;
            }

            while (!_stop)
            {
                int channels = ring.Channels;
                int available = ring.AvailableFrames;
                if (available <= 0)
                {
                    break;
                }

                if (available > MaxBacklogFrames)
                {
                    int dropped = ring.SkipOldest(available - KeepBacklogFrames);
                    SkippedFrames += dropped;
                    _fadeFrames = TrimFadeFrames;
                    available = ring.AvailableFrames;
                }

                int frames = Math.Min(available, PacketFrames);
                if (frames <= 0)
                {
                    break;
                }

                int read = ring.Read(_samples.AsSpan(0, frames * channels));
                int readFrames = read / Math.Max(1, channels);
                if (readFrames <= 0)
                {
                    break;
                }

                if (_fadeFrames > 0)
                {
                    int fade = Math.Min(readFrames, _fadeFrames);
                    for (int frame = 0; frame < fade; frame++)
                    {
                        float gain = 1f - ((_fadeFrames - frame) / (float)TrimFadeFrames);
                        int index = frame * channels;
                        for (int channel = 0; channel < channels; channel++)
                        {
                            _samples[index + channel] *= gain;
                        }
                    }

                    _fadeFrames -= fade;
                }

                int floats = readFrames * channels;
                Buffer.BlockCopy(_samples, 0, _bytes, 0, floats * sizeof(float));
                _args.Set(_bytes, floats * sizeof(float));
                try
                {
                    DataAvailable?.Invoke(this, _args);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A faulty tap must not kill the capture thread.
                    Ruse.App.Diagnostics.AppLog.Warning(
                        $"ASIO capture '{Name}' consumer failed: {ex.Message}");
                }
            }
        }
    }

    private void OnRunnerFaulted(string message)
    {
        if (_stop || _faulted)
        {
            return;
        }

        _faulted = true;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (!_stop)
            {
                RecordingStopped?.Invoke(
                    this, new StoppedEventArgs(new InvalidOperationException(message)));
            }
        });
    }

    public void Stop()
    {
        _stop = true;
        if (_feeder.IsAlive && Thread.CurrentThread != _feeder)
        {
            _feeder.Join(2000);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        _runner.Faulted -= OnRunnerFaulted;
        _runner.ReleaseInput();
    }
}
