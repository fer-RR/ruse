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
public sealed class SourceNode : IDisposable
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
    private double _fileDurationSeconds;
    private long _driftFrames;
    private long _driftLastTicks;
    private long _driftLastPacketTicks;
    private double _driftPpm;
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
        (_capture is not NetworkPcmCapture network || network.IsRunning);

    /// <summary>Raised when the capture stream stops by itself (device lost, error).</summary>
    public event Action<SourceNode, string>? Faulted;

    private volatile bool _faulted;
    private volatile bool _stopRequested;
    private float _timelineGateSmoothed = 1f;

    public volatile float Gain = 1.0f;
    public volatile float TimelineGate = 1f;
    public volatile string? GroupKey;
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

    /// <summary>True when a device capture is actually using IAudioClient3 low-latency mode.</summary>
    public bool CaptureLowLatencyActive => _capture is DeviceCapture capture && capture.LowLatencyActive;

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

    /// <summary>Software generators need a small lead so their wall-clock pump cannot starve the mixer.</summary>
    public double PrebufferMs => Kind is SourceKind.Tone or SourceKind.Synth or SourceKind.File or SourceKind.Tts ? 30.0 : 0.0;

    public double CaptureLatencyMs => Kind switch
    {
        SourceKind.Device => (_capture as DeviceCapture)?.LatencyMilliseconds ?? 10.0,
        SourceKind.Application or SourceKind.SystemLoopback => 10.0,
        SourceKind.Network => NetworkPcm.DefaultBufferMs,
        SourceKind.Tone or SourceKind.Synth or SourceKind.File or SourceKind.Tts => PrebufferMs,
        _ => 0.0,
    };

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

    /// <summary>One consumer's private copy of this source.</summary>
    public sealed class Subscription : IDisposable
    {
        /// <summary>How much audio may pile up before the stale head is dropped.</summary>
        private const double StaleLimitMs = 150;

        /// <summary>How much audio is kept when the stale head is dropped.</summary>
        private const double KeepMs = 50;

        private const int FadeFrames = 240;
        // One second of stereo audio is over six times the 150 ms stale limit
        // and keeps each consumer's buffer off the large-object heap.
        private readonly FloatRingBuffer _buffer = new(192_000, 2);
        private int _fadeRemaining;
        private bool _primed;
        private float _lastLeft;
        private float _lastRight;
        private SourceNode? _owner;

        internal Subscription(SourceNode owner) => _owner = owner;

        /// <summary>Frames dropped because the consumer fell behind (diagnostics).</summary>
        public long SkippedFrames { get; private set; }

        /// <summary>How much audio is waiting, in ms.</summary>
        public double BufferedMs => _buffer.AvailableToRead / 2.0 * 1000.0 / FormatConverter.TargetSampleRate;

        internal void Reset()
        {
            _buffer.Clear();
            _fadeRemaining = 0;
            _primed = false;
            _lastLeft = 0;
            _lastRight = 0;
        }

        internal void Write(ReadOnlySpan<float> samples) => _buffer.Write(samples);

        /// <summary>Reads the next block of audio for this consumer.</summary>
        public int Read(Span<float> destination)
        {
            // If the consumer fell behind (a stall, a starved render thread),
            // the queue holds audio that is now in the past. Playing it would
            // add that delay for good, so the stale head is dropped and the
            // live edge is played instead.
            if (!_primed)
            {
                int prefillFrames = (int)((_owner?.PrebufferMs ?? 0) * FormatConverter.TargetSampleRate / 1000.0);
                if (prefillFrames > 0)
                {
                    if (_buffer.AvailableToRead < prefillFrames * 2)
                    {
                        return 0;
                    }

                    _fadeRemaining = FadeFrames;
                }

                _primed = true;
            }

            int maxFrames = (int)(StaleLimitMs * FormatConverter.TargetSampleRate / 1000.0);
            int keepFrames = (int)(KeepMs * FormatConverter.TargetSampleRate / 1000.0);
            int available = _buffer.AvailableToRead / 2;
            bool skipped = false;
            if (available > maxFrames)
            {
                SkippedFrames += _buffer.Skip((available - keepFrames) * 2) / 2;
                skipped = true;
            }

            int read = _buffer.Read(destination);
            if (read <= 0)
            {
                return read;
            }

            if (skipped)
            {
                _fadeRemaining = FadeFrames;
            }

            if (_fadeRemaining > 0)
            {
                int frames = read / 2;
                int fade = Math.Min(frames, _fadeRemaining);
                for (int f = 0; f < fade; f++)
                {
                    float t = 1f - (_fadeRemaining - f) / (float)FadeFrames;
                    int i = f * 2;
                    destination[i] = _lastLeft + (destination[i] - _lastLeft) * t;
                    destination[i + 1] = _lastRight + (destination[i + 1] - _lastRight) * t;
                }

                _fadeRemaining -= fade;
            }

            if (read >= 2)
            {
                _lastLeft = destination[read - 2];
                _lastRight = destination[read - 1];
            }

            return read;
        }

        public void Dispose()
        {
            SourceNode? owner = _owner;
            _owner = null;
            owner?.RemoveSubscription(this);
        }
    }

    /// <summary>Raw native-rate copy used by a native passthrough output.</summary>
    public sealed class NativeSubscription : IDisposable
    {
        private readonly FloatRingBuffer _buffer;
        private SourceNode? _owner;
        private bool _invalidated;

        internal NativeSubscription(SourceNode owner, int sampleRate, int channels)
        {
            _owner = owner;
            SampleRate = sampleRate;
            Channels = channels;
            _buffer = new FloatRingBuffer(
                Math.Max(96_000, sampleRate * channels * 2), channels);
        }

        public int SampleRate { get; }
        public int Channels { get; }
        public bool Invalidated => _invalidated;
        public double BufferedMs => _buffer.AvailableToRead / (double)Math.Max(1, Channels) * 1000.0 / SampleRate;
        internal FloatRingBuffer Buffer => _buffer;

        internal void Write(ReadOnlySpan<float> samples) => _buffer.Write(samples);

        /// <summary>Drops stale native frames when the endpoint clock lags the source.</summary>
        public int Skip(int frames) =>
            _buffer.Skip(Math.Max(0, frames) * Channels) / Math.Max(1, Channels);

        public int Read(Span<float> destination) => _buffer.Read(destination);

        internal void Invalidate()
        {
            _invalidated = true;
            _buffer.Clear();
        }

        public void Dispose()
        {
            SourceNode? owner = _owner;
            _owner = null;
            owner?.RemoveNativeSubscription(this);
        }
    }

    /// <summary>Creates a private copy of this source for one consumer.</summary>
    public Subscription Subscribe()
    {
        var subscription = new Subscription(this);
        lock (_subscriptionLock)
        {
            _subscriptions.Add(subscription);
            _subscriptionSnapshot = _subscriptions.ToArray();
        }

        return subscription;
    }

    private void RemoveSubscription(Subscription subscription)
    {
        lock (_subscriptionLock)
        {
            _subscriptions.Remove(subscription);
            _subscriptionSnapshot = _subscriptions.ToArray();
        }
    }

    /// <summary>
    /// Creates a raw, native-rate copy of this source for a passthrough output.
    /// Returns null until the capture format is known and is mono or stereo.
    /// </summary>
    public NativeSubscription? SubscribeNative()
    {
        int rate = _sourceSampleRate;
        int channels = _sourceChannels;
        if (rate <= 0 || channels is < 1 or > 2)
        {
            return null;
        }

        var subscription = new NativeSubscription(this, rate, channels);
        lock (_nativeSubscriptionLock)
        {
            _nativeSubscriptions.Add(subscription);
            _nativeSnapshot = _nativeSubscriptions.ToArray();
        }

        return subscription;
    }

    private void RemoveNativeSubscription(NativeSubscription subscription)
    {
        lock (_nativeSubscriptionLock)
        {
            _nativeSubscriptions.Remove(subscription);
            _nativeSnapshot = _nativeSubscriptions.ToArray();
        }
    }

    private void PublishNative(ReadOnlySpan<float> samples)
    {
        var subscriptions = Volatile.Read(ref _nativeSnapshot);
        for (int i = 0; i < subscriptions.Length; i++)
        {
            subscriptions[i].Write(samples);
        }
    }

    private void InvalidateNativeSubscriptions()
    {
        NativeSubscription[] subscriptions;
        lock (_nativeSubscriptionLock)
        {
            subscriptions = _nativeSubscriptions.ToArray();
            _nativeSubscriptions.Clear();
            _nativeSnapshot = Array.Empty<NativeSubscription>();
        }

        for (int i = 0; i < subscriptions.Length; i++)
        {
            subscriptions[i].Invalidate();
        }
    }

    /// <summary>Hands a block of converted audio to every consumer.</summary>
    private void Publish(ReadOnlySpan<float> samples)
    {
        var subscriptions = Volatile.Read(ref _subscriptionSnapshot);
        for (int i = 0; i < subscriptions.Length; i++)
        {
            subscriptions[i].Write(samples);
        }
    }

    public void Start()
    {
        if (Kind == SourceKind.Application && !SupportsApplicationCapture)
        {
            _faulted = true;
            return;
        }

        if (_capture is AudioFileCapture ended && !ended.IsRunning)
        {
            ended.Dispose();
            _capture = null;
        }

        // A capture stream that stopped by itself keeps its old object here so
        // the UI can still show the fault. Tear it down on retry; otherwise
        // Start() would return forever after a device unplug or driver reset.
        if (_capture != null && _faulted)
        {
            bool wasTtsStreaming = _ttsStreaming;
            try
            {
                Stop();
            }
            finally
            {
                // A dead endpoint can throw while disposing. Retry must still
                // be able to create a fresh capture.
                if (_capture != null)
                {
                    UnwireStopEvents(_capture);
                    _capture = null;
                }

                _ttsStreaming = wasTtsStreaming;
            }
        }

        if (_capture != null)
        {
            return;
        }

        if (Kind is SourceKind.File or SourceKind.Tts && !HasFile && !_ttsStreaming)
        {
            return;
        }

        _faulted = false;
        _stopRequested = false;
        _driftFrames = 0;
        _driftLastTicks = 0;
        _driftLastPacketTicks = 0;

        var subscriptions = Volatile.Read(ref _subscriptionSnapshot);
        for (int i = 0; i < subscriptions.Length; i++)
        {
            subscriptions[i].Reset();
        }

        switch (Kind)
        {
            case SourceKind.Application:
                StartApplicationCapture();
                break;
            case SourceKind.Device:
                StartDeviceCapture();
                break;
            case SourceKind.SystemLoopback:
                StartSystemLoopback();
                break;
            case SourceKind.File:
                StartFileCapture();
                break;
            case SourceKind.Tts:
                if (_ttsStreaming) StartTtsStreamCapture();
                else StartTtsCapture();
                break;
            case SourceKind.Tone:
                if (IsMetronome) StartMetronomeCapture();
                else StartToneCapture();
                break;
            case SourceKind.Synth:
                StartSynthCapture();
                break;
            case SourceKind.Network:
                StartNetworkCapture();
                break;
            case SourceKind.Timeline:
                _timelineRunning = true;
                _sourceChannels = 2;
                _sourceSampleRate = AudioEngineConfig.SampleRate;
                break;
        }
    }

    private void WireStopEvents(object capture)
    {
        switch (capture)
        {
            case ProcessLoopbackCapture plc:
                plc.RecordingStopped += OnCaptureStopped;
                break;
            case DeviceCapture dc:
                dc.RecordingStopped += OnCaptureStopped;
                break;
            case WasapiRecorder wlc:
                wlc.RecordingStopped += OnCaptureStopped;
                break;
        }
    }

    private void UnwireStopEvents(object capture)
    {
        switch (capture)
        {
            case ProcessLoopbackCapture plc:
                plc.RecordingStopped -= OnCaptureStopped;
                break;
            case DeviceCapture dc:
                dc.RecordingStopped -= OnCaptureStopped;
                break;
            case WasapiRecorder wlc:
                wlc.RecordingStopped -= OnCaptureStopped;
                break;
        }
    }


    private void OnCaptureStopped(object? sender, NAudio.Wave.StoppedEventArgs e)
    {
        if (_stopRequested)
        {
            return;
        }

        _faulted = true;
        string reason = e.Exception?.Message ?? "capture stream stopped";
        Faulted?.Invoke(this, reason);
    }

    private void StartApplicationCapture()
    {
        if (!ProcessLoopbackCapture.IsSupported)
        {
            throw new PlatformNotSupportedException("Per-application capture requires Windows 11 or Windows Server 2022.");
        }

        var capture = new ProcessLoopbackCapture(ProcessId!.Value);

        // The endpoint format is only known once the capture thread has
        // initialized; 48 kHz 32-bit PCM is the provisional assumption and is
        // corrected on the first packet. It has to be in place before the
        // capture starts, otherwise the first packet is decoded with a stale
        // converter. 32-bit avoids the 16-bit dither floor on silent apps.
        SetSourceFormat(2, FormatConverter.TargetSampleRate, isFloat: false, bitsPerSample: 32);

        capture.DataAvailable += OnDataAvailable;
        WireStopEvents(capture);
        _capture = capture;
        try
        {
            capture.Start();
        }
        catch
        {
            _capture = null;
            capture.DataAvailable -= OnDataAvailable;
            UnwireStopEvents(capture);
            capture.Dispose();
            throw;
        }
    }

    private void StartDeviceCapture()
    {
        var capture = new DeviceCapture(DeviceId!);
        SetSourceFormat(capture.WaveFormat.Channels, capture.WaveFormat.SampleRate,
            isFloat: IsFloatFormat(capture.WaveFormat),
            bitsPerSample: capture.WaveFormat.BitsPerSample);
        capture.DataAvailable += OnDataAvailable;
        WireStopEvents(capture);
        _capture = capture;
        try
        {
            capture.Start();
        }
        catch
        {
            _capture = null;
            capture.DataAvailable -= OnDataAvailable;
            UnwireStopEvents(capture);
            capture.Dispose();
            throw;
        }
    }

    private void StartTtsCapture()
    {
        if (!TrustedPath.IsLocalFile(FilePath) || !File.Exists(FilePath))
        {
            throw new FileNotFoundException("The generated speech file is missing.", FilePath);
        }
        var capture = new TtsAudioCapture(FilePath);
        SetSourceFormat(capture.WaveFormat.Channels, capture.WaveFormat.SampleRate, bitsPerSample: 32);
        capture.DataAvailable += OnDataAvailable;
        _capture = capture;
        try
        {
            capture.Start();
        }
        catch
        {
            _capture = null;
            capture.DataAvailable -= OnDataAvailable;
            capture.Dispose();
            throw;
        }
    }
    
    private void StartTtsStreamCapture()
    {
        var capture = new TtsStreamCapture();
        SetSourceFormat(capture.WaveFormat.Channels, capture.WaveFormat.SampleRate, bitsPerSample: 32);
        capture.DataAvailable += OnDataAvailable;
        _capture = capture;
        try
        {
            capture.Start();
        }
        catch
        {
            _capture = null;
            capture.DataAvailable -= OnDataAvailable;
            capture.Dispose();
            throw;
        }
    }

    private void StartNetworkCapture()
    {
        var capture = new NetworkPcmCapture(NetworkPort, NetworkPcm.DefaultBufferMs);
        SetSourceFormat(NetworkPcm.Channels, NetworkPcm.SampleRate, bitsPerSample: 32);
        capture.DataAvailable += OnDataAvailable;
        _capture = capture;
        try
        {
            capture.Start();
        }
        catch
        {
            _capture = null;
            capture.DataAvailable -= OnDataAvailable;
            capture.Dispose();
            throw;
        }
    }
    
    private void StartMetronomeCapture()
    {
        var capture = new MetronomeCapture(_metronomeBpm, _metronomeBeatsPerBar);
        SetSourceFormat(FormatConverter.TargetChannels, FormatConverter.TargetSampleRate);
        capture.DataAvailable += OnDataAvailable;
        _capture = capture;
        try
        {
            capture.Start();
        }
        catch
        {
            _capture = null;
            capture.DataAvailable -= OnDataAvailable;
            capture.Dispose();
            throw;
        }
    }

    private void StartToneCapture()
    {
        var capture = new ToneGeneratorCapture(ToneFrequency, ToneWave, ToneLevelDb);
        SetSourceFormat(FormatConverter.TargetChannels, FormatConverter.TargetSampleRate);
        capture.DataAvailable += OnDataAvailable;
        _capture = capture;
        try
        {
            capture.Start();
        }
        catch
        {
            _capture = null;
            capture.DataAvailable -= OnDataAvailable;
            capture.Dispose();
            throw;
        }
    }

    private void StartSynthCapture()
    {
        var capture = new SynthGeneratorCapture(Synth);
        SetSourceFormat(FormatConverter.TargetChannels, FormatConverter.TargetSampleRate);
        capture.DataAvailable += OnDataAvailable;
        _capture = capture;
        try
        {
            capture.Start();
        }
        catch
        {
            _capture = null;
            capture.DataAvailable -= OnDataAvailable;
            capture.Dispose();
            throw;
        }
    }

    private void StartFileCapture()
    {
        if (!TrustedPath.IsLocalFile(FilePath) || !File.Exists(FilePath))
        {
            throw new FileNotFoundException("Choose an audio file for this player.", FilePath);
        }

        var capture = new AudioFileCapture(FilePath, FileLoop, FileSpeed)
        {
            PitchSemitones = FilePitchSemitones,
            TapeMode = FileTapeMode,
        };
        _fileDurationSeconds = capture.DurationSeconds;
        SetSourceFormat(capture.WaveFormat.Channels, capture.WaveFormat.SampleRate,
            bitsPerSample: capture.WaveFormat.BitsPerSample);
        capture.DataAvailable += OnDataAvailable;
        _capture = capture;
        try
        {
            capture.Start();
        }
        catch
        {
            _capture = null;
            capture.DataAvailable -= OnDataAvailable;
            capture.Dispose();
            throw;
        }
    }

    private void StartSystemLoopback()
    {
        using var enumerator = new MMDeviceEnumerator();
        Exception? failure = null;

        // Loopback cannot use IAudioClient3 low-latency mode. Try a 10 ms
        // internal buffer first and fall back to the safer 20 ms if the
        // endpoint or driver rejects it. Use a fresh endpoint for each try
        // because a failed recorder may have invalidated the device wrapper.
        foreach (int bufferMs in new[] { 10, 20 })
        {
            MMDevice? device = null;
            WasapiRecorder? capture = null;
            try
            {
                device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                capture = new WasapiRecorderBuilder()
                    .WithDevice(device)
                    .WithSharedMode()
                    .WithEventSync()
                    .WithBufferLength(bufferMs)
                    .WithLoopbackCapture()
                    .WithMmcssThreadPriority("Pro Audio")
                    .Build();

                _loopbackBuffer = new byte[Math.Max(16384, capture.WaveFormat.AverageBytesPerSecond / 5)];
                SetSourceFormat(capture.WaveFormat.Channels, capture.WaveFormat.SampleRate,
                    isFloat: IsFloatFormat(capture.WaveFormat),
                    bitsPerSample: capture.WaveFormat.BitsPerSample);
                capture.DataAvailable += OnLoopbackData;
                WireStopEvents(capture);
                _capture = capture;
                _loopbackDevice = device;
                capture.StartRecording();
                return;
            }
            catch (Exception ex)
            {
                failure = ex;
                _capture = null;
                if (capture != null)
                {
                    capture.DataAvailable -= OnLoopbackData;
                    UnwireStopEvents(capture);
                    capture.Dispose();
                }

                if (ReferenceEquals(_loopbackDevice, device))
                {
                    _loopbackDevice = null;
                }

                device?.Dispose();
            }
        }

        throw new InvalidOperationException("Loopback capture could not start.", failure);
    }


    // WasapiRecorder delivers a span; bridge it to the reusable packet shape the
    // rest of the pipeline uses, with a reusable buffer to avoid per-packet allocs.
    private byte[] _loopbackBuffer = new byte[16384];
    private MMDevice? _loopbackDevice;
    private readonly AudioPacketEventArgs _loopbackArgs = new();

    private void OnLoopbackData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        if (buffer.Length == 0)
        {
            return;
        }

        if (_loopbackBuffer.Length < buffer.Length)
        {
            _loopbackBuffer = new byte[Math.Max(buffer.Length, _loopbackBuffer.Length * 2)];
        }

        if ((flags & AudioClientBufferFlags.Silent) != 0)
        {
            Array.Clear(_loopbackBuffer, 0, buffer.Length);
        }
        else
        {
            buffer.CopyTo(_loopbackBuffer);
        }

        _loopbackArgs.Set(_loopbackBuffer, buffer.Length);
        OnDataAvailable(this, _loopbackArgs);
    }

    internal static bool IsFloatFormat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat ||
        (format is WaveFormatExtensible extensible &&
         extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);

    private void SetSourceFormat(int channels, int sampleRate, bool isFloat = true, int bitsPerSample = 0)
    {
        bool formatChanged = channels != _sourceChannels || sampleRate != _sourceSampleRate;
        _sourceChannels = channels;
        _sourceSampleRate = sampleRate;
        _sourceIsFloat = isFloat;
        _sourceBitsPerSample = bitsPerSample > 0 ? bitsPerSample : isFloat ? 32 : 16;
        // Reuse the converter when only the sample interpretation changes.
        // Process loopback often reports the same 48 kHz stereo format on its
        // first packet, and rebuilding the resampler there allocates on the
        // capture callback.
        if (_converter == null || formatChanged)
        {
            _converter = new FormatConverter(channels, sampleRate);
            _converter.PrepareResampler();
        }
        _driftFrames = 0;
        // Start the drift window on the first delivered packet, not now: the
        // time between format setup and capture startup would otherwise be
        // counted as missing audio and read as a large false clock error.
        _driftLastTicks = 0;
        _driftLastPacketTicks = 0;
        _driftPpm = 0;
        if (formatChanged)
        {
            InvalidateNativeSubscriptions();
        }
    }

    public static bool MeasureAllocations { get; set; }

    private void OnDataAvailable(object? sender, AudioPacketEventArgs e)
    {
        if (!MeasureAllocations)
        {
            Decode(sender, e);
            return;
        }

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            Decode(sender, e);
        }
        finally
        {
            CaptureAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        }
    }

    private void Decode(object? sender, AudioPacketEventArgs e)
    {
        if (e.BytesRecorded <= 0)
        {
            return;
        }

        // The process loopback endpoint only reveals its real format once the
        // capture thread has initialized, so reconcile it on the first packet.
        if (sender is ProcessLoopbackCapture plc && plc.WaveFormat != null &&
            (plc.WaveFormat.Channels != _sourceChannels ||
             plc.WaveFormat.SampleRate != _sourceSampleRate ||
             plc.WaveFormat.BitsPerSample != _sourceBitsPerSample ||
             IsFloatFormat(plc.WaveFormat) != _sourceIsFloat))
        {
            SetSourceFormat(
                plc.WaveFormat.Channels,
                plc.WaveFormat.SampleRate,
                isFloat: IsFloatFormat(plc.WaveFormat),
                bitsPerSample: plc.WaveFormat.BitsPerSample);
        }

        if (_converter == null)
        {
            return;
        }

        if (_sourceIsFloat)
        {
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(
                e.Buffer.AsSpan(0, e.BytesRecorded));
            for (int offset = 0; offset < samples.Length; offset += MaxDecodeSamples)
            {
                int count = Math.Min(MaxDecodeSamples, samples.Length - offset);
                ProcessSamples(samples.Slice(offset, count));
            }

            return;
        }

        // PCM is decoded in bounded chunks so one oversized capture packet can
        // never grow the scratch buffer without limit.
        int bytesPerSample = Math.Max(1, _sourceBitsPerSample / 8);
        int sampleCount = e.BytesRecorded / bytesPerSample;
        for (int offset = 0; offset < sampleCount; offset += MaxDecodeSamples)
        {
            int count = Math.Min(MaxDecodeSamples, sampleCount - offset);
            if (_pcmScratch.Length < count)
            {
                _pcmScratch = new float[Math.Max(count, 4096)];
            }

            DecodePcm(e.Buffer, offset, count);
            ProcessSamples(_pcmScratch.AsSpan(0, count));
        }
    }

    private void DecodePcm(byte[] buffer, int sampleOffset, int sampleCount)
    {
        int bytesPerSample = Math.Max(1, _sourceBitsPerSample / 8);
        int byteOffset = sampleOffset * bytesPerSample;
        switch (_sourceBitsPerSample)
        {
            case 8:
                for (int i = 0; i < sampleCount; i++)
                {
                    _pcmScratch[i] = (buffer[byteOffset + i] - 128) * (1f / 128f);
                }
                break;
            case 24:
                for (int i = 0; i < sampleCount; i++)
                {
                    int offset = byteOffset + i * 3;
                    int value = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
                    if ((value & 0x800000) != 0)
                    {
                        value |= unchecked((int)0xFF000000);
                    }
                    _pcmScratch[i] = value * (1f / 8388608f);
                }
                break;
            case 32:
                for (int i = 0; i < sampleCount; i++)
                {
                    _pcmScratch[i] = BitConverter.ToInt32(buffer, byteOffset + i * 4) * (1f / 2147483648f);
                }
                break;
            default:
                for (int i = 0; i < sampleCount; i++)
                {
                    _pcmScratch[i] = BitConverter.ToInt16(buffer, byteOffset + i * 2) * (1f / 32768f);
                }
                break;
        }
    }

    private void ProcessSamples(ReadOnlySpan<float> samples)
    {
        var converter = _converter;
        if (converter == null || samples.IsEmpty)
        {
            return;
        }

        int sourceFrames = samples.Length / _sourceChannels;
        if (sourceFrames > 0)
        {
            UpdateClockDrift(sourceFrames);
            Interlocked.Add(ref _sourceFrames, sourceFrames);
            PublishNative(samples);
        }

        _convertScratch.Clear();
        converter.Convert(samples, _convertScratch);

        if (_convertScratch.Count == 0)
        {
            return;
        }

        float timelineGate = TimelineGate;
        if (timelineGate != _timelineGateSmoothed)
        {
            float gate = _timelineGateSmoothed;
            const float gateAlpha = 0.0104f; // ~2 ms at 48 kHz
            for (int index = 0; index < _convertScratch.Count; index++)
            {
                gate += (timelineGate - gate) * gateAlpha;
                _convertScratch[index] *= gate;
            }

            if (Math.Abs(timelineGate - gate) < 1e-4f)
            {
                gate = timelineGate;
            }

            _timelineGateSmoothed = gate;
        }
        else if (timelineGate != 1f)
        {
            for (int index = 0; index < _convertScratch.Count; index++)
            {
                _convertScratch[index] *= timelineGate;
            }
        }

        Publish(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_convertScratch));

        // Interleaved stereo -> frames.
        CapturedFrames += _convertScratch.Count / 2;

        // Meter and clip flag on the converted stereo signal.
        double sumLeft = 0;
        double sumRight = 0;
        float peak = 0;
        int frames = _convertScratch.Count / 2;
        for (int i = 0; i + 1 < _convertScratch.Count; i += 2)
        {
            float left = _convertScratch[i];
            float right = _convertScratch[i + 1];
            sumLeft += left * left;
            sumRight += right * right;
            peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
        }

        float meterLeft = frames > 0 ? Math.Min(1.0f, MathF.Sqrt((float)(sumLeft / frames)) * 3f) : 0f;
        float meterRight = frames > 0 ? Math.Min(1.0f, MathF.Sqrt((float)(sumRight / frames)) * 3f) : 0f;
        float dbLeft = frames > 0
            ? (float)(20.0 * Math.Log10(Math.Max(1e-6, Math.Sqrt(sumLeft / frames))))
            : -60f;
        float dbRight = frames > 0
            ? (float)(20.0 * Math.Log10(Math.Max(1e-6, Math.Sqrt(sumRight / frames))))
            : -60f;
        _meterLevelLeft = float.IsFinite(meterLeft) ? meterLeft : 0f;
        _meterLevelRight = float.IsFinite(meterRight) ? meterRight : 0f;
        _meterLevel = Math.Max(_meterLevelLeft, _meterLevelRight);
        _meterDbLeft = float.IsFinite(dbLeft) ? dbLeft : -60f;
        _meterDbRight = float.IsFinite(dbRight) ? dbRight : -60f;
        _clipping = float.IsFinite(peak) && peak > 1f;
    }

    private void UpdateClockDrift(int frames)
    {
        if (_converter == null || _sourceSampleRate <= 0 || frames <= 0)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_driftLastPacketTicks != 0 &&
            now - _driftLastPacketTicks > Stopwatch.Frequency / 4)
        {
            _driftFrames = 0;
            _driftLastTicks = now;
            _driftLastPacketTicks = now;
            return;
        }

        _driftLastPacketTicks = now;
        if (_driftLastTicks == 0)
        {
            _driftLastTicks = now;
            return;
        }

        _driftFrames += frames;
        double elapsed = (now - _driftLastTicks) / (double)Stopwatch.Frequency;
        if (elapsed < 10.0)
        {
            return;
        }

        double measuredRate = _driftFrames / elapsed;
        double sourcePpm = (measuredRate / _sourceSampleRate - 1.0) * 1_000_000.0;
        if (_driftPpm == 0 || Math.Abs(sourcePpm - _driftPpm) >= 2.0)
        {
            // A longer window and a 2 ppm deadband keep estimator noise from
            // modulating the resampler when the clocks are only a few ppm apart.
            _driftPpm = _driftPpm == 0 ? sourcePpm : _driftPpm * 0.9 + sourcePpm * 0.1;
        }

        double outputPpm = double.IsNaN(_outputClockPpm) ? AudioClock.OutputPpm : _outputClockPpm;
        double correction = Math.Clamp(_driftPpm - outputPpm, -500.0, 500.0);
        _converter.SetDriftPpm(correction);
        _driftFrames = 0;
        _driftLastTicks = now;
    }

    /// <summary>Measured source clock error relative to the engine output clock.</summary>
    public double DriftPpm => _driftPpm - (double.IsNaN(_outputClockPpm) ? AudioClock.OutputPpm : _outputClockPpm);

    /// <summary>Uses a specific output clock when this source reaches one device.</summary>
    public void SetOutputClockPpm(double? ppm)
    {
        _outputClockPpm = ppm is double value && double.IsFinite(value)
            ? Math.Clamp(value, -1000.0, 1000.0)
            : double.NaN;
    }

    /// <summary>Captured audio waiting to be consumed, in ms.</summary>
    public double BufferedMs
    {
        get
        {
            double worst = 0;
            var subscriptions = Volatile.Read(ref _subscriptionSnapshot);
            for (int i = 0; i < subscriptions.Length; i++)
            {
                worst = Math.Max(worst, subscriptions[i].BufferedMs);
            }

            return worst;
        }
    }

    /// <summary>Frames dropped to catch up with the live edge (diagnostics).</summary>
    public long SkippedFrames
    {
        get
        {
            long total = 0;
            var subscriptions = Volatile.Read(ref _subscriptionSnapshot);
            for (int i = 0; i < subscriptions.Length; i++)
            {
                total += subscriptions[i].SkippedFrames;
            }

            return total;
        }
    }

    /// <summary>Injects samples directly into every consumer (latency self-test).</summary>
    internal void PublishTimelineBlock(ReadOnlySpan<float> samples)
    {
        if (_timelineRunning && !_faulted && !samples.IsEmpty)
        {
            Publish(samples);
            double sumLeft = 0;
            double sumRight = 0;
            float peak = 0;
            int frames = samples.Length / 2;
            for (int i = 0; i + 1 < samples.Length; i += 2)
            {
                float left = samples[i];
                float right = samples[i + 1];
                sumLeft += left * left;
                sumRight += right * right;
                peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
            }

            if (frames > 0)
            {
                _meterLevelLeft = Math.Min(1f, MathF.Sqrt((float)(sumLeft / frames)) * 3f);
                _meterLevelRight = Math.Min(1f, MathF.Sqrt((float)(sumRight / frames)) * 3f);
                _meterLevel = Math.Max(_meterLevelLeft, _meterLevelRight);
                _meterDbLeft = (float)(20 * Math.Log10(Math.Max(1e-6, Math.Sqrt(sumLeft / frames))));
                _meterDbRight = (float)(20 * Math.Log10(Math.Max(1e-6, Math.Sqrt(sumRight / frames))));
                _clipping = peak > 1f;
            }
        }
    }

    public void WriteTestSamples(ReadOnlySpan<float> samples)
    {
        Publish(samples);
        if (_sourceSampleRate > 0 && _sourceChannels > 0)
        {
            PublishNative(samples);
        }
    }

    internal void SetTestNativeFormat(int channels, int sampleRate) =>
        SetSourceFormat(channels, sampleRate);

    public void Stop()
    {
        if (_capture == null && !_timelineRunning)
        {
            return;
        }

        _timelineRunning = false;
        _stopRequested = true;
        if (_capture != null)
        {
            UnwireStopEvents(_capture);
        }

        switch (_capture)
        {
            case ProcessLoopbackCapture plc:
                plc.DataAvailable -= OnDataAvailable;
                plc.Dispose();
                break;
            case DeviceCapture dc:
                dc.DataAvailable -= OnDataAvailable;
                dc.Dispose();
                break;
            case WasapiRecorder wlc:
                wlc.DataAvailable -= OnLoopbackData;
                wlc.StopRecording();
                wlc.Dispose();
                break;
            case AudioFileCapture file:
                file.DataAvailable -= OnDataAvailable;
                file.Dispose();
                break;
            case MetronomeCapture metronome:
                metronome.DataAvailable -= OnDataAvailable;
                metronome.Dispose();
                break;
            case ToneGeneratorCapture tone:
                tone.DataAvailable -= OnDataAvailable;
                tone.Dispose();
                break;
            case SynthGeneratorCapture synth:
                synth.DataAvailable -= OnDataAvailable;
                synth.Dispose();
                break;
            case NetworkPcmCapture network:
                network.DataAvailable -= OnDataAvailable;
                network.Dispose();
                break;
            case TtsAudioCapture ttsAudio:
                ttsAudio.DataAvailable -= OnDataAvailable;
                ttsAudio.Dispose();
                break;
            case TtsStreamCapture ttsStream:
                ttsStream.DataAvailable -= OnDataAvailable;
                ttsStream.Dispose();
                break;
        }

        _ttsStreaming = false;
        _loopbackDevice?.Dispose();
        _loopbackDevice = null;
        _capture = null;
        _meterLevel = 0;
        _meterLevelLeft = 0;
        _meterLevelRight = 0;
        _meterDbLeft = -60f;
        _meterDbRight = -60f;
        _clipping = false;
        CapturedFrames = 0;
    }

    public void Dispose()
    {
        Stop();

        Subscription[] subscriptions;
        lock (_subscriptionLock)
        {
            subscriptions = _subscriptions.ToArray();
            _subscriptions.Clear();
            _subscriptionSnapshot = Array.Empty<Subscription>();
        }

        for (int i = 0; i < subscriptions.Length; i++)
        {
            subscriptions[i].Dispose();
        }
    }
}
