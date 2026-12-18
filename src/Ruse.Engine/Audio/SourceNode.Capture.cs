using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Ruse.App.Audio;

public sealed partial class SourceNode : IDisposable
{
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

        if (_converter != null &&
            _sourceSampleRate > 0 &&
            _converter.TargetRate != AudioEngineConfig.SampleRate)
        {
            _converter = new FormatConverter(_sourceChannels, _sourceSampleRate);
            _converter.PrepareResampler();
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
        _driftPpm = 0;
        _driftWindows = 0;
        _driftReady = false;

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
            case AsioCapture ac:
                ac.RecordingStopped += OnCaptureStopped;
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
            case AsioCapture ac:
                ac.RecordingStopped -= OnCaptureStopped;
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

    internal void ApplyCaptureBufferPolicy(
        double packetMs,
        bool timestamped = false,
        bool processLoopback = false)
    {
        if (AudioEngineConfig.ManualCaptureBuffer)
        {
            // A target below one capture packet makes the consumer drain the
            // ring before the next packet arrives, which produces a fade-out
            // and fade-in on every packet. Timestamped endpoints can use a
            // smaller headroom because gaps and duplicates are detected
            // explicitly; untimestamped captures keep the older 50% margin.
            double floor = CaptureFloorMs(packetMs, timestamped, processLoopback);
            double configured = AudioEngineConfig.CaptureBufferMs;
            CaptureBufferMs = Math.Clamp(Math.Max(configured, floor), 5, 60);
            if (CaptureBufferMs > configured)
            {
                Ruse.App.Diagnostics.AppLog.Info(
                    $"Capture buffer for '{Title}' raised from {configured:0.#} ms to " +
                    $"{CaptureBufferMs:0.#} ms to cover one {packetMs:0.#} ms packet.");
            }
            return;
        }

        // Auto keeps one full packet plus a smaller cushion. Timestamped
        // captures no longer need a full second packet just to discover a
        // discontinuity; the endpoint's QPC/device positions identify it.
        double target = Math.Ceiling(Math.Max(3.0, packetMs) * (timestamped ? 1.5 : 2.0));
        if (processLoopback)
        {
            // Process loopback bursts are less regular than a device packet
            // stream. Two packets plus a block gives the consumer a full
            // scheduling window instead of fading on every late packet.
            target = Math.Max(target, 30.0);
        }
        CaptureBufferMs = Math.Clamp(
            Math.Max(target, CaptureFloorMs(packetMs, timestamped, processLoopback)),
            timestamped ? 8.0 : 10.0,
            60.0);
    }

    internal static double CaptureFloorMs(
        double packetMs,
        bool timestamped = false,
        bool processLoopback = false)
    {
        double packet = Math.Max(3.0, packetMs);
        double blockMs = AudioEngineConfig.BlockFrames * 1000.0 /
            Math.Max(1, AudioEngineConfig.SampleRate);
        if (processLoopback)
        {
            // Two process-loopback packets plus one graph block. A single
            // 10 ms packet leaves no margin for the render thread's wake-up
            // and produces periodic clicks on real app audio.
            return Math.Clamp((packet * 2.0) + blockMs + 5.0, 20.0, 60.0);
        }

        // Cover one packet plus one graph block. Timestamped endpoints use a
        // 35% scheduling margin instead of 50%; untimestamped captures keep
        // the more conservative margin.
        double headroom = timestamped ? 1.35 : 1.5;
        return Math.Ceiling(Math.Max(packet * headroom, packet + blockMs));
    }

    /// <summary>
    /// ASIO input and output share the driver clock, so the jitter buffer only
    /// has to cover the feeder wake interval and one driver block. The WASAPI
    /// 10 ms floor would add most of the budget back.
    /// </summary>
    private void ApplyAsioCapturePolicy(double packetMs)
    {
        if (AudioEngineConfig.ManualCaptureBuffer)
        {
            double floor = CaptureFloorMs(packetMs);
            double configured = AudioEngineConfig.CaptureBufferMs;
            CaptureBufferMs = Math.Clamp(Math.Max(configured, floor), 2, 30);
            if (CaptureBufferMs > configured)
            {
                Ruse.App.Diagnostics.AppLog.Info(
                    $"ASIO capture buffer for '{Title}' raised from {configured:0.#} ms to " +
                    $"{CaptureBufferMs:0.#} ms to cover one {packetMs:0.#} ms packet.");
            }
            return;
        }

        double target = Math.Ceiling(Math.Max(2.0, packetMs)) + 1.0;
        CaptureBufferMs = Math.Clamp(target, 3.0, 10.0);
    }

    private void StartApplicationCapture()
    {
        if (!ProcessLoopbackCapture.IsSupported)
        {
            throw new PlatformNotSupportedException("Per-application capture requires Windows 11 or Windows Server 2022.");
        }

        ApplyCaptureBufferPolicy(10.0, timestamped: true, processLoopback: true);
        var capture = new ProcessLoopbackCapture(ProcessId!.Value);

        // The endpoint format is only known once the capture thread has
        // initialized; graph-rate 32-bit PCM is the provisional assumption and
        // is corrected on the first packet. It has to be in place before the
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
        if (AsioIds.IsAsio(DeviceId))
        {
            var asio = new AsioCapture(AsioIds.NameFromId(DeviceId!), DeviceId!);
            ApplyAsioCapturePolicy(asio.LatencyMilliseconds);
            SetSourceFormat(asio.WaveFormat.Channels, asio.WaveFormat.SampleRate,
                isFloat: true, bitsPerSample: 32,
                channelMask: 0, preferDiscreteLayout: true);
            asio.DataAvailable += OnDataAvailable;
            WireStopEvents(asio);
            _capture = asio;
            try
            {
                asio.Start();
            }
            catch
            {
                _capture = null;
                asio.DataAvailable -= OnDataAvailable;
                UnwireStopEvents(asio);
                asio.Dispose();
                throw;
            }

            return;
        }

        var capture = new DeviceCapture(DeviceId!);
        ApplyCaptureBufferPolicy(
            capture.LowLatencyActive && capture.LatencyMilliseconds > 0
                ? capture.LatencyMilliseconds
                : 10.0,
            timestamped: true);
        SetSourceFormat(capture.WaveFormat.Channels, capture.WaveFormat.SampleRate,
            isFloat: IsFloatFormat(capture.WaveFormat),
            bitsPerSample: capture.WaveFormat.BitsPerSample,
            channelMask: AudioChannelLayout.ChannelMaskOf(capture.WaveFormat),
            preferDiscreteLayout: true);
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
        ApplyCaptureBufferPolicy(10.0);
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

        var capture = new AudioFileCapture(FilePath, FileLoop, FileSpeed, _fileStartTimestamp)
        {
            PitchSemitones = FilePitchSemitones,
            TapeMode = FileTapeMode,
        };
        _fileStartTimestamp = 0;
        _fileDurationSeconds = capture.DurationSeconds;
        SetSourceFormat(capture.WaveFormat.Channels, capture.WaveFormat.SampleRate,
            bitsPerSample: capture.WaveFormat.BitsPerSample,
            channelMask: capture.ChannelMask,
            preferDiscreteLayout: capture.IsDirectOut);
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

                ApplyCaptureBufferPolicy(bufferMs, timestamped: true);
                _loopbackBuffer = new byte[Math.Max(16384, capture.WaveFormat.AverageBytesPerSecond / 5)];
                SetSourceFormat(capture.WaveFormat.Channels, capture.WaveFormat.SampleRate,
                    isFloat: IsFloatFormat(capture.WaveFormat),
                    bitsPerSample: capture.WaveFormat.BitsPerSample,
                    channelMask: AudioChannelLayout.ChannelMaskOf(capture.WaveFormat),
                    preferDiscreteLayout: false);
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

        _loopbackArgs.Set(
            _loopbackBuffer,
            buffer.Length,
            (flags & AudioClientBufferFlags.DataDiscontinuity) != 0,
            devicePosition,
            qpcPosition,
            qpcPosition > 0);
        OnDataAvailable(this, _loopbackArgs);
    }

    internal static bool IsFloatFormat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat ||
        (format is WaveFormatExtensible extensible &&
         extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);

    private void SetSourceFormat(
        int channels,
        int sampleRate,
        bool isFloat = true,
        int bitsPerSample = 0,
        uint channelMask = 0,
        bool preferDiscreteLayout = false)
    {
        AudioChannelLayout layout = AudioChannelLayout.Resolve(
            channels,
            channelMask,
            preferDiscreteLayout);
        bool formatChanged =
            channels != _sourceChannels ||
            sampleRate != _sourceSampleRate ||
            channelMask != _sourceChannelMask ||
            preferDiscreteLayout != _sourcePreferDiscrete;
        _sourceChannels = channels;
        _sourceSampleRate = sampleRate;
        _sourceChannelMask = channelMask;
        _sourcePreferDiscrete = preferDiscreteLayout;
        _channelLayout = layout;
        _sourceIsFloat = isFloat;
        _sourceBitsPerSample = bitsPerSample > 0 ? bitsPerSample : isFloat ? 32 : 16;
        // Reuse the converter when only the sample interpretation changes.
        // Process loopback often reports the same 48 kHz stereo format on its
        // first packet, and rebuilding the resampler there allocates on the
        // capture callback.
        if (_converter == null ||
            formatChanged ||
            _converter.TargetRate != AudioEngineConfig.SampleRate)
        {
            var converter = new FormatConverter(
                channels,
                sampleRate,
                AudioEngineConfig.SampleRate,
                FormatConverterQuality.Auto,
                layout,
                ResolveChannelMode(),
                _channelPair,
                _monoChannel,
                _includeLfe);
            converter.PrepareResampler();
            if (_driftReady)
            {
                double outputPpm = double.IsNaN(_outputClockPpm) ? 0.0 : _outputClockPpm;
                converter.SetDriftPpm(Math.Clamp(
                    _driftPpm - outputPpm + _servo.Ppm, -500.0, 500.0));
            }

            _converter = converter;
        }
        _driftFrames = 0;
        // Start the drift window on the first delivered packet, not now: the
        // time between format setup and capture startup would otherwise be
        // counted as missing audio and read as a large false clock error.
        _driftLastTicks = 0;
        _driftLastPacketTicks = 0;
        _timestampDrift.Reset();
        _timestampDisabledLogged = false;
        _driftPpm = 0;
        _driftWindows = 0;
        _driftReady = false;
        ResetCaptureServo();
        if (formatChanged)
        {
            // One-time format repair (mainly the first process-loopback
            // packet). The packet path never reaches this once the format
            // matches, so it does not allocate per packet.
            InvalidateNativeSubscriptions();
        }
    }

    public static bool MeasureAllocations { get; set; }

    private void OnDataAvailable(object? sender, AudioPacketEventArgs e)
    {
        if (!MeasureAllocations)
        {
            DecodeSafely(sender, e);
            return;
        }

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            DecodeSafely(sender, e);
        }
        finally
        {
            CaptureAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        }
    }

