using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Ruse.App.Audio;

public enum SourceKind
{
    Application,
    Device,
    SystemLoopback,
    File,
    Tone,
    Synth,
    Tts,
    Network,
    Timeline,
}

/// <summary>A capture source with per-consumer audio copies.</summary>
public sealed partial class SourceNode : IDisposable
{
    private IDisposable? _capture;
    private volatile float _meterLevel;
    private volatile float _meterLevelLeft;
    private volatile float _meterLevelRight;
    private volatile float _meterDbLeft = -60f;
    private volatile float _meterDbRight = -60f;
    private volatile bool _clipping;
    private int _sourceChannels;
    private int _sourceSampleRate;
    private int _sourceBitsPerSample = 32;
    private uint _sourceChannelMask;
    private bool _sourcePreferDiscrete;
    private AudioChannelLayout _channelLayout = AudioChannelLayout.Stereo;
    private SourceChannelMode _channelMode = SourceChannelMode.Auto;
    private int _channelPair;
    private int _monoChannel;
    private bool _includeLfe;
    private double _fileDurationSeconds;
    private long _fileStartTimestamp;
    private long _driftFrames;
    private long _driftLastTicks;
    private long _driftLastPacketTicks;
    private readonly TimestampDriftTracker _timestampDrift = new();
    private bool _timestampDisabledLogged;
    private double _driftPpm;
    private int _driftWindows;
    private volatile bool _driftReady;
    private double _outputClockPpm = double.NaN;
    private bool _ttsStreaming;

    // Every consumer of this source (each output route) takes its own copy of
    // the audio. Sharing one queue would mean two outputs split the signal
    // between them instead of both hearing it.
    private readonly List<Subscription> _subscriptions = new();
    private readonly object _subscriptionLock = new();
    private Subscription[] _subscriptionSnapshot = Array.Empty<Subscription>();

    private readonly List<NativeSubscription> _nativeSubscriptions = new();
    private readonly object _nativeSubscriptionLock = new();
    private NativeSubscription[] _nativeSnapshot = Array.Empty<NativeSubscription>();

    // Everything is normalized to the mixer's 48 kHz stereo format before it
    // reaches the subscribers, so mixed sources never drift out of pitch/channel.
    private FormatConverter? _converter;
    private readonly List<float> _convertScratch = new(16384);

    // WASAPI endpoints deliver the mix format (32-bit float), while the process
    // loopback endpoint is fed a 32-bit PCM WAVEFORMATEX (16-bit fallback).
    // Both reach the same converter, but they need different decoding on the
    // way in.
    private bool _sourceIsFloat = true;
    private float[] _pcmScratch = new float[16384];
    private const int MaxDecodeSamples = 1_048_576;

    public string Id { get; }
    public SourceKind Kind { get; }
    public bool IsMetronome { get; private set; }
    private float _metronomeBpm = 120f;
    private int _metronomeBeatsPerBar = 4;
    public float MetronomeBpm => _metronomeBpm;
    public int MetronomeBeatsPerBar => _metronomeBeatsPerBar;
    public string Title { get; set; }
    public uint? ProcessId { get; private set; }
    public string? ProcessName { get; set; }
    public string? DeviceId { get; }
    public string? FilePath { get; private set; }
    public int NetworkPort { get; private set; } = NetworkPcm.DefaultPort;
    public string? NetworkError => (_capture as NetworkPcmCapture)?.LastError;
    public double NetworkBufferedMs => (_capture as NetworkPcmCapture)?.BufferedMs ?? 0;
    public long NetworkPackets => (_capture as NetworkPcmCapture)?.Packets ?? 0;
    public long NetworkLostPackets => (_capture as NetworkPcmCapture)?.LostPackets ?? 0;
    public long NetworkUnderruns => (_capture as NetworkPcmCapture)?.Underruns ?? 0;
    public long NetworkStreamResets => (_capture as NetworkPcmCapture)?.StreamResets ?? 0;
    public int TtsQueuedFiles => (_capture as TtsAudioCapture)?.QueuedFiles ?? 0;
    public int TtsQueuedFrames => (_capture as TtsStreamCapture)?.QueuedFrames ?? 0;
    public bool IsTtsStreaming => _capture is TtsStreamCapture;

