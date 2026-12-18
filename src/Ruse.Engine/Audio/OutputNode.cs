using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>A render endpoint with its own mixing thread.</summary>
public sealed partial class OutputNode : IDisposable
{
    private MMDevice _device;
    private volatile WasapiPlayer? _wasapiOut;
    private OutputWaveBuffer? _buffer;
    private DirectGraphProvider? _directProvider;
    private TpdfDitherWaveProvider? _dither;
    private bool _ditherEligible;
    private volatile bool _followGraphClock;
    private float[] _directMix = Array.Empty<float>();
    private byte[] _directBytes = Array.Empty<byte>();
    private Thread? _pumpThread;
    private volatile bool _running;
    private AudioWatchdogToken? _watchdog;
    private float _meterLevel;
    private float _meterLevelLeft;
    private float _meterLevelRight;
    private float _meterDbLeft = -60f;
    private float _meterDbRight = -60f;

    // File path: when set, the mix is written to disk instead of a device.
    private AudioFileRecorder? _recorder;
    private string? _recordingPath;
    private AudioFileFormat _recordingFormat = AudioFileFormat.Wav24;
    private double _lastRecordedSeconds;
    private string? _lastRecordingError;
    private int _recorderSkipFrames;

    /// <summary>Persistent recorder control state.</summary>
    public RecorderMode RecorderMode { get; set; } = RecorderMode.Off;
    public bool AutoSave { get; set; }
    public double RecorderSilenceStopSeconds { get; set; }
    public double RecorderStartThresholdDb { get; set; } = -40;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string DeviceId { get; private set; }
    public string Title { get; set; }
    public volatile float Volume = 1.0f;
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
    public volatile bool Solo;
    public volatile bool Muted;

    /// <summary>Master clip guard for every output; set from settings.</summary>
    public static volatile bool ClipGuardEnabled = true;

    /// <summary>
    /// Add TPDF dither when the actual output stream quantizes to 16-bit PCM.
    /// Set from settings; has no effect on float or 24-bit endpoints.
    /// </summary>
    public static volatile bool DitherEnabled;

    /// <summary>Try IAudioClient3 low-latency shared mode before normal shared mode.</summary>
    public static volatile bool LowLatencyWasapi = true;

    /// <summary>Request raw WASAPI output to bypass Windows audio enhancements.</summary>
    public static volatile bool RawMode;

    /// <summary>
    /// Render graph blocks directly in this output's WASAPI callback. Only the
    /// primary device output is selected by the app; secondary outputs keep the
    /// pump path.
    /// </summary>
    public bool DirectGraphOutput { get; set; }

    /// <summary>
    /// Pump buffer period override for this output. 0 uses the global
    /// <see cref="AudioEngineConfig.OutputBufferPeriods"/>. Direct outputs do
    /// not use the pump buffer, but the override still applies if direct mode
    /// falls back to the pump path.
    /// </summary>
    public int PumpBufferPeriodsOverride { get; set; }

    /// <summary>
    /// Drains the graph blocks submitted by another output's callback clock
    /// instead of pacing an independent render clock. A file recorder has no
    /// device clock of its own; when a direct or ASIO output drives the graph,
    /// letting the recorder request extra render passes overfills that output's
    /// engine ring (and forces audible trims). The recorder still receives its
    /// own mix; only the clock source changes.
    /// </summary>
    public bool FollowGraphClock
    {
        get => _followGraphClock;
        set => _followGraphClock = value;
    }

    /// <summary>Try exclusive-mode WASAPI when possible.</summary>
    public static volatile bool ExclusiveMode;

    /// <summary>Look-ahead frames used by the master clip guard.</summary>
    public static volatile int ClipGuardLookaheadFrames = 64;

    /// <summary>True while the guard is reducing gain on this output.</summary>
    public bool ClipGuardActive { get; internal set; }

    internal bool BypassClipGuardForTest { get; set; }

    private readonly ClipGuard _clipGuard = new();
    private readonly ClipGuard _nativeClipGuard = new();
    private static int SampleRate => AudioEngineConfig.SampleRate;

    /// <summary>True when this output records to a file rather than a device.</summary>
    public bool IsFileRecorder { get; private set; }

