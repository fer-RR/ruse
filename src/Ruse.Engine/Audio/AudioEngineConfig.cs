namespace Ruse.App.Audio;

/// <summary>
/// Global audio-engine timing choices. Values are read when a graph/output is
/// started; changing them while routing is active requires a restart.
/// </summary>
public static class AudioEngineConfig
{
    private static int _sampleRate = 48000;
    private const int MinBlockTenthsMs = 25;
    private const int MaxBlockTenthsMs = 100;
    public static int MinBlockFrames => Math.Max(1, (int)Math.Round(MinBlockTenthsMs / 10.0 * SampleRate / 1000.0));
    public static int MaxBlockFrames => Math.Max(MinBlockFrames, (int)Math.Round(MaxBlockTenthsMs / 10.0 * SampleRate / 1000.0));

    private static int _blockFrames = 240;
    private static int _engineCushionFrames = 480;
    private static int _outputBufferPeriods = 2;
    private static int _outputBufferManualMs;
    private static int _elasticRing;
    private static int _version;
    private static int _crossfadeMs = 5;
    private static int _crossfadeFrames = 240;
    private static int _manualCaptureBuffer;
    private static int _captureBufferMs = 20;
    private static int _generatorPrebufferMs = 30;
    private static int _exclusiveSafetyMarginMs = 2;
    private static int _matchBlockToDevice;
    private static int _configuredBlockFrames = 240;

    /// <summary>
    /// Graph sample rate. Set before routing starts; changing it while routing is
    /// active requires the graph to be rebuilt. Supported: 44.1, 48 and 96 kHz.
    /// </summary>
    public static int SampleRate => Volatile.Read(ref _sampleRate);

    /// <summary>
    /// Selects the graph rate and rescales the current block/cushion timing so
    /// the configured milliseconds survive the change. Returns false for an
    /// unsupported rate.
    /// </summary>
    public static bool SetSampleRate(int sampleRate)
    {
        if (sampleRate is not (44100 or 48000 or 96000))
        {
            return false;
        }

        int previous = Interlocked.Exchange(ref _sampleRate, sampleRate);
        if (previous == sampleRate)
        {
            return true;
        }

        int block = Rescale(Volatile.Read(ref _blockFrames), previous, sampleRate);
        int cushion = Rescale(Volatile.Read(ref _engineCushionFrames), previous, sampleRate);
        Volatile.Write(ref _blockFrames, Math.Clamp(block, MinBlockFrames, MaxBlockFrames));
        Volatile.Write(ref _engineCushionFrames, Math.Max(Volatile.Read(ref _blockFrames), cushion));
        Volatile.Write(ref _crossfadeFrames,
            Math.Max(1, Volatile.Read(ref _crossfadeMs) * sampleRate / 1000));
        Interlocked.Increment(ref _version);
        return true;
    }

    private static int Rescale(int frames, int fromRate, int toRate) =>
        fromRate > 0
            ? Math.Max(1, (int)Math.Round(frames * (double)toRate / fromRate))
            : frames;

    /// <summary>Jitter buffer target for live captures, in milliseconds.</summary>
    public static int CaptureBufferMs
    {
        get => Volatile.Read(ref _captureBufferMs);
        set => Volatile.Write(ref _captureBufferMs, Math.Clamp(value, 5, 60));
    }

    /// <summary>Lead used by generators and file/TTS sources, in milliseconds.</summary>
    public static int GeneratorPrebufferMs
    {
        get => Volatile.Read(ref _generatorPrebufferMs);
        set => Volatile.Write(ref _generatorPrebufferMs, Math.Clamp(value, 0, 100));
    }

    /// <summary>When true, live captures use <see cref="CaptureBufferMs"/> verbatim.</summary>
    public static bool ManualCaptureBuffer
    {
        get => Volatile.Read(ref _manualCaptureBuffer) != 0;
        set => Volatile.Write(ref _manualCaptureBuffer, value ? 1 : 0);
    }