    private volatile bool _timelineRunning;
    public bool IsRunning => (_timelineRunning || _capture != null) && !_faulted &&
        (_capture is not AudioFileCapture file || file.IsRunning) &&
        (_capture is not TtsAudioCapture tts || tts.IsRunning) &&
        (_capture is not TtsStreamCapture stream || stream.IsRunning) &&
        (_capture is not AsioCapture asio || asio.IsRunning) &&
        (_capture is not NetworkPcmCapture network || network.IsRunning);

    /// <summary>Raised when the capture stream stops by itself (device lost, error).</summary>
    public event Action<SourceNode, string>? Faulted;

    private volatile bool _faulted;
    private volatile bool _stopRequested;
    private float _timelineGateSmoothed = 1f;

    public volatile float Gain = 1.0f;
    public volatile float TimelineGate = 1f;
    private volatile string? _groupKey;

    public string? GroupKey
    {
        get => _groupKey;
        set
        {
            if (string.Equals(_groupKey, value, StringComparison.Ordinal))
            {
                return;
            }

            _groupKey = value;
            MixerGroupBus.NotifyMembershipChanged();
        }
    }
    public volatile bool Muted;
    public volatile bool Solo;
    public string? SelectedOutputId { get; set; }
    public float MeterLevel => _meterLevel;
    public float MeterLevelLeft => _meterLevelLeft;
    public float MeterLevelRight => _meterLevelRight;
    public float MeterDbLeft => _meterDbLeft;
    public float MeterDbRight => _meterDbRight;
    public bool Clipping => _clipping;

    /// <summary>Total stereo frames captured since <see cref="Start"/> (diagnostics).</summary>
    public long CapturedFrames { get; private set; }

    /// <summary>Raw source frames accepted before conversion (diagnostics/drift).</summary>
    public long SourceFrames => Interlocked.Read(ref _sourceFrames);

    private long _sourceFrames;

    /// <summary>Bytes allocated by the capture thread while decoding (diagnostics).</summary>
    public long CaptureAllocatedBytes { get; private set; }

    public static bool SupportsApplicationCapture => ProcessLoopbackCapture.IsSupported;

    public int Channels => _sourceChannels;
    public int SampleRate => _sourceSampleRate;
    public bool IsResampling => _converter?.IsResampling == true;
    public double ResamplerLatencyMs => _converter?.LatencyMilliseconds ?? 0;
    public int BitsPerSample => _sourceBitsPerSample;

    /// <summary>Detected speaker layout of the capture stream.</summary>
    public AudioChannelLayout ChannelLayout => _channelLayout;
    public string ChannelLayoutName => _channelLayout.Name;
    public bool HasSurroundLayout => _channelLayout.HasSurroundRoles;
    public bool HasHeightLayout => _channelLayout.HasHeightRoles;
    public bool HasChannelChoice => _sourceChannels > 2;

    /// <summary>Saved channel mode; Auto lets the source choose a safe default.</summary>
    public SourceChannelMode ChannelMode => _channelMode;
    public SourceChannelMode EffectiveChannelMode => ResolveChannelMode();
    public int ChannelPair => _channelPair;
    public int MonoChannel => _monoChannel;
    public bool IncludeLfe => _includeLfe;

    /// <summary>
    /// Selects how a multichannel capture reaches the stereo graph. Pair and
    /// mono selection extract channels; surround downmix uses the detected
    /// speaker layout. The change is live and fades the capture back in.
    /// </summary>
    public void SetChannelMode(
        SourceChannelMode mode,
        int pair = 0,
        int monoChannel = 0,
        bool includeLfe = false)
    {
        mode = Enum.IsDefined(typeof(SourceChannelMode), mode)
            ? mode
            : SourceChannelMode.Auto;
        pair = Math.Max(0, pair);
        monoChannel = Math.Max(0, monoChannel);
        if (mode == _channelMode &&
            pair == _channelPair &&
            monoChannel == _monoChannel &&
            includeLfe == _includeLfe)
        {
            return;
        }

        _channelMode = mode;
        _channelPair = pair;
        _monoChannel = monoChannel;
        _includeLfe = includeLfe;
        RebuildConverter();
    }