    /// <summary>
    /// True when the shared graph renderer owns this output's mix. Test sinks
    /// use the per-route renderer so engine-level self-tests stay valid.
    /// </summary>
    internal bool UseGraphEngine { get; set; } = true;

    /// <summary>Routes this output through the shared graph renderer.</summary>
    public void EnableGraphEngine() => UseGraphEngine = true;

    /// <summary>True when this output is rendered by the shared graph engine.</summary>
    public bool UsesGraphEngine => UseGraphEngine;

    private SourceNode? _nativeSource;
    private SourceNode.NativeSubscription? _nativeSubscription;
    private int _nativeSampleRate;
    private int _nativeChannels;
    private int _outputSampleRate = 48000;
    private volatile bool _endpointResampling;
    private int _recorderSampleRate = 48000;
    private FormatConverter? _recorderConverter;
    private readonly List<float> _recorderConverted = new(16384);
    private float[] _nativeScratch = Array.Empty<float>();
    private float _nativeAppliedGain = float.NaN;
    private float _directOutputGain = float.NaN;
    private IAudioProcessor[] _nativeProcessors = Array.Empty<IAudioProcessor>();
    private IAudioProcessor[] _nativeTemplates = Array.Empty<IAudioProcessor>();
    private Route.ParameterBinding[] _nativeBindings = Array.Empty<Route.ParameterBinding>();
    private readonly List<IAudioProcessor> _retiredNativeProcessors = new();
    private bool _nativeFaultReported;
    private int _pumpFaultStreak;
    private bool _pumpFaultReported;
    private int _disposeRetryQueued;
    private int _resourcesDisposed;

    // ASIO path: one shared runner per driver, one output sink per node.
    private string? _asioDriverName;
    private AsioRunner? _asioRunner;
    private AsioOutputSink? _asioSink;

    /// <summary>True when this output renders through an ASIO driver.</summary>
    public bool IsAsioOutput => _asioDriverName != null;

    /// <summary>ASIO buffer size granted by the driver, or 0 for non-ASIO outputs.</summary>
    public int AsioBufferFrames => _asioRunner?.FramesPerBuffer ?? 0;

    /// <summary>Driver-reported input latency in frames, or 0.</summary>
    public int AsioInputLatencyFrames => _asioRunner?.InputLatencyFrames ?? 0;

    /// <summary>Driver-reported output latency in frames, or 0.</summary>
    public int AsioOutputLatencyFrames => _asioRunner?.OutputLatencyFrames ?? 0;

    /// <summary>Ring target floor for a backend whose callback consumes more than one
    /// engine block (ASIO). The graph renderer keeps at least this much audio
    /// queued so a 64/128/256-frame callback cannot short-read.</summary>
    internal int MinimumEngineTargetFrames { get; set; }

    /// <summary>Requests a graph recompile (set by the compiled graph).</summary>
    internal Action? EngineInvalidate { get; set; }

    /// <summary>
    /// Block size that routing start chose for this ASIO driver. If the driver
    /// grants a different size, <see cref="StartAsio"/> re-aligns and recompiles
    /// instead of leaving a two-block ring.
    /// </summary>
    public int AsioAlignedBlockFrames { get; set; }

    /// <summary>File sample rate used by this recorder; defaults to 48 kHz and accepts 44.1, 48 or 96 kHz.</summary>
    public int RecorderSampleRate => _recorderSampleRate;

    public void SetRecorderSampleRate(int sampleRate)
    {
        if (IsRecording)
        {
            throw new InvalidOperationException("Stop recording before changing the sample rate.");
        }

        _recorderSampleRate = sampleRate is 44100 or 48000 or 96000 ? sampleRate : 48000;
    }

    public bool IsNativePassthrough => _nativeSource != null;
    public SourceNode? NativeSource => _nativeSource;

    /// <summary>True when the WASAPI callback pulls the graph directly (no pump buffer).</summary>
    public bool IsDirectGraphOutput => _directProvider != null;

    /// <summary>Set by the renderer when a shared native plugin is on the path.</summary>
    internal bool HasNativePlugin { get; set; }