    private void DecodeSafely(object? sender, AudioPacketEventArgs e)
    {
        try
        {
            Decode(sender, e);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A malformed/oversized packet or a transient format change must
            // not kill the capture thread. Report once and drop this packet.
            AudioFaultLog.ReportWarning(
                "A capture packet could not be decoded; the packet was dropped.");
        }
    }

    private void MarkCaptureDiscontinuity()
    {
        var subscriptions = Volatile.Read(ref _subscriptionSnapshot);
        for (int i = 0; i < subscriptions.Length; i++)
        {
            subscriptions[i].RequestFadeIn();
        }

        var native = Volatile.Read(ref _nativeSnapshot);
        for (int i = 0; i < native.Length; i++)
        {
            native[i].RequestFadeIn();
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
                bitsPerSample: plc.WaveFormat.BitsPerSample,
                channelMask: AudioChannelLayout.ChannelMaskOf(plc.WaveFormat),
                preferDiscreteLayout: false);
        }

        if (_converter == null)
        {
            return;
        }

        int bytesPerFrame = Math.Max(1, _sourceChannels) *
            Math.Max(1, _sourceBitsPerSample / 8);
        int totalFrames = e.BytesRecorded / bytesPerFrame;
        CapturePacketTiming timing = UpdateClockDrift(totalFrames, e);
        if (timing == CapturePacketTiming.Duplicate)
        {
            return;
        }

        // Process-loopback endpoints leave the device position static and
        // attach jittery QPC timestamps. A timestamp "gap" there is not proof
        // that samples are missing; fading every jittery packet produces
        // periodic clicks. Keep the explicit WASAPI discontinuity flag and
        // leave timestamp gaps to endpoint captures that have real positions.
        bool processLoopback = sender is ProcessLoopbackCapture;
        if (e.Discontinuity ||
            (!processLoopback && timing is CapturePacketTiming.Gap or CapturePacketTiming.Reset))
        {
            MarkCaptureDiscontinuity();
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
            float gateAlpha = Math.Clamp(
                1f - MathF.Exp(-1f / (0.002f * AudioEngineConfig.SampleRate)), 0.0001f, 0.5f);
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

        // Steer the capture ring with the same resampler that tracks the
        // clock; it runs here on the capture thread after the packet landed.
        UpdateCaptureServo();
    }
}