    /// <summary>Extra output cushion above two device periods in exclusive mode.</summary>
    public static int ExclusiveSafetyMarginMs
    {
        get => Volatile.Read(ref _exclusiveSafetyMarginMs);
        set => Volatile.Write(ref _exclusiveSafetyMarginMs, Math.Clamp(value, 0, 10));
    }

    /// <summary>Fade applied when a buffer starves, is trimmed or resumes.</summary>
    public static int CrossfadeMs
    {
        get => Volatile.Read(ref _crossfadeMs);
        set
        {
            int ms = Math.Clamp(value, 2, 20);
            Volatile.Write(ref _crossfadeMs, ms);
            Volatile.Write(ref _crossfadeFrames, ms * SampleRate / 1000);
        }
    }

    /// <summary>Crossfade length in frames at the active graph sample rate.</summary>
    public static int CrossfadeFrames => Volatile.Read(ref _crossfadeFrames);

    public static bool ElasticRing
    {
        get => Volatile.Read(ref _elasticRing) != 0;
        set
        {
            if (value == ElasticRing) return;
            Volatile.Write(ref _elasticRing, value ? 1 : 0);
            Interlocked.Increment(ref _version);
        }
    }

    public static int Version => Volatile.Read(ref _version);

    public static int BlockFrames
    {
        get => Volatile.Read(ref _blockFrames);
        set => Volatile.Write(ref _blockFrames,
            Math.Clamp(value, MinBlockFrames, MaxBlockFrames));
    }

    /// <summary>
    /// When true the automatic profile lets a direct ASIO output re-align the
    /// graph block to the driver buffer, which removes most of the render ring
    /// from the monitoring path. An explicit manual block size keeps control.
    /// </summary>
    public static bool MatchBlockToDevice
    {
        get => Volatile.Read(ref _matchBlockToDevice) != 0;
        set => Volatile.Write(ref _matchBlockToDevice, value ? 1 : 0);
    }

    /// <summary>
    /// The block size the profile chose before any device alignment. An
    /// isolated VST3 pays a process hop per block, so it keeps this size.
    /// </summary>
    public static int ConfiguredBlockFrames
    {
        get => Volatile.Read(ref _configuredBlockFrames);
        set => Volatile.Write(ref _configuredBlockFrames,
            Math.Clamp(value, MinBlockFrames, MaxBlockFrames));
    }

    public static int EngineCushionFrames
    {
        get => Volatile.Read(ref _engineCushionFrames);
        set => Volatile.Write(ref _engineCushionFrames,
            Math.Max(BlockFrames, value));
    }

    public static int OutputBufferPeriods
    {
        get => Volatile.Read(ref _outputBufferPeriods);
        set => Volatile.Write(ref _outputBufferPeriods, Math.Clamp(value, 1, 3));
    }

    public static int OutputBufferManualMs
    {
        get => Volatile.Read(ref _outputBufferManualMs);
        set => Volatile.Write(ref _outputBufferManualMs, Math.Clamp(value, 0, 40));
    }

    public static int FramesForMs(double milliseconds) =>
        Math.Clamp((int)Math.Round(milliseconds * SampleRate / 1000.0),
            MinBlockFrames, MaxBlockFrames);

    public static int CushionFramesForMs(double milliseconds) =>
        Math.Clamp((int)Math.Round(milliseconds * SampleRate / 1000.0),
            MinBlockFrames, 2400);

    public static void Configure(
        int blockFrames,
        int engineCushionFrames,
        int outputBufferPeriods,
        int outputBufferManualMs)
    {
        BlockFrames = blockFrames;
        EngineCushionFrames = engineCushionFrames;
        OutputBufferPeriods = outputBufferPeriods;
        OutputBufferManualMs = outputBufferManualMs;
        Interlocked.Increment(ref _version);
    }
}