    private SourceChannelMode ResolveChannelMode()
    {
        if (_channelMode != SourceChannelMode.Auto)
        {
            return _channelMode;
        }

        if (_sourceChannels <= 2 || _channelLayout.IsDiscrete)
        {
            return SourceChannelMode.StereoPair;
        }

        // Capture endpoints are usually discrete inputs; playback captures and
        // files are render layouts. This avoids treating inputs 3+4 on a
        // four-channel interface as rear surround.
        if (Kind is SourceKind.SystemLoopback or SourceKind.File &&
            _channelLayout.HasSurroundRoles)
        {
            return SourceChannelMode.SurroundDownmix;
        }

        return SourceChannelMode.StereoPair;
    }

    private void RebuildConverter()
    {
        if (_sourceChannels <= 0 || _sourceSampleRate <= 0)
        {
            return;
        }

        var converter = new FormatConverter(
            _sourceChannels,
            _sourceSampleRate,
            AudioEngineConfig.SampleRate,
            FormatConverterQuality.Auto,
            _channelLayout,
            ResolveChannelMode(),
            _channelPair,
            _monoChannel,
            _includeLfe);
        converter.PrepareResampler();
        if (_driftReady)
        {
            double outputPpm = double.IsNaN(_outputClockPpm) ? 0.0 : _outputClockPpm;
            converter.SetDriftPpm(Math.Clamp(_driftPpm - outputPpm, -500.0, 500.0));
        }

        _converter = converter;
        MarkCaptureDiscontinuity();
        InvalidateNativeSubscriptions();
    }

    /// <summary>True when a device capture is actually using IAudioClient3 low-latency mode.</summary>
    public bool CaptureLowLatencyActive =>
        (_capture is DeviceCapture capture && capture.LowLatencyActive) ||
        (_capture is AsioCapture asio && asio.LowLatencyActive);

    public SourceNode(string title, SourceKind kind, uint? processId = null, string? deviceId = null,
        string? processName = null, string? filePath = null, bool fileLoop = false, float fileSpeed = 1f,
        string? id = null, int fileRootNote = 60, int fileTargetNote = 60, float filePitchCents = 0f,
        bool fileTapeMode = false)
    {
        Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id;
        Title = title;
        Kind = kind;
        ProcessId = processId;
        ProcessName = processName;
        DeviceId = deviceId;
        FilePath = filePath;
        FileLoop = fileLoop;
        FileSpeed = Math.Clamp(fileSpeed, 0.5f, 2f);
        FileRootNote = Math.Clamp(fileRootNote, 0, 127);
        FileTargetNote = Math.Clamp(fileTargetNote, Math.Max(0, FileRootNote - 24), Math.Min(127, FileRootNote + 24));
        FilePitchCents = Math.Clamp(float.IsFinite(filePitchCents) ? filePitchCents : 0f, -100f, 100f);
        FileTapeMode = fileTapeMode;
        _fileDurationSeconds = SafeDuration(filePath);
    }

    private static double SafeDuration(string? path) =>
        TrustedPath.IsLocalFile(path) ? AudioFileCapture.GetDuration(path!) : 0;

    public bool FileLoop { get; private set; }
    public float FileSpeed { get; private set; } = 1f;
    public int FileRootNote { get; private set; } = 60;
    public int FileTargetNote { get; private set; } = 60;
    public float FilePitchCents { get; private set; }
    public bool FileTapeMode { get; private set; }
    public float FilePitchSemitones => FileTargetNote - FileRootNote + FilePitchCents / 100f;

    public float ToneFrequency { get; private set; } = 1000f;
    public ToneWaveform ToneWave { get; private set; } = ToneWaveform.Sine;
    public float ToneLevelDb { get; private set; } = -18f;

    /// <summary>
    /// Extra audio buffered for a live capture before consumers start reading.
    /// A real capture start sets this to absorb WASAPI packet jitter; test
    /// sources leave it at zero so injected blocks are returned immediately.
    /// </summary>
    public double CaptureBufferMs
    {
        get => Volatile.Read(ref _captureBufferMs);
        set => Volatile.Write(ref _captureBufferMs, Math.Clamp((int)Math.Round(value), 0, 200));
    }

