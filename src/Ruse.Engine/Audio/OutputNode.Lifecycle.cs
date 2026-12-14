using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Ruse.App.Audio;

public sealed partial class OutputNode : IDisposable
{
    public void Start()
    {
        if (_running)
        {
            return;
        }

        if (IsFileRecorder && !HasRecordingPath)
        {
            // An unarmed recorder stays idle; the node UI says to choose a file.
            return;
        }

        if (_pumpThread != null)
        {
            Stop();
            if (_pumpThread != null)
            {
                return;
            }
        }

        AudioFaultLog.WarmUp();
        if (_wasapiOut != null)
        {
            ResetFailedStart();
        }

        // ASIO and direct WASAPI set their own minimum; a pump start must not
        // inherit an old floor from a previous direct run.
        MinimumEngineTargetFrames = 0;

        bool native = _nativeSource != null;
        int pumpRate = native ? _nativeSource!.SampleRate : AudioEngineConfig.SampleRate;
        bool nativeProcessed = native && _nativeProcessors.Length > 0;
        int pumpChannels = native
            ? (nativeProcessed || (_nativeSource!.Channels == 1 && !IsFileRecorder)
                ? 2
                : _nativeSource!.Channels)
            : 2;
        int recordRate = native ? pumpRate : _recorderSampleRate;
        int recordChannels = native
            ? (nativeProcessed ? 2 : _nativeSource!.Channels)
            : 2;
        if (native)
        {
            if (!CanNativePassthrough(_nativeSource!, out string reason))
            {
                _running = false;
                Faulted?.Invoke(this, reason);
                return;
            }

            _nativeSampleRate = pumpRate;
            _nativeChannels = _nativeSource!.Channels;
            if (_nativeSubscription == null || _nativeSubscription.Invalidated)
            {
                _nativeSubscription?.Dispose();
                _nativeSubscription = _nativeSource!.SubscribeNative();
            }

            if (_nativeSubscription == null)
            {
                _running = false;
                Faulted?.Invoke(this, "The source does not have a native mono/stereo stream yet.");
                return;
            }

            for (int i = 0; i < _nativeProcessors.Length; i++)
            {
                (_nativeProcessors[i] as INativeProcessor)?.
                    ConfigureNative(pumpRate, pumpChannels);
            }

            Ruse.App.Diagnostics.AppLog.Info(
                $"Output '{Title}': native passthrough {pumpRate} Hz, " +
                $"source {_nativeSource.Channels}ch, endpoint {pumpChannels}ch, " +
                $"processors={_nativeProcessors.Length}, recorder={IsFileRecorder}.");

            int nativeBlockFrames = Math.Max(1, (int)Math.Round(pumpRate * 0.005));
            int nativeScratch = nativeBlockFrames * Math.Max(1, _nativeChannels);
            if (_nativeScratch.Length < nativeScratch)
            {
                _nativeScratch = new float[nativeScratch];
            }

            _nativeFaultReported = false;
            _nativeClipGuard.ConfigureSampleRate(pumpRate);
            _nativeClipGuard.SetLookahead(Math.Clamp(
                (int)Math.Round(ClipGuardLookaheadFrames * pumpRate / 48000.0), 1, 256));
            _nativeClipGuard.Reset();
            _nativeDriftResampler.Reset();
            _nativeModeCrossfade.Reset();
            _nativeLastRawLeft = 0f;
            _nativeLastRawRight = 0f;
            _nativeDriftActive = false;
        }

        _outputSampleRate = IsFileRecorder ? recordRate : pumpRate;
        _stopRequested = false;
        Underruns = 0;
        NativeSkippedFrames = 0;
        Interlocked.Exchange(ref _directTrimEvents, 0);
        Interlocked.Exchange(ref _directTrimmedFrames, 0);
        Interlocked.Exchange(ref _engineSubmittedFrames, 0);
        Interlocked.Exchange(ref _recorderPumpBlocks, 0);
        Interlocked.Exchange(ref _recorderWaitTicks, 0);
        _outputPpm = 0;
        _outputPpmReady = false;
        _outputPpmWarmup = 0;
        _renderedOnce = false;
        _outputClock.Restart();
        _outputClockFrames = 0;
        _outputClockLastTicks = 0;
        _outputClockPrimed = false;
        _startedAt = Environment.TickCount64;
        _lastUnderrunTick = 0;
        _lastPenaltyDecayTick = 0;
        _lastEngineUnderrunLogTick = 0;
        _endpointStarvedMark = 0;
        _lastEndpointUnderrunTick = 0;
        _endpointUnderrunBurst = 0;
        _latencyDowngrades = 0;
        _latencyPenaltyMs = 0;
        ElasticTargetFrames = 0;
        AdaptiveTargetFrames = 0;
        ElasticVersion = -1;
        ElasticUnderrunMark = 0;
        ElasticShortReadMark = 0;
        ElasticLastAdjust = 0;
        ResetElasticStats();
        ClearEngineAudio();
        if (_testSink == null)
        {
            // Real endpoints start with empty buffers. Ramp the first block in
            // so a route restart cannot step straight from silence to full level.
            _engineFadeIn = AudioEngineConfig.CrossfadeFrames;
        }
        _outputResampler.Reset();
        _clipGuard.Reset();
        _nativeAppliedGain = float.NaN;
        _directOutputGain = float.NaN;
        ClipGuardActive = false;
        _pumpFaultStreak = 0;
        _pumpFaultReported = false;

        try
        {
        if (IsAsioOutput)
        {
            StartAsio();
            return;
        }

        if (IsNetworkOutput)
        {
            _networkSender?.Dispose();
            _networkSender = new NetworkPcmSender(_networkHost, _networkPort);
            _testSink = _networkSender.Send;
            _outputLatencyMs = 0;
        }

        if (IsFileRecorder)
        {
            _lastRecordedSeconds = 0;
            _lastRecordingError = null;
            try
            {
                _recorder = new AudioFileRecorder(
                    _recordingPath!, _recordingFormat, recordRate, recordChannels);
                _recorderSkipFrames = _nativeSource == null && ClipGuardEnabled && !BypassClipGuardForTest
                    ? _clipGuard.LatencySamples
                    : 0;
                _recorderConverter = native || recordRate == AudioEngineConfig.SampleRate
                    ? null
                    : new FormatConverter(2, AudioEngineConfig.SampleRate, recordRate);
                Title = System.IO.Path.GetFileName(_recordingPath!);
            }
            catch (Exception ex)
            {
                _running = false;
                _lastRecordingError = $"Could not open the recording file: {ex.Message}";
                Faulted?.Invoke(this, _lastRecordingError);
                return;
            }
        }
        else if (_testSink == null)
        {
            // The mix is interleaved IEEE float, so the provider must advertise
            // float too — a PCM32 format would reinterpret the float bit patterns
            // as integers and play noise instead of audio.
            WaveFormat format = native && pumpChannels > 2 && _nativeSource is { } multichannelSource
                ? new WaveFormatExtensible(
                    pumpRate,
                    32,
                    pumpChannels,
                    unchecked((int)multichannelSource.ChannelLayout.SpeakerMask))
                : WaveFormat.CreateIeeeFloatWaveFormat(pumpRate, pumpChannels);
            bool direct = DirectGraphOutput && UseGraphEngine && _nativeSource == null;
            IWaveProvider provider;

            if (direct)
            {
                _directMix = new float[8192 * 2];
                _directBytes = new byte[_directMix.Length * sizeof(float)];
                _directProvider = new DirectGraphProvider(this, format);
                provider = _directProvider;
            }
            else
            {
                // Keep only a small cushion so we don't add latency. DiscardOnBufferOverflow
                // makes the render pull fresh audio instead of falling further behind.
                _buffer = new OutputWaveBuffer(format, 80);
                provider = _buffer;
            }

            // Dither is evaluated per read so the setting can change live. It
            // stays a passthrough until the opened endpoint is known to be
            // 16-bit PCM.
            _ditherEligible = false;
            _dither = new TpdfDitherWaveProvider(
                provider,
                () => DitherEnabled && _ditherEligible,
                unchecked((uint)Title.GetHashCode()));
            provider = _dither;

            {
                _wasapiOut = OpenWasapiOutput(provider, ExclusiveMode);
                _wasapiOut.PlaybackStopped += OnPlaybackStopped;

                // The device format is authoritative after Init. Standard
                // shared mode reports the source format in OutputWaveFormat,
                // so use the mix format there; exclusive/low-latency paths
                // report the actual stream format.
                WaveFormat endpointFormat;
                try
                {
                    endpointFormat = (_exclusiveStream || _wasapiOut.LowLatencyActive)
                        ? _wasapiOut.OutputWaveFormat
                        : _wasapiOut.DeviceMixFormat;
                }
                catch
                {
                    endpointFormat = _wasapiOut.OutputWaveFormat;
                }

                _ditherEligible = TpdfDitherWaveProvider.IsSixteenBitPcm(endpointFormat);
                if (DitherEnabled && _ditherEligible)
                {
                    Ruse.App.Diagnostics.AppLog.Info(
                        $"Output '{Title}': TPDF dither active for 16-bit output.");
                }

                // These reflect what the engine actually granted, so read them only
                // after Init — before that they report the requested defaults.
                if (!_wasapiOut.LowLatencyActive &&
                    _wasapiOut.LowLatencyUnavailableReason is { Length: > 0 } reason)
                {
                    Ruse.App.Diagnostics.AppLog.Info(
                        $"Output '{Title}': low latency unavailable ({reason}); using standard shared mode.");
                }

                _lowLatency = _wasapiOut.LowLatencyActive;
                _outputLatencyMs = _wasapiOut.LatencyMilliseconds > 0 ? _wasapiOut.LatencyMilliseconds : 5;
                int actualRate = _wasapiOut.OutputWaveFormat.SampleRate > 0
                    ? _wasapiOut.OutputWaveFormat.SampleRate
                    : pumpRate;
                int mixRate = 0;
                try
                {
                    mixRate = _wasapiOut.DeviceMixFormat.SampleRate;
                }
                catch
                {
                }

                // In standard shared mode NAudio reports the source format as
                // OutputWaveFormat even when Windows resamples to the endpoint
                // mix. Report the real endpoint rate and whether Ruse is being
                // resampled instead of claiming 48 kHz.
                _endpointResampling =
                    !_lowLatency &&
                    !_exclusiveStream &&
                    mixRate > 0 &&
                    mixRate != actualRate;
                _outputSampleRate = _endpointResampling ? mixRate : actualRate;

                if (native &&
                    (_wasapiOut.OutputWaveFormat.SampleRate != pumpRate ||
                     _wasapiOut.OutputWaveFormat.Channels != pumpChannels))
                {
                    Faulted?.Invoke(this,
                        $"The device opened at {_wasapiOut.OutputWaveFormat.SampleRate} Hz / " +
                        $"{_wasapiOut.OutputWaveFormat.Channels} channels instead of " +
                        $"{pumpRate} Hz / {pumpChannels} channels; native passthrough would be converted.");
                    ResetFailedStart();
                    return;
                }

                if (native && !_exclusiveStream)
                {
                    int deviceChannels = 0;
                    uint deviceMask = 0;
                    try
                    {
                        deviceChannels = _wasapiOut.DeviceMixFormat.Channels;
                        deviceMask = AudioChannelLayout.ChannelMaskOf(_wasapiOut.DeviceMixFormat);
                    }
                    catch
                    {
                    }

                    if (deviceChannels > 0 && deviceChannels != pumpChannels)
                    {
                        Faulted?.Invoke(this,
                            $"The device mix has {deviceChannels} channels; native passthrough " +
                            $"needs {pumpChannels} and would be downmixed.");
                        ResetFailedStart();
                        return;
                    }

                    if (pumpChannels > 2 && deviceMask != 0 &&
                        _nativeSource is { } layoutSource &&
                        deviceMask != layoutSource.ChannelLayout.SpeakerMask)
                    {
                        Faulted?.Invoke(this,
                            "The device mix speaker layout does not match the source; " +
                            "native passthrough would reorder channels.");
                        ResetFailedStart();
                        return;
                    }
                }

                if (direct)
                {
                    // The callback consumes one endpoint period at a time. Keep
                    // at least that much graph audio queued so a 10 ms shared
                    // endpoint is not short-read by a 5 ms block/cushion.
                    int endpointFrames = (int)Math.Ceiling(_outputLatencyMs * pumpRate / 1000.0);
                    MinimumEngineTargetFrames = Math.Max(MinimumEngineTargetFrames, endpointFrames);
                    _running = true;
                    RefreshRoutes();
                    Ruse.App.Diagnostics.AppLog.Info(
                        $"Output '{Title}': direct graph callback at {_outputLatencyMs:0.0} ms endpoint latency, " +
                        $"{MinimumEngineTargetFrames} frame engine floor.");
                    _wasapiOut.Play();
                    return;
                }
                else
                {
                    // The pump refills from the engine in block-sized chunks
                    // but the endpoint consumes in period-sized reads. Keep at
                    // least one reported period in the ring so the pump can
                    // prefill its output buffer even when the elastic ring is
                    // disabled.
                    int endpointFrames = (int)Math.Ceiling(_outputLatencyMs * pumpRate / 1000.0);
                    MinimumEngineTargetFrames = Math.Max(MinimumEngineTargetFrames, endpointFrames);
                }

                _wasapiOut.Play();
            }
        }

        RefreshRoutes();

        _watchdog = AudioThreadWatchdog.Register($"OutputPump-{Title}", TimeSpan.FromSeconds(5),
            () => NotifyStalled("The output pump stopped responding."));
        _running = true;
        _pumpThread = new Thread(() => PumpLoop(pumpRate, pumpChannels))
        {
            IsBackground = true,
            Name = $"OutputPump-{Title}",
            Priority = ThreadPriority.AboveNormal,
        };
        _pumpThread.Start();
        }
        catch
        {
            ResetFailedStart();
            throw;
        }
    }

