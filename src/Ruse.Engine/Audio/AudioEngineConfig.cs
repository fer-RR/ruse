namespace Ruse.App.Audio;

/// <summary>
/// Global audio-engine timing choices. Values are read when a graph/output is
/// started; changing them while routing is active requires a restart.
/// </summary>
public static class AudioEngineConfig
{
    public const int SampleRate = 48000;
    public const int MinBlockFrames = 120;
    public const int MaxBlockFrames = 480;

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

    /// <summary>Crossfade length in frames at 48 kHz.</summary>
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
