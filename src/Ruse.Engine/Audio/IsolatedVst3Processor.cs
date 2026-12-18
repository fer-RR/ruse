using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>
/// Audio-thread proxy for a VST3 plugin hosted in a child process. A crashing
/// plugin takes down only that process; this node reports the failure and
/// passes the dry signal through.
/// </summary>
public sealed class IsolatedVst3Processor : IVst3Processor
{
    private const int MaxFrames = 2048;
    private const int Channels = 2;
    private const int ControlTimeoutMs = 1500;
    private const int InfoTimeoutMs = 10_000;
    private const long RestartWindowMs = 900_000;

    public const int MaxMidiEventsPerBlock = Vst3SharedAudio.MaxMidiEvents;

    private readonly string _identifier;
    private readonly string? _initialState;
    private readonly IReadOnlyDictionary<string, float>? _pendingParameters;
    private readonly bool _allowInstrument;
    private string? _lastState;
    private readonly object _audioLock = new();
    private readonly object _controlLock = new();
    private readonly object _stateLock = new();
    private readonly object _editorPollLock = new();
    private readonly ConcurrentDictionary<string, float> _queuedParameters = new(StringComparer.Ordinal);
    private int _parameterFlushScheduled;
    private readonly float[] _audioInput = new float[MaxFrames * Channels];
    private readonly float[] _offlineSamples = new float[MaxFrames * Channels];
    private readonly Vst3MidiEvent[] _offlineMidi = new Vst3MidiEvent[MaxMidiEventsPerBlock];
    private readonly Vst3MidiQueue _midi = new();
    private volatile bool _offlineMode;
    private double _tempo = 120.0;
    private bool _transportPlaying;
    private int _transportReset;
    private const int AudioSlotCount = 24;

    /// <summary>
    /// Default handoff time budget in milliseconds. The isolated host crosses a
    /// process boundary per block, so the depth is derived from the block period
    /// instead of a fixed block count: about 12 ms (at least two blocks, at most
    /// twelve). That keeps a 5 ms block at three blocks instead of six and the
    /// 2.67 ms ASIO block at five, while still covering process wake jitter.
    /// </summary>
    public const double DefaultHandoffTargetMs = 12.0;
    public const int MinHandoffBlocks = 2;
    public const int MaxHandoffBlocks = 12;
    private const double MinHandoffTargetMs = 2.0;
    private const double MaxHandoffTargetMs = 50.0;
    private static double _handoffTargetMs = DefaultHandoffTargetMs;

    /// <summary>Target handoff time in milliseconds (2-50, default 12).</summary>
    public static double HandoffTargetMs
    {
        get => Volatile.Read(ref _handoffTargetMs);
        set => Volatile.Write(
            ref _handoffTargetMs,
            double.IsFinite(value)
                ? Math.Clamp(value, MinHandoffTargetMs, MaxHandoffTargetMs)
                : DefaultHandoffTargetMs);
    }

    private readonly AudioSlot[] _audioSlots = CreateAudioSlots();
    private int _freeAudioSlots = (1 << AudioSlotCount) - 1;
    private AudioSlot? _audioPending;
    private readonly System.Collections.Concurrent.ConcurrentQueue<AudioSlot> _audioReady = new();
    private int _audioPrimed;
    private int _handoffBlocks;
    private int _primedFrames;
    private readonly AutoResetEvent _audioWake = new(false);
    private long _lastWakeDelayTicks;
    private long _missedBlocks;
    private long _lastMissLogTicks;
    private long _audioEpoch;
    private Thread? _audioThread;
    private volatile bool _audioStop;

    private NamedPipeServerStream? _audioPipe;
    private NamedPipeServerStream? _controlPipe;
    private Vst3SharedAudio? _sharedAudio;
    private Process? _process;
    private volatile Vst3HostInfo? _info;
    private volatile AudioParameter[] _parameters = Array.Empty<AudioParameter>();
    private volatile string? _error;
    private volatile bool _instrumentOverride;
    private volatile bool _ready;
    private int _started;
    private long _audioCallStarted;
    private long _controlCallStarted;
    private int _controlCallTimeoutMs = ControlTimeoutMs;
    private long _restartWindowStartTicks;
    private Thread? _watchdog;
    private int _hostKilled;
    private int _restartPending;
    private long _restartAttempts;
    private IReadOnlyDictionary<string, float>? _restartParameters;
    private volatile CancellationTokenSource? _editorPoll;
    private bool _disposed;

    public IsolatedVst3Processor(
        string identifier,
        string? stateBase64 = null,
        IReadOnlyDictionary<string, float>? pendingParameters = null,
        bool start = true,
        bool allowInstrument = false)
    {
        _identifier = identifier;
        _allowInstrument = allowInstrument;
        _initialState = stateBase64;
        _lastState = stateBase64;
        _pendingParameters = pendingParameters;
        Interlocked.Increment(ref _activeCount);
        if (start)
        {
            Start();
        }
    }