    private void ResetFailedStart()
    {
        _stopRequested = true;
        _running = false;
        _exclusiveStream = false;
        _dither = null;
        _ditherEligible = false;
        ReleaseAsio();
        var watchdog = _watchdog;
        _watchdog = null;
        watchdog?.Dispose();
        if (IsNetworkOutput)
        {
            _networkSender?.Dispose();
            _networkSender = null;
            _testSink = null;
        }

        var wasapi = _wasapiOut;
        _wasapiOut = null;
        if (wasapi != null)
        {
            wasapi.PlaybackStopped -= OnPlaybackStopped;
            try
            {
                wasapi.Dispose();
            }
            catch
            {
            }
        }
        var buffer = _buffer;
        _buffer = null;
        buffer?.Dispose();
        _directProvider = null;
        _directMix = Array.Empty<float>();
        _directBytes = Array.Empty<byte>();
        var recorder = _recorder;
        _recorder = null;
        _recorderSkipFrames = 0;
        _recorderConverter = null;
        _recorderConverted.Clear();
        recorder?.Dispose();
    }

    public bool Stop()
    {
        if (!_running && _wasapiOut == null && _recorder == null &&
            _pumpThread == null && _asioRunner == null)
        {
            return true;
        }

        _stopRequested = true;
        _running = false;
        _watchdog?.Dispose();
        _watchdog = null;
        ReleaseAsio();
        var pump = _pumpThread;
        if (pump != null && pump != Thread.CurrentThread)
        {
            if (!pump.Join(5000))
            {
                _pumpThread = pump;
                Ruse.App.Diagnostics.AppLog.Warning($"Output '{Title}' pump did not stop in time; keeping its resources.");
                return false;
            }
        }

        _pumpThread = null;

        // Stop the endpoint callback before clearing the buffers it may read.
        var wasapi = _wasapiOut;
        _wasapiOut = null;
        _exclusiveStream = false;
        if (wasapi != null)
        {
            wasapi.PlaybackStopped -= OnPlaybackStopped;
            try
            {
                wasapi.Stop();
                wasapi.Dispose();
            }
            catch
            {
            }
        }

        _nativeSubscription?.Dispose();
        _nativeSubscription = null;
        DisposeRetiredNativeInstances();
        _recorderConverter = null;
        _recorderConverted.Clear();
        ClearEngineAudio();
        _outputResampler.Reset();
        _clipGuard.Reset();
        ClipGuardActive = false;

        if (_recorder != null)
        {
            bool finished = false;
            try
            {
                finished = _recorder.Stop(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                _lastRecordingError = $"Could not finish the recording: {ex.Message}";
            }

            // Read these after Stop: encoders can still fail while flushing
            // their final blocks.
            _lastRecordedSeconds = _recorder.Duration;
            _lastRecordingError = _recorder.LastError ?? _lastRecordingError;

            if (finished)
            {
                _recorder.Dispose();
            }
            else
            {
                Ruse.App.Diagnostics.AppLog.Warning(
                    $"Recorder '{_recorder.Path}' is still finalizing; leaving it running in the background.");
            }

            _recorder = null;
        }

        _networkSender?.Dispose();
        _networkSender = null;
        if (IsNetworkOutput)
        {
            _testSink = null;
        }

        var outputBuffer = _buffer;
        _buffer = null;
        outputBuffer?.Dispose();
        _directProvider = null;
        _meterLevel = 0;
        _meterLevelLeft = 0;
        _meterLevelRight = 0;
        _meterDbLeft = -60f;
        _meterDbRight = -60f;
        return true;
    }

    public void Dispose()
    {
        if (!Stop())
        {
            // Retry teardown in the background instead of leaking the device
            // and routes forever when a driver thread is slow to exit.
            if (Interlocked.Exchange(ref _disposeRetryQueued, 1) == 0)
            {
                ThreadPool.QueueUserWorkItem(_ => RetryDispose());
                Ruse.App.Diagnostics.AppLog.Warning(
                    $"Output '{Title}' pump did not stop; retrying resource teardown in the background.");
            }

            return;
        }

        DisposeResources();
    }

    private void RetryDispose()
    {
        try
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                Thread.Sleep(1000);
                if (Stop())
                {
                    DisposeResources();
                    return;
                }
            }

            Ruse.App.Diagnostics.AppLog.Warning(
                $"Output '{Title}' pump never stopped; its resources remain for this process.");
        }
        finally
        {
            Interlocked.Exchange(ref _disposeRetryQueued, 0);
        }
    }

    private void DisposeResources()
    {
        if (Interlocked.Exchange(ref _resourcesDisposed, 1) != 0)
        {
            return;
        }

        _device?.Dispose();

        // Release every route's copy of the source audio.
        foreach (var route in _routeSnapshot)
        {
            route.Dispose();
        }

        _routeSnapshot = Array.Empty<Route>();
    }

    private void StartAsio()
    {
        string driverName = _asioDriverName!;
        var sink = new AsioOutputSink(this);
        AsioRunner? runner = null;
        try
        {
            runner = AsioRunner.AcquireOutput(driverName, this);
            runner.Faulted += OnAsioFaulted;
            runner.LatencyChanged += OnAsioLatencyChanged;
            AsioStartInfo info = runner.EnsureOutput(sink);
            if (info.SampleRate != AudioEngineConfig.SampleRate)
            {
                throw new InvalidOperationException(
                    $"The ASIO driver opened at {info.SampleRate} Hz; Ruse's graph path requires {AudioEngineConfig.SampleRate} Hz.");
            }

            _asioRunner = runner;
            _asioSink = sink;
            _outputSampleRate = info.SampleRate;
            _outputLatencyMs = Math.Max(info.OutputLatencyFrames, info.FramesPerBuffer) *
                               1000.0 / Math.Max(1, info.SampleRate);
            _lowLatency = true;
            _exclusiveStream = true;
            AlignAsioEngineBlock(info.FramesPerBuffer);

            RefreshRoutes();

            _watchdog = AudioThreadWatchdog.Register(
                $"Asio-{Title}", TimeSpan.FromSeconds(5),
                () => NotifyStalled("The ASIO driver callback stopped responding."));
            _running = true;
            Ruse.App.Diagnostics.AppLog.Info(
                $"Output '{Title}': ASIO '{driverName}' at {info.SampleRate} Hz, " +
                $"{info.FramesPerBuffer} frames ({info.FramesPerBuffer * 1000.0 / Math.Max(1, info.SampleRate):0.00} ms), " +
                $"reported latency in/out {info.InputLatencyFrames}/{info.OutputLatencyFrames} frames, " +
                $"endpoint {_outputLatencyMs:0.00} ms.");
        }
        catch
        {
            if (runner != null)
            {
                runner.Faulted -= OnAsioFaulted;
                runner.LatencyChanged -= OnAsioLatencyChanged;
                runner.ReleaseOutput(this);
            }

            _asioRunner = null;
            _asioSink = null;
            MinimumEngineTargetFrames = 0;
            throw;
        }
    }

    private void ReleaseAsio()
    {
        var runner = Interlocked.Exchange(ref _asioRunner, null);
        _asioSink = null;
        MinimumEngineTargetFrames = 0;
        if (runner == null)
        {
            return;
        }

        runner.Faulted -= OnAsioFaulted;
        runner.LatencyChanged -= OnAsioLatencyChanged;
        runner.ReleaseOutput(this);
    }

    private void OnAsioFaulted(string message)
    {
        if (_stopRequested)
        {
            return;
        }

        _running = false;
        // Drop this node's lease so a retry opens a fresh device instead of
        // reusing a stopped one. The input side keeps the runner alive if it
        // still has a lease.
        ReleaseAsio();
        Ruse.App.Diagnostics.AppLog.Warning($"Output '{Title}': {message}");
        Faulted?.Invoke(this, message);
    }

    private void OnAsioLatencyChanged()
    {
        var runner = _asioRunner;
        if (runner == null)
        {
            return;
        }

        if (runner.SampleRate != AudioEngineConfig.SampleRate)
        {
            NotifyStalled(
                $"The ASIO driver changed to {runner.SampleRate} Hz; Ruse's graph path requires {AudioEngineConfig.SampleRate} Hz.");
            return;
        }

        _outputLatencyMs = Math.Max(runner.OutputLatencyFrames, runner.FramesPerBuffer) *
                           1000.0 / Math.Max(1, runner.SampleRate);

        // A driver reset can change the granted buffer size, which changes the
        // ring target and, if routing start aligned it, the engine block.
        AlignAsioEngineBlock(runner.FramesPerBuffer);
    }

    /// <summary>
    /// Sets the ASIO ring floor and re-aligns/recompiles the engine block when
    /// the driver grants a different size than routing start selected.
    /// </summary>
    private void AlignAsioEngineBlock(int frames)
    {
        int deviceFrames = Math.Max(1, frames);
        int configuredBlock = Math.Max(1, AudioEngineConfig.BlockFrames);
        bool inRange = frames >= AudioEngineConfig.MinBlockFrames &&
                       frames <= AudioEngineConfig.MaxBlockFrames;
        // The automatic profile runs the graph at the driver period. Isolated
        // plugins absorb the process hop with their own handoff depth.
        int targetBlock = AudioEngineConfig.MatchBlockToDevice
            ? deviceFrames
            : AudioEngineConfig.ConfiguredBlockFrames;
        bool shouldAlign = inRange && configuredBlock != targetBlock;
        if (shouldAlign)
        {
            AudioEngineConfig.Configure(
                targetBlock,
                targetBlock,
                AudioEngineConfig.OutputBufferPeriods,
                AudioEngineConfig.OutputBufferManualMs);
            AsioAlignedBlockFrames = targetBlock;
            EngineInvalidate?.Invoke();
            Ruse.App.Diagnostics.AppLog.Info(
                $"Output '{Title}': graph block {configuredBlock} -> {targetBlock} frames " +
                $"(ASIO buffer {frames}).");
        }

        // The callback consumes one device buffer at a time while the graph
        // renderer runs on a separate thread. Keep two device periods of slack
        // plus one producer block so a short system stall drains the ring
        // instead of the endpoint.
        MinimumEngineTargetFrames = Math.Max(
            AsioBufferPolicy.EngineTargetFrames(deviceFrames) + deviceFrames,
            Math.Max(1, AudioEngineConfig.BlockFrames) + deviceFrames * 2);
    }

    /// <summary>Re-evaluates the graph block after a plugin joins or leaves a route.</summary>
    internal void RefreshGraphBlockAlignment()
    {
        if (!IsAsioOutput || !_running || _asioRunner is not { } runner)
        {
            return;
        }

        AlignAsioEngineBlock(runner.FramesPerBuffer);
    }

    private sealed class DirectGraphProvider : IWaveProvider
    {
        private readonly OutputNode _owner;

        public DirectGraphProvider(OutputNode owner, WaveFormat format)
        {
            _owner = owner;
            WaveFormat = format;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            _owner.ReadDirect(buffer.AsSpan(offset, count));
            return count;
        }

        public int Read(Span<byte> buffer)
        {
            _owner.ReadDirect(buffer);
            return buffer.Length;
        }
    }
}