    private int _captureBufferMs;

    /// <summary>Jitter buffer used by a real capture stream (about two 10 ms packets).</summary>
    public const double LiveCaptureBufferMs = 20.0;

    /// <summary>Small lead used by software generators and the live capture jitter buffer.</summary>
    public double PrebufferMs => Kind is SourceKind.Tone or SourceKind.Synth or SourceKind.File or SourceKind.Tts
        ? AudioEngineConfig.GeneratorPrebufferMs
        : CaptureBufferMs > 0 ? CaptureBufferMs : 0.0;

    public double CaptureLatencyMs => Kind switch
    {
        SourceKind.Device => _capture switch
        {
            AsioCapture asio => asio.LatencyMilliseconds + LiveCaptureLatencyMs,
            DeviceCapture device => device.LatencyMilliseconds + LiveCaptureLatencyMs,
            _ => 10.0 + LiveCaptureLatencyMs,
        },
        SourceKind.Application or SourceKind.SystemLoopback => 10.0 + LiveCaptureLatencyMs,
        SourceKind.Network => NetworkPcm.DefaultBufferMs + LiveCaptureLatencyMs,
        SourceKind.Tone or SourceKind.Synth or SourceKind.File or SourceKind.Tts => PrebufferMs,
        _ => 0.0,
    };

    /// <summary>
    /// The audio actually waiting in the live jitter ring. The configured
    /// capture buffer is only a cap: the ring settles wherever the producer and
    /// consumer balance out, so reporting the cap overstates the real latency.
    /// A source with no consumer holds no audio, so it contributes nothing.
    /// </summary>
    private double LiveCaptureLatencyMs
    {
        get
        {
            var subscriptions = Volatile.Read(ref _subscriptionSnapshot);
            if (subscriptions.Length == 0)
            {
                return 0.0;
            }

            double worst = 0;
            for (int i = 0; i < subscriptions.Length; i++)
            {
                worst = Math.Max(worst, subscriptions[i].BufferedMs);
            }

            return worst;
        }
    }

    public SynthSettings Synth { get; private set; } = SynthSettings.Default;

    /// <summary>Updates the procedural generator. Takes effect immediately when running.</summary>
    public void SetSynth(SynthSettings settings)
    {
        Synth = settings.Clamped();
        if (_capture is SynthGeneratorCapture synth)
        {
            synth.Set(Synth);
        }
    }

    /// <summary>Updates the test signal. Takes effect immediately when running.</summary>
    public void SetTone(float frequency, ToneWaveform waveform, float levelDb)
    {
        ToneFrequency = Math.Clamp(frequency, 20f, 20000f);
        ToneWave = waveform;
        ToneLevelDb = Math.Clamp(levelDb, -60f, 0f);
        if (_capture is ToneGeneratorCapture tone)
        {
            tone.Set(ToneFrequency, ToneWave, ToneLevelDb);
        }
    }

    public void SetMetronome(float bpm, int beatsPerBar)
    {
        IsMetronome = true;
        _metronomeBpm = Math.Clamp(bpm, 20f, 300f);
        _metronomeBeatsPerBar = Math.Clamp(beatsPerBar, 1, 16);
        if (_capture is MetronomeCapture metronome)
        {
            metronome.Set(_metronomeBpm, _metronomeBeatsPerBar);
        }
    }

    public void SetNetworkPort(int port)
    {
        bool wasRunning = IsRunning;
        Stop();
        NetworkPort = Math.Clamp(port, 1, 65535);
        if (wasRunning)
        {
            Start();
        }
    }
    
    public bool HasFile => Kind is SourceKind.File or SourceKind.Tts &&
        TrustedPath.IsLocalFile(FilePath) && File.Exists(FilePath);

    public void SetTtsAudio(string path)
    {
        bool wasRunning = IsRunning;
        Stop();
        FilePath = TrustedPath.NormalizeLocalFile(path);
        _fileDurationSeconds = SafeDuration(FilePath);
        if (wasRunning)
        {
            Start();
        }
    }
    