    private static int _activeCount;

    /// <summary>
    /// Number of live isolated VST3 processors. Each one pays a process hop per
    /// block, so the graph keeps its larger configured block while any exists.
    /// </summary>
    public static int ActiveCount => Volatile.Read(ref _activeCount);

    /// <summary>Child host process id, or zero before it has started.</summary>
    public int HostProcessId
    {
        get
        {
            try
            {
                return _process?.Id ?? 0;
            }
            catch
            {
                return 0;
            }
        }
    }

    public event Action? Changed;

    public string TypeId => Vst3Processor.Id;
    public string Identifier => _identifier;
    public string DisplayName => _info?.Name ?? "VST3 plugin";
    public string PluginName => _info?.Name ?? "VST3 plugin";
    public string Vendor => _info?.Vendor ?? "";
    public string Version => _info?.Version ?? "";
    public string Status => _info?.Status ?? (_error == null ? "Loading plugin" : "Error");
    public string? Error => _error ?? _info?.Error;
    public bool IsReady => _ready && _info?.IsReady == true;
    public bool IsInstrument => _instrumentOverride || (_info is { } info
        ? info.IsInstrument
        : _allowInstrument);

    public void SetInstrumentOverride(bool value)
    {
        if (_instrumentOverride == value)
        {
            return;
        }

        _instrumentOverride = value;
        RaiseChanged();
    }

    public bool HasEditor => _info?.HasEditor == true;
    public bool IsEditorOpen => _info?.IsEditorOpen == true;
    /// <summary>Blocks of handoff depth for a block size at the active graph rate.</summary>
    public static int HandoffBlocksFor(int blockFrames) =>
        HandoffBlocksFor(blockFrames, HandoffTargetMs, AudioEngineConfig.SampleRate);

    internal static int HandoffBlocksFor(int blockFrames, double targetMs, int sampleRate)
    {
        int frames = Math.Max(1, blockFrames);
        int rate = sampleRate > 0 ? sampleRate : 48000;
        double blockMs = frames * 1000.0 / rate;
        double target = double.IsFinite(targetMs) && targetMs > 0
            ? targetMs
            : DefaultHandoffTargetMs;
        int blocks = (int)Math.Ceiling(target / blockMs);
        return Math.Clamp(blocks, MinHandoffBlocks, MaxHandoffBlocks);
    }

    internal static int HandoffLatencyFrames(int blockFrames, bool offline)
    {
        int frames = Math.Max(1, blockFrames);
        return offline ? 0 : HandoffBlocksFor(frames) * frames;
    }

    /// <summary>Actual handoff depth primed for the current block geometry.</summary>
    public int HandoffBlocks => Volatile.Read(ref _handoffBlocks);

    /// <summary>Last measured host audio round trip, in milliseconds (diagnostics).</summary>
    public double LastHostRoundTripMs => _sharedAudio?.LastRoundTripMs ?? 0;

    /// <summary>Blocks where the worker missed the handoff deadline (diagnostics).</summary>
    public long MissedBlocks => Interlocked.Read(ref _missedBlocks);

    /// <summary>
    /// Full live-path latency: the plugin's own reported latency plus the
    /// isolated process handoff. Offline rendering bypasses the handoff.
    /// </summary>
    public int LatencySamples => IsReady
        ? (_info?.LatencySamples ?? 0) +
          HandoffLatencyFrames(AudioEngineConfig.BlockFrames, _offlineMode)
        : 0;

    /// <summary>Renders synchronously for offline bounce/freeze instead of the slot handoff.</summary>
    public bool OfflineMode
    {
        get => _offlineMode;
        set => _offlineMode = value;
    }

    /// <summary>Plugin-reported latency without the live pipeline's handoff depth.</summary>
    public int OfflineLatencySamples => IsReady ? _info?.LatencySamples ?? 0 : 0;
    public IReadOnlyList<AudioParameter> Parameters => _parameters;

    public void EnqueueMidi(byte status, byte data1, byte data2, int sampleOffset = 0) =>
        _midi.TryWrite(new Vst3MidiEvent(status, data1, data2, sampleOffset));

    public void EnqueueMidiRealtime(byte status, byte data1, byte data2, int sampleOffset = 0) =>
        _midi.TryWriteRealtime(new Vst3MidiEvent(status, data1, data2, sampleOffset));

    public void SetTempo(double bpm)
    {
        if (!double.IsFinite(bpm) || bpm <= 0)
        {
            return;
        }

        _tempo = bpm;
        _sharedAudio?.SetTempo(bpm);
    }

    public void SetTransportState(bool playing)
    {
        _transportPlaying = playing;
        _sharedAudio?.SetTransportState(playing);
    }

    public void ResetTransportPosition()
    {
        int reset = Interlocked.Increment(ref _transportReset);
        _sharedAudio?.WriteTransportReset(reset);
    }