    /// <summary>Wakes the graph renderer when this pump needs another block.</summary>
    private volatile Action? _engineWake;
    private volatile Action<float[], int>? _mixObserver;
    /// <summary>Optional observer for the post-processing mix. Arguments are the interleaved samples and channel count.</summary>
    public Action<float[], int>? MixObserver
    {
        get => _mixObserver;
        set => _mixObserver = value;
    }
    internal Action? EngineWake
    {
        get => _engineWake;
        set => _engineWake = value;
    }

    private const int EngineRingSeconds = 2;
    private const int MaxEngineLatencyMs = 80;
    private const int TrimEngineLatencyMs = 30;
    private const int StartupUnderrunGraceMs = 100;
    private readonly FloatRingBuffer _engineBuffer = new(AudioEngineConfig.SampleRate * 2 * EngineRingSeconds, 2);
    private int _engineTrimFade;
    private int _engineFadeIn;
    private long _engineSubmittedFrames;
    private float _engineLastLeft;
    private float _engineLastRight;
    private readonly OutputDriftResampler _outputResampler = new();
    private readonly OutputDriftResampler _nativeDriftResampler = new();
    private readonly ModeCrossfade _nativeModeCrossfade = new();
    private float _nativeLastRawLeft;
    private float _nativeLastRawRight;
    private bool _nativeDriftActive;
    private bool _outputClockResampler;

    internal int ElasticTargetFrames { get; set; }
    internal int ElasticVersion { get; set; } = -1;
    internal long ElasticUnderrunMark { get; set; }
    internal long ElasticShortReadMark { get; set; }
    internal long ElasticLastAdjust { get; set; }

    /// <summary>
    /// Effective graph target after measured render headroom. It is kept
    /// separately from the elastic target because the adaptive floor applies
    /// even when the elastic ring is disabled.
    /// </summary>
    internal int AdaptiveTargetFrames { get; set; }

    private int _elasticGrowths;

    /// <summary>Current elastic render cushion, in ms (diagnostics).</summary>
    public double ElasticCushionMs =>
        ElasticTargetFrames > 0 ? ElasticTargetFrames * 1000.0 / AudioEngineConfig.SampleRate : 0;

    /// <summary>Effective engine target including render headroom, in ms.</summary>
    public double AdaptiveCushionMs =>
        AdaptiveTargetFrames > 0 ? AdaptiveTargetFrames * 1000.0 / AudioEngineConfig.SampleRate : 0;

    /// <summary>How many times the elastic queue grew since the last start.</summary>
    public int ElasticGrowths => Volatile.Read(ref _elasticGrowths);

    internal void NoteElasticGrowth() => Interlocked.Increment(ref _elasticGrowths);

    internal void ResetElasticStats() => Volatile.Write(ref _elasticGrowths, 0);

    /// <summary>Audio queued by the graph renderer for this output, in frames.</summary>
    internal double EngineBufferedFrames => _engineBuffer.AvailableToRead / 2.0;

    /// <summary>Frames the graph renderer has accepted for this output (diagnostics).</summary>
    public long EngineSubmittedFrames => Interlocked.Read(ref _engineSubmittedFrames);

    internal double EngineBufferedMs => EngineBufferedFrames * 1000.0 / AudioEngineConfig.SampleRate;
    public double EngineQueuePercent =>
        _engineBuffer.AvailableToRead / (AudioEngineConfig.SampleRate * 2.0 * EngineRingSeconds) * 100.0;

    private float _engineLastSubmittedLeft;
    private float _engineLastSubmittedRight;

    /// <summary>
    /// Queues one rendered block. The first block of a rebuilt graph fades in
    /// from the last sample the previous graph submitted, so a route change
    /// cannot step the waveform at the boundary.
    /// </summary>
    internal void SubmitEngineBlock(Span<float> block, bool fadeFromPrevious = false)
    {
        if (fadeFromPrevious && block.Length >= 2)
        {
            int frames = block.Length / 2;
            int fade = Math.Min(frames, AudioEngineConfig.CrossfadeFrames);
            if (fade > 0)
            {
                float left = _engineLastSubmittedLeft;
                float right = _engineLastSubmittedRight;
                float span = Math.Max(1, fade - 1);
                for (int frame = 0; frame < fade; frame++)
                {
                    float t = frame / span;
                    int index = frame * 2;
                    block[index] = left + ((block[index] - left) * t);
                    block[index + 1] = right + ((block[index + 1] - right) * t);
                }
            }
        }

        int written = _engineBuffer.Write(block);
        if (written >= 2)
        {
            Interlocked.Add(ref _engineSubmittedFrames, written / 2);
            _engineLastSubmittedLeft = block[written - 2];
            _engineLastSubmittedRight = block[written - 1];
        }
    }