    public void EnqueueTtsAudio(string path)
    {
        if (_capture is TtsAudioCapture tts)
        {
            tts.Enqueue(path);
            return;
        }
        SetTtsAudio(path);
        Start();
    }
    
    public void CompleteTtsAudio() => (_capture as TtsAudioCapture)?.Complete();

    public void StartTtsStream()
    {
        Stop();
        _ttsStreaming = true;
        Start();
    }

    public void EnqueueTtsSamples(ReadOnlySpan<float> samples, CancellationToken token = default) =>
        (_capture as TtsStreamCapture)?.Enqueue(samples, token);

    public void CompleteTtsStream() => (_capture as TtsStreamCapture)?.Complete();
    
    public void ClearTtsAudio()
    {
        Stop();
        FilePath = null;
    }
    
    public void SetFile(string path, bool loop)
    {
        bool wasRunning = IsRunning;
        Stop();
        FilePath = TrustedPath.NormalizeLocalFile(path);
        FileLoop = loop;
        _fileDurationSeconds = SafeDuration(FilePath);
        if (wasRunning)
        {
            Start();
        }
    }

    /// <summary>
    /// Starts a file source at a shared Stopwatch timestamp. File players that
    /// receive the same timestamp produce the same sample at the same time, so
    /// stems and other grouped files stay phase-aligned.
    /// </summary>
    public void StartAt(long startTimestamp)
    {
        if (Kind != SourceKind.File || IsRunning)
        {
            Start();
            return;
        }

        _fileStartTimestamp = startTimestamp;
        try
        {
            Start();
        }
        finally
        {
            if (_fileStartTimestamp == startTimestamp)
            {
                _fileStartTimestamp = 0;
            }
        }
    }

    public void SetFileSpeed(float speed)
    {
        FileSpeed = Math.Clamp(speed, 0.5f, 2f);
        if (_capture is AudioFileCapture file)
        {
            file.Speed = FileSpeed;
        }
    }

    public void SetFileNote(int rootNote, int targetNote, float cents)
    {
        FileRootNote = Math.Clamp(rootNote, 0, 127);
        FileTargetNote = Math.Clamp(targetNote, Math.Max(0, FileRootNote - 24), Math.Min(127, FileRootNote + 24));
        FilePitchCents = Math.Clamp(float.IsFinite(cents) ? cents : 0f, -100f, 100f);
        if (_capture is AudioFileCapture file)
        {
            file.PitchSemitones = FilePitchSemitones;
        }
    }
    
    public void SetFileLoop(bool loop)
    {
        FileLoop = loop;
        if (_capture is AudioFileCapture file)
        {
            file.Loop = loop;
        }
    }

    public void SetFileTapeMode(bool enabled)
    {
        FileTapeMode = enabled;
        if (_capture is AudioFileCapture file)
        {
            file.TapeMode = enabled;
        }
    }

    public void RestartFile()
    {
        if (_capture is AudioFileCapture file)
        {
            file.Restart();
            return;
        }

        if (Kind == SourceKind.File)
        {
            Start();
        }
    }

    public double FilePositionSeconds =>
        _capture is AudioFileCapture file ? file.PositionSeconds : 0;

    public double FileDurationSeconds =>
        _capture is AudioFileCapture file ? file.DurationSeconds : _fileDurationSeconds;

    public bool FilePaused => _capture is AudioFileCapture file && file.IsPaused;

    public void PauseFile()
    {
        if (_capture is AudioFileCapture file) file.Pause();
    }

    public void ResumeFile()
    {
        if (_capture is AudioFileCapture file) file.Resume();
    }

    public void SeekFile(double seconds)
    {
        if (_capture is AudioFileCapture file) file.Seek(seconds);
    }

    /// <summary>Points an app source at a new process instance.</summary>
    public void RetargetApplication(uint processId, string? processName = null)
    {
        if (Kind != SourceKind.Application)
        {
            return;
        }

        if (ProcessId == processId)
        {
            if (!string.IsNullOrWhiteSpace(processName)) ProcessName = processName;
            return;
        }

        bool wasRunning = IsRunning;
        if (wasRunning) Stop();
        ProcessId = processId;
        if (!string.IsNullOrWhiteSpace(processName)) ProcessName = processName;
        if (wasRunning) Start();
    }
}