    public void Start()
    {
        if (_disposed || Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _watchdog = new Thread(WatchdogLoop)
        {
            IsBackground = true,
            Name = "Vst3HostWatchdog",
        };
        _watchdog.Start();
        _audioThread = new Thread(AudioWorkerLoop)
        {
            IsBackground = true,
            Name = "Vst3AudioWorker",
        };
        _audioThread.Start();
        _ = Task.Run(ConnectAsync);
    }

    private async Task ConnectAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            lock (_audioLock)
            {
                ResetHost();
            }

            string audioName = "ruse-vst3-a-" + Guid.NewGuid().ToString("N");
            string controlName = "ruse-vst3-c-" + Guid.NewGuid().ToString("N");
            _audioPipe = new NamedPipeServerStream(audioName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            _controlPipe = new NamedPipeServerStream(controlName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            _sharedAudio = Vst3SharedAudio.Create(audioName);
            _sharedAudio.SetTempo(_tempo);
            _sharedAudio.SetTransportState(_transportPlaying);
            _sharedAudio.WriteTransportReset(_transportReset);

            string? executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable))
            {
                Fail("Could not locate the Ruse executable for the VST3 host.");
                return;
            }

            var startInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            startInfo.ArgumentList.Add("--vst3-host");
            startInfo.ArgumentList.Add(audioName);
            startInfo.ArgumentList.Add(controlName);
            startInfo.ArgumentList.Add(_identifier);
            // The plugin state can be hundreds of kilobytes (OB-Xd), which is
            // past the Windows command-line limit. It is restored over the
            // control pipe once the host is ready.
            startInfo.ArgumentList.Add("");
            string handshakeToken = Guid.NewGuid().ToString("N");
            startInfo.ArgumentList.Add(handshakeToken);
            startInfo.ArgumentList.Add(_allowInstrument ? "1" : "0");
            startInfo.ArgumentList.Add(
                AudioEngineConfig.SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture));

            _process = System.Diagnostics.Process.Start(startInfo);
            if (_process == null)
            {
                Fail("The isolated VST3 host could not start.");
                ScheduleRestart();
                return;
            }

            Vst3HostJob.Assign(_process);

            if (_disposed)
            {
                try { _process.Kill(entireProcessTree: true); } catch { }
                return;
            }

            _process.EnableRaisingEvents = true;
            _process.Exited += OnHostExited;

            Task audioConnect = _audioPipe.WaitForConnectionAsync();
            Task controlConnect = _controlPipe.WaitForConnectionAsync();
            Task connectTask = Task.WhenAll(audioConnect, controlConnect);
            if (await Task.WhenAny(connectTask, Task.Delay(15000)) != connectTask)
            {
                Fail("The isolated VST3 host did not connect.");
                ScheduleRestart();
                return;
            }

            var handshake = SendControl(new Vst3HostRequest
            {
                Command = "hello",
                Name = handshakeToken,
            });
            if (handshake is not { Ok: true })
            {
                Fail("The isolated VST3 host rejected the handshake.");
                ScheduleRestart();
                return;
            }

            _info = await WaitForInfoAsync(TimeSpan.FromSeconds(60));
            if (_info == null)
            {
                Fail("The isolated VST3 host did not report ready.");
                ScheduleRestart();
                return;
            }

            if (_info.Error != null)
            {
                Fail(_info.Error);
                return;
            }

            string? restoreState = _lastState ?? _initialState;
            if (!string.IsNullOrEmpty(restoreState))
            {
                var loaded = SendControl(new Vst3HostRequest
                {
                    Command = "load-state",
                    State = restoreState,
                }, timeoutMs: 30000);
                if (loaded is not { Ok: true })
                {
                    Fail("The VST3 plugin did not accept its saved state.");
                    ScheduleRestart();
                    return;
                }

                var refreshed = await WaitForInfoAsync(TimeSpan.FromSeconds(60));
                if (refreshed == null)
                {
                    Fail("The isolated VST3 host did not report ready after restoring its state.");
                    ScheduleRestart();
                    return;
                }

                _info = refreshed;
                if (_info.Error != null)
                {
                    Fail(_info.Error);
                    return;
                }
            }

            BuildParameters(_info);
            ApplyPendingParameters();