    public void SetOutputClockResampler(bool enabled)
    {
        if (_outputClockResampler == enabled)
        {
            return;
        }

        _outputClockResampler = enabled;
        _outputResampler.RequestReset();
    }

    internal void ClearEngineAudio()
    {
        _engineBuffer.Clear();
        _engineTrimFade = 0;
        _engineFadeIn = 0;
        _engineLastLeft = 0f;
        _engineLastRight = 0f;
        _engineLastSubmittedLeft = 0f;
        _engineLastSubmittedRight = 0f;
    }

    internal bool ApplyClipGuard(float[] mix, int frames)
    {
        if (BypassClipGuardForTest)
        {
            ClipGuardActive = false;
            return false;
        }

        int lookahead = Math.Clamp(ClipGuardLookaheadFrames, 1, 64);
        if (_clipGuard.LookaheadFrames != lookahead)
        {
            _clipGuard.SetLookahead(lookahead);
        }

        _clipGuard.Process(mix, frames);
        ClipGuardActive = _clipGuard.Engaged;
        return ClipGuardActive;
    }

    /// <summary>Reads one rendered block from the graph ring for offline rendering.</summary>
    public int ReadOfflineBlock(float[] destination) => _engineBuffer.Read(destination);

    internal float DrainEngineLevelForTest(int frames)
    {
        var buffer = new float[Math.Max(1, frames) * 2];
        int read = _engineBuffer.Read(buffer);
        double sum = 0;
        for (int i = 0; i < read; i++)
        {
            sum += Math.Abs(buffer[i]);
        }

        return read == 0 ? 0f : (float)(sum / read);
    }

    internal void SetCompiledState(double chainLatencyMs, bool hasNativePlugin)
    {
        _chainLatencyMs = chainLatencyMs;
        HasNativePlugin = hasNativePlugin;
    }

    internal void SetMixResult(float left, float right, float leftDb, float rightDb, bool clipping)
    {
        _meterLevelLeft = left;
        _meterLevelRight = right;
        _meterLevel = Math.Max(left, right);
        _meterDbLeft = leftDb;
        _meterDbRight = rightDb;
        Clipping = clipping;
    }

    /// <summary>False for recorders restored from a preset.</summary>
    public bool AutoStart { get; set; } = true;
    public bool SaveToSamples { get; set; }

    public string RecordingPath => _recordingPath ?? string.Empty;
    public bool HasRecordingPath => !string.IsNullOrWhiteSpace(_recordingPath);
    public AudioFileFormat RecordingFormat => _recordingFormat;
    public bool IsRecording => _recorder != null;
    public double RecordedSeconds => _recorder?.Duration ?? _lastRecordedSeconds;
    public long RecordedDroppedFrames => _recorder?.DroppedFrames ?? 0;
    public string? RecordingError => _recorder?.LastError ?? _lastRecordingError;

    /// <summary>Global output gain applied on top of per-node volume.</summary>
    public static volatile float MasterGain = 1.0f;

    /// <summary>Global mute; when true every output renders silence.</summary>
    public static volatile bool MasterMuted = false;

    public float MeterLevel => _meterLevel;
    public float MeterLevelLeft => _meterLevelLeft;
    public float MeterLevelRight => _meterLevelRight;
    public float MeterDbLeft => _meterDbLeft;
    public float MeterDbRight => _meterDbRight;
    public bool IsRunning => _running;

    /// <summary>True when the most recent mix block exceeded full scale and was clipped.</summary>
    public volatile bool Clipping;

    /// <summary>Raised when the render endpoint fails or is removed (device unplugged).</summary>
    public event Action<OutputNode, string>? Faulted;

