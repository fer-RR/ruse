using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>
/// In-memory <see cref="IAsioSession"/> used by the headless ASIO test. It
/// records the lifecycle and can inject a buffer-range rejection or a driver
/// reset, so the runner's retry and recovery paths are covered without hardware.
/// </summary>
internal sealed class FakeAsioSession : IAsioSession
{
    public int Frames { get; set; } = 256;
    public int SampleRateValue { get; set; } = 48000;

    /// <summary>When true, the next <see cref="Configure"/> reports a new range.</summary>
    public bool ThrowRangeOnce { get; set; }
    public int RangeMin { get; set; } = 128;
    public int RangeMax { get; set; } = 512;

    public int ConfigureCount { get; private set; }
    public int StartCount { get; private set; }
    public int StopCount { get; private set; }
    public int ReinitializeCount { get; private set; }
    public int DisposeCount { get; private set; }

    public event Action<string>? Stopped;
    public event Action? ResetRequested;
    public event Action? ResyncRequested;
    public event Action? LatenciesChanged;

    public AsioStartInfo Configure(AsioSessionConfig config, AsioProcessCallback processor)
    {
        ConfigureCount++;
        if (ThrowRangeOnce)
        {
            ThrowRangeOnce = false;
            throw new AsioBufferRangeException(
                RangeMin,
                RangeMax,
                new ArgumentOutOfRangeException("requestedBufferSize"));
        }

        return new AsioStartInfo(
            Frames,
            SampleRateValue,
            config.InputChannels.Length,
            InputLatencySamples,
            OutputLatencySamples);
    }

    public void Start() => StartCount++;

    public void Stop() => StopCount++;

    public void Reinitialize() => ReinitializeCount++;

    public int FramesPerBuffer => Frames;
    public int SampleRate => SampleRateValue;
    public int InputLatencySamples { get; set; }
    public int OutputLatencySamples { get; set; }

    public void RaiseReset() => ResetRequested?.Invoke();
    public void RaiseResync() => ResyncRequested?.Invoke();
    public void RaiseLatency() => LatenciesChanged?.Invoke();
    public void RaiseStopped(string message) => Stopped?.Invoke(message);

    public void Dispose()
    {
        DisposeCount++;
        Stopped = null;
        ResetRequested = null;
        ResyncRequested = null;
        LatenciesChanged = null;
    }
}