            _ready = true;
            _error = null;
            _restartParameters = null;
            RaiseChanged();
            AppLog.Info($"Isolated VST3 '{DisplayName}' ready.");
        }
        catch (Exception ex)
        {
            Fail("The isolated VST3 host failed: " + ex.GetBaseException().Message, ex);
            ScheduleRestart();
        }
    }

    private async Task<Vst3HostInfo?> WaitForInfoAsync(TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!_disposed && DateTime.UtcNow < deadline)
        {
            var response = SendControl(new Vst3HostRequest { Command = "info" }, timeoutMs: InfoTimeoutMs);
            if (response?.Info != null)
            {
                _info = response.Info;
                if (response.Info.Error != null)
                {
                    _error = response.Info.Error;
                }

                RaiseChanged();
                if (response.Info.IsReady || response.Info.Error != null)
                {
                    return response.Info;
                }
            }

            await Task.Delay(250);
        }

        return null;
    }

    private void BuildParameters(Vst3HostInfo info)
    {
        var parameters = new List<AudioParameter>();
        foreach (var source in info.Parameters)
        {
            var parameter = source;
            parameters.Add(new AudioParameter
            {
                Name = parameter.Name,
                Min = parameter.Min,
                Max = parameter.Max,
                Default = parameter.Default,
                Unit = parameter.Unit,
                IsToggle = parameter.IsToggle,
                IsChoice = parameter.IsChoice,
                Options = parameter.Options,
                Get = () => parameter.Value,
                Set = value =>
                {
                    parameter.Value = value;
                    QueueParameter(parameter.Name, value);
                },
            });
        }

        _parameters = parameters.ToArray();
    }

    private void ApplyPendingParameters()
    {
        var pending = _restartParameters ??
            (_initialState is { Length: > 0 } ? null : _pendingParameters);
        if (pending == null)
        {
            return;
        }

        foreach (var (name, value) in pending)
        {
            // MIDI-learn slots describe controller mappings, not sound. Some
            // plugins (OB-Xd) end up silent when a captured map of zeroed
            // slots is replayed after the state has already restored them.
            if (name.StartsWith("MIDI CC ", StringComparison.Ordinal))
            {
                continue;
            }

            SendControl(new Vst3HostRequest { Command = "set", Name = name, Value = value });
        }
    }

    private void QueueParameter(string name, float value)
    {
        if (_disposed || !IsReady)
        {
            return;
        }

        if (_offlineMode)
        {
            // Offline rendering runs faster than the parameter flush thread.
            // Send each value synchronously so the envelope is not coalesced
            // away before the next ProcessOffline call.
            SendControl(new Vst3HostRequest
            {
                Command = "set",
                Name = name,
                Value = value,
            }, timeoutMs: 5000);
            return;
        }

        _queuedParameters[name] = value;
        if (Interlocked.Exchange(ref _parameterFlushScheduled, 1) == 0)
        {
            ThreadPool.QueueUserWorkItem(_ => FlushParameters());
        }
    }

    private void FlushParameters()
    {
        try
        {
            while (!_disposed)
            {
                string? name = null;
                foreach (string candidate in _queuedParameters.Keys)
                {
                    name = candidate;
                    break;
                }

                if (name == null)
                {
                    break;
                }

                if (!_queuedParameters.TryRemove(name, out float value))
                {
                    continue;
                }

                SendControl(new Vst3HostRequest
                {
                    Command = "set",
                    Name = name,
                    Value = value,
                });
            }
        }
        finally
        {
            Interlocked.Exchange(ref _parameterFlushScheduled, 0);
            if (!_disposed && !_queuedParameters.IsEmpty &&
                Interlocked.Exchange(ref _parameterFlushScheduled, 1) == 0)
            {
                ThreadPool.QueueUserWorkItem(_ => FlushParameters());
            }
        }
    }

    private Vst3HostResponse? SendControl(
        Vst3HostRequest request, int timeoutMs = ControlTimeoutMs)
    {
        lock (_controlLock)
        {
            var pipe = _controlPipe;
            if (pipe == null || !pipe.IsConnected)
            {
                return null;
            }

            Interlocked.Exchange(ref _controlCallStarted, Environment.TickCount64);
            Volatile.Write(ref _controlCallTimeoutMs, Math.Max(ControlTimeoutMs, timeoutMs) + 1000);
            try
            {
                Task<Vst3HostResponse?> task = SendControlAsync(pipe, request);
                if (!task.Wait(timeoutMs))
                {
                    ObserveFault(task);
                    KillHost($"control call exceeded {timeoutMs} ms");
                    return null;
                }

                return task.Result;
            }
            catch (Exception ex)
            {
                Fail("The isolated VST3 host lost its control connection.", ex);
                return null;
            }
            finally
            {
                Interlocked.Exchange(ref _controlCallStarted, 0);
            }
        }
    }

    private static async Task<Vst3HostResponse?> SendControlAsync(
        Stream pipe,
        Vst3HostRequest request)
    {
        await Vst3HostProtocol.WriteControlAsync(pipe, request).ConfigureAwait(false);
        return await Vst3HostProtocol.ReadControlAsync(pipe).ConfigureAwait(false);
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0 || frames > MaxFrames || samples.Length < frames * Channels)
        {
            return;
        }

        if (!IsReady || _disposed)
        {
            return;
        }

        int validSamples = frames * Channels;
        if (_offlineMode)
        {
            samples[..validSamples].CopyTo(_offlineSamples);
            int midiCount = _midi.Read(_offlineMidi);
            if (HostProcess(_offlineSamples, frames, _offlineMidi.AsSpan(0, midiCount)))
            {
                _offlineSamples.AsSpan(0, validSamples).CopyTo(samples);
            }

            return;
        }

        EnsureHandoff(frames);
        long epoch = Volatile.Read(ref _audioEpoch);

        // Stage the dry input before consuming the previous block so a fast
        // worker can never make this block's output appear early.
        samples[..validSamples].CopyTo(_audioInput);

        AudioSlot? ready = null;
        if (!_audioReady.TryDequeue(out ready))
        {
            // A renderer catch-up burst can produce blocks faster than the
            // worker crosses the process hop. Wait briefly for the result
            // instead of punching a hole in the output. Do not use
            // SpinWait.SpinOnce here: its sleep fallback is Thread.Sleep(1),
            // which is a ~15.6 ms stall on the default timer resolution.
            long deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 1000);
            while (!_audioReady.TryDequeue(out ready) &&
                   Stopwatch.GetTimestamp() < deadline)
            {
                Thread.Yield();
            }
        }

        if (ready != null)
        {
            if (ready.Epoch == epoch)
            {
                int readyFrames = Math.Min(frames, ready.Frames);
                ready.Samples.AsSpan(0, readyFrames * Channels).CopyTo(samples);
                if (readyFrames < frames)
                {
                    samples[(readyFrames * Channels)..validSamples].Clear();
                }
            }
            else
            {
                samples[..validSamples].Clear();
            }

            ReturnAudioSlot(ready);
        }
        else
        {
            // The worker is more than the handoff depth behind; emit silence
            // instead of the unprocessed dry signal so the plugin's reported
            // latency stays true.
            samples[..validSamples].Clear();
            long missed = Interlocked.Increment(ref _missedBlocks);
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastMissLogTicks) >= 5000)
            {
                Interlocked.Exchange(ref _lastMissLogTicks, now);
                AppLog.Warning(
                    $"Isolated VST3 '{PluginName}' worker missed {missed} block(s); " +
                    $"the plugin is not keeping up with {AudioEngineConfig.BlockFrames} frame blocks " +
                    $"(host round trip {_sharedAudio?.LastRoundTripMs ?? 0:0.0} ms, " +
                    $"wake delay {Volatile.Read(ref _lastWakeDelayTicks) * 1000.0 / Stopwatch.Frequency:0.0} ms).");
            }
        }

        AudioSlot? pending = RentAudioSlot();
        if (pending == null)
        {
            return;
        }

        _audioInput.AsSpan(0, validSamples).CopyTo(pending.Samples);
        pending.Frames = frames;
        pending.Epoch = epoch;
        pending.QueuedTicks = Stopwatch.GetTimestamp();

        AudioSlot? dropped = Interlocked.Exchange(ref _audioPending, pending);
        if (dropped != null)
        {
            ReturnAudioSlot(dropped);
        }

        _audioWake.Set();
    }

    /// <summary>
    /// Seeds the handoff with silent blocks on the first call so the consumer
    /// always runs the configured depth behind the worker. A block-size change
    /// (for example an ASIO realignment) re-primes at the new geometry.
    /// </summary>
    private void EnsureHandoff(int frames)
    {
        int depth = HandoffBlocksFor(frames);
        if (Volatile.Read(ref _audioPrimed) != 0 &&
            _primedFrames == frames &&
            _handoffBlocks == depth)
        {
            return;
        }

        if (Volatile.Read(ref _audioPrimed) != 0)
        {
            // Drop stale in-flight blocks from the previous block geometry.
            Interlocked.Increment(ref _audioEpoch);
            ClearAudioBuffers();
        }

        _handoffBlocks = depth;
        _primedFrames = frames;
        int samples = frames * Channels;
        for (int i = 0; i < depth; i++)
        {
            AudioSlot? slot = RentAudioSlot();
            if (slot == null)
            {
                break;
            }

            Array.Clear(slot.Samples, 0, samples);
            slot.Frames = 0;
            slot.Epoch = Volatile.Read(ref _audioEpoch);
            _audioReady.Enqueue(slot);
        }

        Interlocked.Exchange(ref _audioPrimed, 1);
    }

    private void AudioWorkerLoop()
    {
        using var mmcss = MmcssScope.Enter();
        while (!_audioStop)
        {
            AudioSlot? pending = Interlocked.Exchange(ref _audioPending, null);
            if (pending == null)
            {
                _audioWake.WaitOne(2);
                continue;
            }

            int frames = pending.Frames;
            long epoch = pending.Epoch;
            if (pending.QueuedTicks != 0)
            {
                Volatile.Write(
                    ref _lastWakeDelayTicks,
                    Stopwatch.GetTimestamp() - pending.QueuedTicks);
            }

            pending.MidiCount = _midi.Read(pending.Midi);
            bool processed = HostProcess(
                pending.Samples, frames, pending.Midi.AsSpan(0, pending.MidiCount));

            if (processed && !_audioStop && epoch == Volatile.Read(ref _audioEpoch))
            {
                pending.Frames = frames;
                pending.Epoch = epoch;
                _audioReady.Enqueue(pending);
            }
            else
            {
                ReturnAudioSlot(pending);
            }
        }
    }

    private static AudioSlot[] CreateAudioSlots()
    {
        var slots = new AudioSlot[AudioSlotCount];
        for (int i = 0; i < slots.Length; i++)
        {
            slots[i] = new AudioSlot(i);
        }

        return slots;
    }

    private AudioSlot? RentAudioSlot()
    {
        while (true)
        {
            int mask = Volatile.Read(ref _freeAudioSlots);
            if (mask == 0)
            {
                return null;
            }

            int index = System.Numerics.BitOperations.TrailingZeroCount(mask);
            int next = mask & ~(1 << index);
            if (Interlocked.CompareExchange(ref _freeAudioSlots, next, mask) == mask)
            {
                return _audioSlots[index];
            }
        }
    }

    private void ReturnAudioSlot(AudioSlot slot) =>
        Interlocked.Or(ref _freeAudioSlots, 1 << slot.Index);


    private sealed class AudioSlot
    {
        public AudioSlot(int index) => Index = index;

        public int Index { get; }
        public float[] Samples { get; } = new float[MaxFrames * Channels];
        public Vst3MidiEvent[] Midi { get; } = new Vst3MidiEvent[Vst3SharedAudio.MaxMidiEvents];
        public int Frames;
        public int MidiCount;
        public long Epoch;
        public long QueuedTicks;
    }

    private bool HostProcess(
        float[] samples, int frames, ReadOnlySpan<Vst3MidiEvent> midi)
    {
        lock (_audioLock)
        {
            var shared = _sharedAudio;
            if (shared == null || _disposed || !IsReady)
            {
                return false;
            }

            try
            {
                Interlocked.Exchange(ref _audioCallStarted, Environment.TickCount64);
                if (!shared.Process(samples, frames, midi))
                {
                    Fail("The isolated VST3 host did not return an audio block.");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Fail("The isolated VST3 host stopped processing audio.", ex);
                return false;
            }
            finally
            {
                Interlocked.Exchange(ref _audioCallStarted, 0);
            }
        }
    }

    /// <summary>
    /// Renders one block synchronously. Used by offline MIDI bake; callers must
    /// not use this while the normal audio worker is being fed blocks.
    /// </summary>
    public bool ProcessOffline(
        float[] samples, int frames, ReadOnlySpan<Vst3MidiEvent> midi)
    {
        if (frames <= 0 || frames > MaxFrames || samples.Length < frames * Channels)
        {
            return false;
        }

        if (!IsReady || _disposed)
        {
            return false;
        }

        return HostProcess(samples, frames, midi);
    }

    /// <summary>Renders one block synchronously from a span.</summary>
    public bool ProcessOffline(
        Span<float> samples, int frames, ReadOnlySpan<Vst3MidiEvent> midi)
    {
        if (frames <= 0 || frames > MaxFrames || samples.Length < frames * Channels)
        {
            return false;
        }

        int length = frames * Channels;
        _offlineSamples.AsSpan(0, length).Clear();
        samples[..length].CopyTo(_offlineSamples);
        if (!ProcessOffline(_offlineSamples, frames, midi))
        {
            return false;
        }

        _offlineSamples.AsSpan(0, length).CopyTo(samples);
        return true;
    }

    public void Reset()
    {
    }

    public string? CaptureStateBase64()
    {
        var response = SendControl(
            new Vst3HostRequest { Command = "state" }, timeoutMs: 30000);
        if (response is { Ok: true, State.Length: > 0 })
        {
            lock (_stateLock)
            {
                _lastState = response.State;
            }

            return response.State;
        }

        lock (_stateLock)
        {
            return _lastState;
        }
    }

    public bool ApplyStateBase64(string stateBase64)
    {
        if (string.IsNullOrWhiteSpace(stateBase64))
        {
            return false;
        }

        var response = SendControl(new Vst3HostRequest
        {
            Command = "load-state",
            State = stateBase64,
        }, timeoutMs: 30000);
        if (response is not { Ok: true })
        {
            return false;
        }

        lock (_stateLock)
        {
            _lastState = stateBase64;
        }

        RaiseChanged();
        return true;
    }

    public bool OpenEditor(string title)
    {
        var response = SendControl(new Vst3HostRequest { Command = "open-editor" });
        bool opened = response is { Ok: true };
        if (_info != null)
        {
            _info.IsEditorOpen = opened;
        }

        if (opened)
        {
            StartEditorPolling();
        }

        RaiseChanged();
        return opened;
    }

    public void CloseEditor()
    {
        StopEditorPolling();
        SendControl(new Vst3HostRequest { Command = "close-editor" });
        if (_info != null)
        {
            _info.IsEditorOpen = false;
        }

        RaiseChanged();
    }

    /// <summary>
    /// The child host cannot notify us when a parameter is changed in its native
    /// editor window. Poll the existing info command while the editor is open
    /// and merge values into the stable parameter objects the UI already holds.
    /// </summary>
    private void StartEditorPolling()
    {
        CancellationTokenSource cancellation;
        lock (_editorPollLock)
        {
            try { _editorPoll?.Cancel(); } catch { }
            cancellation = new CancellationTokenSource();
            _editorPoll = cancellation;
        }

        _ = Task.Run(() => PollEditorParametersAsync(cancellation));
    }

    private void StopEditorPolling()
    {
        CancellationTokenSource? cancellation;
        lock (_editorPollLock)
        {
            cancellation = _editorPoll;
            _editorPoll = null;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch
        {
        }
    }

    private async Task PollEditorParametersAsync(CancellationTokenSource cancellation)
    {
        int ticks = 0;
        try
        {
            while (!_disposed && !cancellation.IsCancellationRequested)
            {
                await Task.Delay(250, cancellation.Token);
                if (!IsEditorOpen)
                {
                    break;
                }

                try
                {
                    // Keep a recent editor-only state snapshot so a watchdog kill
                    // does not discard settings that only exist inside the plugin.
                    if (++ticks % 8 == 0)
                    {
                        var state = SendControl(new Vst3HostRequest { Command = "state" });
                        if (state is { Ok: true, State.Length: > 0 })
                        {
                            lock (_stateLock)
                            {
                                _lastState = state.State;
                            }
                        }
                    }

                    var response = SendControl(new Vst3HostRequest { Command = "info" });
                    if (response?.Info == null)
                    {
                        await Task.Delay(250, cancellation.Token);
                        continue;
                    }

                    if (MergeEditorInfo(response.Info))
                    {
                        RaiseChanged();
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppLog.Warning($"Isolated VST3 editor polling for '{_identifier}' hit an error: {ex.Message}");
                    await Task.Delay(500, cancellation.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warning($"Isolated VST3 editor polling for '{_identifier}' stopped: {ex.Message}");
        }
        finally
        {
            lock (_editorPollLock)
            {
                if (ReferenceEquals(_editorPoll, cancellation))
                {
                    _editorPoll = null;
                }
            }

            cancellation.Dispose();
            if (!_disposed)
            {
                RaiseChanged();
            }
        }
    }

    private bool MergeEditorInfo(Vst3HostInfo incoming)
    {
        var current = _info;
        if (current == null)
        {
            _info = incoming;
            return true;
        }

        bool changed = false;
        if (current.Status != incoming.Status)
        {
            current.Status = incoming.Status;
            changed = true;
        }

        if (current.IsEditorOpen != incoming.IsEditorOpen)
        {
            current.IsEditorOpen = incoming.IsEditorOpen;
            changed = true;
        }

        if (current.IsReady != incoming.IsReady)
        {
            current.IsReady = incoming.IsReady;
            changed = true;
        }

        if (current.LatencySamples != incoming.LatencySamples)
        {
            current.LatencySamples = incoming.LatencySamples;
            changed = true;
        }

        var values = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var parameter in incoming.Parameters)
        {
            values[parameter.Name] = parameter.Value;
        }

        foreach (var parameter in current.Parameters)
        {
            if (!values.TryGetValue(parameter.Name, out float value) ||
                !float.IsFinite(value) ||
                Math.Abs(parameter.Value - value) <= 1e-5f)
            {
                continue;
            }

            parameter.Value = value;
            changed = true;
        }

        return changed;
    }

    private void Fail(string message, Exception? exception = null)
    {
        StopEditorPolling();
        _ready = false;
        _error = message;
        ClearAudioBuffers();
        if (exception != null)
        {
            AppLog.Error(message, exception);
        }
        else
        {
            AppLog.Warning(message);
        }

        RaiseChanged();
    }

    private void RaiseChanged()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Warning($"VST3 '{DisplayName}' change notification failed: {ex.Message}");
        }
    }

    private void ClearAudioBuffers()
    {
        AudioSlot? pending = Interlocked.Exchange(ref _audioPending, null);
        if (pending != null)
        {
            ReturnAudioSlot(pending);
        }

        while (_audioReady.TryDequeue(out AudioSlot? ready))
        {
            ReturnAudioSlot(ready);
        }

        Volatile.Write(ref _audioPrimed, 0);
    }

    private void ResetHost()
    {
        Interlocked.Increment(ref _audioEpoch);
        ClearAudioBuffers();
        try
        {
            _audioPipe?.Dispose();
            _controlPipe?.Dispose();
        }
        catch
        {
        }

        _audioPipe = null;
        _controlPipe = null;
        _sharedAudio?.Dispose();
        _sharedAudio = null;

        try
        {
            if (_process is { HasExited: false })
            {
                _process.Exited -= OnHostExited;
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }

        _process?.Dispose();
        _process = null;

        Interlocked.Exchange(ref _hostKilled, 0);
        Interlocked.Exchange(ref _audioCallStarted, 0);
        Interlocked.Exchange(ref _controlCallStarted, 0);
        _ready = false;
    }

    private void OnHostExited(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _ready = false;
        _restartParameters ??= SnapshotParameters();
        ScheduleRestart();
    }

    private void ScheduleRestart()
    {
        if (_disposed || Interlocked.Exchange(ref _restartPending, 1) != 0)
        {
            return;
        }

        lock (_audioLock)
        {
            ResetHost();
        }

        long now = Environment.TickCount64;
        if (_restartWindowStartTicks == 0 || now - _restartWindowStartTicks > RestartWindowMs)
        {
            _restartWindowStartTicks = now;
            Interlocked.Exchange(ref _restartAttempts, 0);
        }

        long attempt = Interlocked.Increment(ref _restartAttempts);
        if (attempt > 3)
        {
            Interlocked.Exchange(ref _restartPending, 0);
            Fail("The VST3 host failed repeatedly; auto-restart gave up.");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt));
                Interlocked.Exchange(ref _restartPending, 0);
                if (!_disposed)
                {
                    await ConnectAsync();
                }
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _restartPending, 0);
                if (!_disposed)
                {
                    Fail("The VST3 host could not be restarted: " + ex.GetBaseException().Message, ex);
                    ScheduleRestart();
                }
            }
        });
    }

    private IReadOnlyDictionary<string, float>? SnapshotParameters()
    {
        try
        {
            return _parameters.ToDictionary(parameter => parameter.Name, parameter => parameter.Get());
        }
        catch
        {
            return null;
        }
    }

    private void WatchdogLoop()
    {
        while (!_disposed)
        {
            Thread.Sleep(20);
            if (_disposed)
            {
                return;
            }

            long now = Environment.TickCount64;
            long audio = Interlocked.Read(ref _audioCallStarted);
            if (audio != 0 && now - audio > 150)
            {
                KillHost("audio call exceeded 150 ms");
                continue;
            }

            long control = Interlocked.Read(ref _controlCallStarted);
            if (control != 0 && now - control > Volatile.Read(ref _controlCallTimeoutMs))
            {
                KillHost("control call exceeded its deadline");
                continue;
            }
        }
    }

    private void KillHost(string reason)
    {
        if (Interlocked.Exchange(ref _hostKilled, 1) != 0)
        {
            return;
        }

        _ready = false;
        _restartParameters = SnapshotParameters();
        Fail($"The VST3 host stopped responding ({reason}); the node is bypassed until it recovers.");
        try
        {
            _process?.Kill(entireProcessTree: true);
        }
        catch
        {
        }

        try
        {
            _audioPipe?.Dispose();
            _controlPipe?.Dispose();
        }
        catch
        {

        }

        // Never free the shared-memory view while the audio worker is inside
        // shared.Process; that is an unmanaged use-after-free.
        lock (_audioLock)
        {
            _sharedAudio?.Dispose();
            _sharedAudio = null;
        }

        ScheduleRestart();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.Decrement(ref _activeCount);
        StopEditorPolling();
        _audioStop = true;
        _audioWake.Set();
        _watchdog?.Join(100);

        // Never write a stop command into a host that is already stuck; the
        // write itself could block forever. Kill it first in that case.
        bool stuck = _hostKilled != 0 ||
            Interlocked.Read(ref _audioCallStarted) != 0 ||
            Interlocked.Read(ref _controlCallStarted) != 0;
        if (!stuck)
        {
            var control = _controlPipe;
            if (control is { IsConnected: true })
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        Vst3HostProtocol.WriteControl(control, new Vst3HostRequest { Command = "stop" });
                    }
                    catch
                    {
                    }
                });
            }

            var audio = _audioPipe;
            if (audio is { IsConnected: true })
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        Vst3HostProtocol.WriteAudio(audio, Span<float>.Empty, 0, Channels,
                            Vst3HostProtocol.CommandStop);
                    }
                    catch
                    {
                    }
                });
            }
        }

        // Join the worker before freeing the transport it may be using. A worker
        // blocked in a host call only exits once the host is gone, so kill the
        // child before the final join.
        bool audioStopped = true;
        try
        {
            audioStopped = _audioThread == null || _audioThread.Join(500);
        }
        catch
        {
        }

        if (!audioStopped)
        {
            try
            {
                if (_process is { HasExited: false })
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            try
            {
                audioStopped = _audioThread == null || _audioThread.Join(1000);
            }
            catch
            {
            }
        }

        if (!audioStopped)
        {
            // Freeing shared memory under a live worker could crash the
            // process; leak this instance's transport instead.
            AppLog.Warning(
                $"The isolated VST3 '{PluginName}' audio worker did not stop; leaving its transport allocated.");
            _process?.Dispose();
            _process = null;
            return;
        }

        _audioPipe?.Dispose();
        _controlPipe?.Dispose();
        _audioPipe = null;
        _controlPipe = null;
        _sharedAudio?.Dispose();
        _sharedAudio = null;
        _audioWake.Dispose();

        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }

        _process?.Dispose();
        _process = null;
    }
}