    internal void NotifyStalled(string reason)
    {
        if (!_running)
        {
            return;
        }

        if (IsAsioOutput)
        {
            // The driver stopped calling the buffer callback. Mark the node
            // stopped and release the driver off this thread; calling Stop from
            // the watchdog could block on a wedged native callback.
            _running = false;
            ThreadPool.QueueUserWorkItem(_ => ReleaseAsio());
        }

        Faulted?.Invoke(this, reason);
    }

    private volatile bool _stopRequested;

    /// <summary>Approximate endpoint latency, in ms.</summary>
    public double EstimatedLatencyMs
    {
        get
        {
            double queued = _buffer?.BufferedDuration.TotalMilliseconds ?? 0;
            double guard = 0;
            if (ClipGuardEnabled && !BypassClipGuardForTest)
            {
                guard = _nativeSource != null
                    ? _nativeClipGuard.LatencySamples * 1000.0 / Math.Max(1, _nativeSampleRate)
                    : _clipGuard.LatencySamples * 1000.0 / SampleRate;
            }
            return _outputLatencyMs + queued + _chainLatencyMs + guard +
                   (UseGraphEngine ? EngineBufferedMs : 0);
        }
    }

    /// <summary>Latency added by effect chains and alignment, in ms.</summary>
    public double ChainLatencyMs => _chainLatencyMs;
    public double EndpointLatencyMs => _outputLatencyMs;
    public double EngineQueueMs => EngineBufferedMs;

    /// <summary>Current render cushion target, in ms (diagnostics/tests).</summary>
    public double TargetCushionMs => RenderTargetBufferMs;

    /// <summary>Effective pump buffer period count (diagnostics).</summary>
    public int PumpBufferPeriodsEffective =>
        PumpBufferPeriodsOverride > 0
            ? PumpBufferPeriodsOverride
            : AudioEngineConfig.OutputBufferPeriods;

    /// <summary>Frames the endpoint requested on the last pump-buffer read.</summary>
    public int PumpRequestedReadFrames => _buffer?.RequestedReadFrames ?? 0;

    private double _outputLatencyMs;
    private double _chainLatencyMs;

    /// <summary>True when the endpoint is actually running in IAudioClient3 low-latency mode.</summary>
    public bool LowLatencyActive => _lowLatency;

    /// <summary>True when the active stream was opened in exclusive mode.</summary>
    public bool IsExclusiveActive => _exclusiveStream;

    /// <summary>
    /// The rate the endpoint prefers before the stream is opened. ASIO reports
    /// the driver's current rate; WASAPI reports the shared mix rate. Returns
    /// zero when the output has no fixed device rate.
    /// </summary>
    public int PreferredSampleRate
    {
        get
        {
            if (IsFileRecorder || IsNetworkOutput)
            {
                return 0;
            }

            if (IsAsioOutput)
            {
                return AsioCatalog.Find(AsioIds.NameFromId(DeviceId))?.SampleRate ?? 48000;
            }

            try
            {
                if (_device == null) return 0;
                using var client = _device.CreateAudioClient();
                return client.MixFormat.SampleRate;
            }
            catch
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// True when this output can consume the graph mix at the requested rate
    /// without silent Windows resampling. ASIO and exclusive endpoints must
    /// match; shared endpoints can resample but are treated as a last resort.
    /// </summary>
    public bool CanAcceptGraphRate(int sampleRate)
    {
        if (IsFileRecorder)
        {
            return true;
        }

        if (IsNetworkOutput)
        {
            return sampleRate == NetworkPcm.SampleRate;
        }

        int preferred = PreferredSampleRate;
        return preferred <= 0 || preferred == sampleRate;
    }

    /// <summary>The endpoint mix rate reported by WASAPI, or zero when unavailable.</summary>
    public int EndpointMixSampleRate
    {
        get
        {
            var wasapi = _wasapiOut;
            if (wasapi != null)
            {
                try
                {
                    return wasapi.DeviceMixFormat.SampleRate;
                }
                catch
                {
                }
            }

            return 0;
        }
    }

    private volatile bool _lowLatency;
    private volatile bool _exclusiveStream;

    /// <summary>Routes (source + gain) feeding this output.</summary>
    public List<Route> Inputs { get; } = new();

    // Immutable snapshot the render thread iterates without allocating or locking.
    // Rebuilt only when routes change.
    private volatile Route[] _routeSnapshot = Array.Empty<Route>();

    /// <summary>Rebuilds the render-thread snapshot. Call after mutating <see cref="Inputs"/>.</summary>
    public void RefreshRoutes()
    {
        var routes = Inputs.ToArray();

        // Routes that are gone release their copy of the source audio.
        foreach (var old in _routeSnapshot)
        {
            if (!routes.Contains(old))
            {
                old.Dispose();
            }
        }

        _routeSnapshot = routes;

        // Take each route's copy of its source straight away, so a route hears
        // the source from the moment it is connected rather than from its
        // first render. The graph renderer reads each source once and fans it
        // out internally, so it does not need per-route copies. A native
        // passthrough output uses its own native subscription instead.
        if (!UseGraphEngine && _nativeSource == null)
        {
            for (int i = 0; i < routes.Length; i++)
            {
                _ = routes[i].Subscription;
            }
        }

        int maxFrames = 0;
        for (int i = 0; i < routes.Length; i++)
        {
            maxFrames = Math.Max(maxFrames, routes[i].InherentLatencyFrames + routes[i].CompensationFrames);
        }

        _chainLatencyMs = maxFrames * 1000.0 / AudioEngineConfig.SampleRate;
    }

    /// <summary>Optional in-memory sink for tests; when set, no WASAPI device is used.</summary>
    private Action<float[], int>? _testSink;
    private NetworkPcmSender? _networkSender;
    private string _networkHost = "127.0.0.1";
    private int _networkPort = NetworkPcm.DefaultPort;
    public bool IsNetworkOutput { get; private set; }
    public string NetworkHost => _networkHost;
    public int NetworkPort => _networkPort;
    public string? NetworkError => _networkSender?.LastError;

    public OutputNode(MMDevice device)
    {
        _device = device;
        DeviceId = device.ID;
        Title = device.FriendlyName;
    }

    /// <summary>Creates an output that renders through an ASIO driver.</summary>
    public static OutputNode CreateForAsio(string driverName, string title) =>
        new(AsioIds.For(driverName), title) { _asioDriverName = driverName };

    /// <summary>
    /// Replaces a stale endpoint wrapper after a device was removed and added
    /// again. Stops the current pump first; the caller starts the output when
    /// routing should resume.
    /// </summary>
    public bool RebindDevice(MMDevice device)
    {
        if (IsNetworkOutput || IsFileRecorder || IsAsioOutput || device == null)
        {
            return false;
        }

        bool wasRunning = IsRunning;
        bool needsStop = wasRunning || _wasapiOut != null || _pumpThread != null || _recorder != null;
        if (needsStop && !Stop())
        {
            return false;
        }

        MMDevice old = _device;
        string oldName = old?.FriendlyName ?? Title;
        _device = device;
        DeviceId = device.ID;
        if (string.IsNullOrWhiteSpace(Title) ||
            string.Equals(Title, oldName, StringComparison.Ordinal))
        {
            Title = device.FriendlyName;
        }

        try
        {
            old?.Dispose();
        }
        catch
        {
        }

        if (wasRunning)
        {
            Start();
        }

        return true;
    }

    /// <summary>
    /// Checks whether a source can bypass the graph and feed this
    /// endpoint at its native rate. Channel adaptation inside the driver is
    /// allowed, but sample-rate conversion is not.
    /// </summary>
    public static OutputNode CreateForTest(Action<float[], int> sink)
    {
        var node = new OutputNode();
        node.UseGraphEngine = false;
        node.BypassClipGuardForTest = true;
        node._testSink = sink;
        return node;
    }

    /// <summary>Creates an output that sends the mix to another Ruse instance.</summary>
    public static OutputNode CreateForNetwork(string host, int port)
    {
        var node = new OutputNode("network:" + Guid.NewGuid().ToString("N"), "Network output")
        {
            IsNetworkOutput = true,
            UseGraphEngine = false,
            PaceRealTime = true,
            _networkHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host,
            _networkPort = Math.Clamp(port, 1, 65535),
        };
        return node;
    }

    /// <summary>Changes the network destination while the sender is stopped.</summary>
    public void SetNetworkDestination(string host, int port)
    {
        bool wasRunning = IsRunning;
        Stop();
        _networkHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host;
        _networkPort = Math.Clamp(port, 1, 65535);
        if (wasRunning)
        {
            Start();
        }
    }

    /// <summary>Creates an output that records the mix to an audio file.</summary>
    public static OutputNode CreateForFile(string path, AudioFileFormat format)
    {
        var node = new OutputNode("file:" + Guid.NewGuid().ToString("N"), "File recorder");
        node.IsFileRecorder = true;
        node._recordingPath = path;
        node._recordingFormat = format;
        return node;
    }

    private OutputNode()
        : this("test", "Test sink")
    {
    }

    private OutputNode(string deviceId, string title)
    {
        _device = null!;
        DeviceId = deviceId;
        Title = title;
    }

    /// <summary>Changes the destination while the recorder is stopped.</summary>
    public void SetRecordingDestination(string path, AudioFileFormat format)
    {
        if (IsRecording)
        {
            throw new InvalidOperationException("Stop recording before changing the destination.");
        }

        _recordingPath = path;
        _recordingFormat = format;
        _lastRecordedSeconds = 0;
        _lastRecordingError = null;
        Title = System.IO.Path.GetFileName(path);
    }

    public long BytesWritten { get; private set; }

    /// <summary>Native frames dropped to keep a lagging endpoint close to live.</summary>
    public long NativeSkippedFrames { get; private set; }

    /// <summary>Filtered clock error measured for this device, in ppm.</summary>
    public double ClockPpm => _outputPpm;
    public bool ClockPpmReady => _outputPpmReady;

    /// <summary>How much audio is queued in the render buffer right now, in ms.</summary>
    public double BufferedMs => _buffer?.BufferedDuration.TotalMilliseconds ?? 0;

    /// <summary>Silence the endpoint had to insert because the pump was late.</summary>
    public long EndpointStarvedFrames => _buffer == null
        ? 0
        : _buffer.StarvedBytes / Math.Max(1, _buffer.WaveFormat.BlockAlign);

    /// <summary>Endpoint callback reads that were short of audio.</summary>
    public long EndpointStarvedReads => _buffer?.StarvedReads ?? 0;

    /// <summary>Frames dropped because the endpoint ring was full.</summary>
    public long EndpointDroppedFrames => _buffer == null
        ? 0
        : _buffer.DroppedBytes / Math.Max(1, _buffer.WaveFormat.BlockAlign);

    /// <summary>Playback state of the underlying endpoint ("Playing", "Stopped", …).</summary>
    public string PlaybackState => _recorder != null
        ? "Recording"
        : IsAsioOutput
            ? (_asioRunner?.IsStarted == true ? "Playing" : "Stopped")
            : _wasapiOut?.PlaybackState.ToString() ?? "none";

    /// <summary>Rate the endpoint renders at.</summary>
    public int EndpointSampleRate => _outputSampleRate > 0 ? _outputSampleRate : AudioEngineConfig.SampleRate;

    /// <summary>True when the graph output is being resampled for the endpoint.</summary>
    public bool IsEndpointResampling =>
        !IsNativePassthrough && !IsFileRecorder && _endpointResampling;

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        // A handle that was just replaced can raise its stop event after the
        // new player has started; ignore anything that is not the live player.
        if (_stopRequested || !ReferenceEquals(sender, _wasapiOut))
        {
            return;
        }

        _running = false;
        string reason = e.Exception?.Message ?? "render endpoint stopped";
        Ruse.App.Diagnostics.AppLog.Warning(
            $"Output '{Title}' stopped: {reason} | state={_wasapiOut?.PlaybackState} " +
            $"format={_wasapiOut?.OutputWaveFormat?.SampleRate} Hz/" +
            $"{_wasapiOut?.OutputWaveFormat?.Channels} ch | " +
            $"native={IsNativePassthrough} source={_nativeSampleRate} Hz/" +
            $"{_nativeChannels} ch buffer={_buffer?.WaveFormat.SampleRate} Hz/" +
            $"{_buffer?.WaveFormat.Channels} ch");
        Faulted?.Invoke(this, reason);
    }
}
