using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Ruse.App.Audio;

public sealed partial class OutputNode : IDisposable
{
    private void PumpLoop(int sampleRate, int channels)
    {
        using var mmcss = MmcssScope.Enter(priority: AvrtPriority.Critical);
        bool native = _nativeSource != null;
        int framesPerChunk = native
            ? Math.Max(1, (int)Math.Round(sampleRate * 0.005))
            : AudioEngineConfig.BlockFrames;
        var mix = new float[framesPerChunk * channels];
        var temp = new float[framesPerChunk * channels];
        var byteBuffer = new byte[mix.Length * 4];

        if (_recorder != null)
        {
            // A file has no clock of its own, so produce one block per
            // elapsed block interval. Writing faster would only run the graph
            // ahead of the live sources. Keep the 1 ms timer here as well: the
            // recorder path returns before the device path's TimeBeginPeriod,
            // and a 15.6 ms Sleep quantum made a clock-following recorder fall
            // ~4% behind the graph producer.
            TimeBeginPeriod(1);
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                long produced = 0;
                while (_running)
                {
                    _watchdog?.Beat();
                    long due = (long)(clock.Elapsed.TotalSeconds * sampleRate);
                    if (produced < due)
                    {
                        if (FollowGraphClock)
                        {
                            // A direct or ASIO callback owns the graph clock. Wait
                            // for it to submit this block instead of writing
                            // silence because our independent clock ran slightly
                            // ahead. The wait is bounded so a stopped producer
                            // cannot stall the recorder forever.
                            WaitForEngineBlock(framesPerChunk, 50);
                        }

                        RenderChunkSafely(mix, temp, byteBuffer, channels);
                        Interlocked.Increment(ref _recorderPumpBlocks);
                        produced += framesPerChunk;
                    }
                    else
                    {
                        Thread.Sleep(1);
                    }
                }
            }
            finally
            {
                TimeEndPeriod(1);
            }

            return;
        }

        if (_testSink != null)
        {
            if (PaceRealTime)
            {
                // Diagnostic path: produce exactly real-time audio so capture
                // timing is exercised the same way the device path does.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                long produced = 0;
                while (_running)
                {
                    _watchdog?.Beat();
                    long due = (long)(clock.Elapsed.TotalSeconds * sampleRate);
                    if (produced < due)
                    {
                        RenderChunkSafely(mix, temp, byteBuffer, channels);
                        produced += framesPerChunk;
                    }
                    else
                    {
                        Thread.Sleep(1);
                    }
                }

                return;
            }

            if (UnpacedTestSink)
            {
                while (_running)
                {
                    _watchdog?.Beat();
                    RenderChunkSafely(mix, temp, byteBuffer, channels);
                }

                return;
            }

            while (_running)
            {
                _watchdog?.Beat();
                RenderChunkSafely(mix, temp, byteBuffer, channels);
                Thread.Sleep(3);
            }

            return;
        }


        // Drive production from what the device has actually consumed: top the
        // render buffer up to a small target instead of pushing on a fixed
        // cadence. This keeps us locked to real time, so capture is never read
        // faster than it is produced (a fixed 5 ms chunk per 3 ms sleep drained
        // the source ring buffer and left the output silent).
        TimeBeginPeriod(1);
        using var timer = HighResolutionTimer.TryCreate();
        try
        {
            while (_running)
            {
                _watchdog?.Beat();
                var buffer = _buffer;
                if (buffer != null)
                {
                    long starved = buffer.StarvedReads;
                    if (starved > _endpointStarvedMark)
                    {
                        _endpointStarvedMark = starved;
                        RegisterEndpointUnderrun();
                    }
                }

                if (buffer != null && buffer.BufferedDuration.TotalMilliseconds < RenderTargetBufferMs)
                {
                    if (_renderedOnce && buffer.BufferedBytes == 0)
                    {
                        Underruns++;
                    }

                    RenderChunkSafely(mix, temp, byteBuffer, channels);
                    _renderedOnce = true;
                }
                else
                {
                    if (buffer != null)
                    {
                        // The endpoint drains the queue on its own thread, so
                        // wait for real consumption instead of polling around
                        // the cushion target (Sleep(0) here used to peg a core
                        // whenever the queue hovered at its target).
                        int waitMs = (int)Math.Clamp(
                            Math.Ceiling(buffer.BufferedDuration.TotalMilliseconds - RenderTargetBufferMs),
                            1, 8);
                        if (buffer.WaitForConsumption(waitMs))
                        {
                            continue;
                        }
                    }

                    double waitMsFallback = buffer == null
                        ? 1.0
                        : buffer.BufferedDuration.TotalMilliseconds - RenderTargetBufferMs - 0.5;
                    long waitTicks = (long)(Math.Max(0.0, waitMsFallback) *
                        System.Diagnostics.Stopwatch.Frequency / 1000.0);
                    if (waitTicks > 0 && timer != null && timer.Wait(waitTicks))
                    {
                        continue;
                    }

                    Thread.Sleep(1);
                }
            }
        }
        finally
        {
            TimeEndPeriod(1);
        }
    }

    public bool PaceRealTime { get; set; }

    /// <summary>Runs a test sink as fast as the mixer can produce blocks.</summary>
    internal bool UnpacedTestSink { get; set; }

    /// <summary>Frames that had to be silence-padded because the source underran.</summary>
    public long StartedAt => _startedAt;
    public long ShortReadFrames { get; private set; }

    /// <summary>Times the device buffer was empty when the pump wanted to refill it.</summary>
    public long Underruns { get; private set; }

    private bool _renderedOnce;
    private readonly System.Diagnostics.Stopwatch _outputClock = new();
    private double _outputPpm;
    private bool _outputPpmReady;
    private long _outputClockFrames;
    private long _outputClockLastTicks;
    private bool _outputClockPrimed;
    private int _outputPpmWarmup;

    // Device-clock estimator (WasapiPlayer.GetPosition is driven by IAudioClock).
    // Samples are timestamped against QPC and fitted over a long window so one
    // callback's quantisation cannot move the estimate by hundreds of ppm.
    private const double ClockSampleIntervalSeconds = 0.25;
    private readonly DeviceClockEstimator _deviceClock = new();
    private long _clockLastSampleTicks;
    private int _clockStreamRate = 48000;
    private int _clockBlockAlign = 8;
    private long _startedAt;
    private long _lastUnderrunTick;
    private long _lastPenaltyDecayTick;
    private long _lastEngineUnderrunLogTick;
    private long _endpointStarvedMark;
    private long _lastEndpointUnderrunTick;
    private int _endpointUnderrunBurst;
    private int _latencyDowngrades;
    private double _latencyPenaltyMs;

    /// <summary>Bytes allocated by the render thread while mixing (diagnostics).</summary>
    public long RenderAllocatedBytes { get; private set; }

    private long _directTrimEvents;
    private long _directTrimmedFrames;
    private long _recorderPumpBlocks;
    private long _recorderWaitTicks;

    /// <summary>Blocks drained by the recorder pump (diagnostics).</summary>
    public long RecorderPumpBlocks => Interlocked.Read(ref _recorderPumpBlocks);

    /// <summary>Time a clock-following recorder waited for graph data (diagnostics).</summary>
    public double RecorderWaitMs => Interlocked.Read(ref _recorderWaitTicks) * 1000.0 /
        System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Number of times the direct consumer dropped old engine audio.</summary>
    public long DirectTrimEvents => Interlocked.Read(ref _directTrimEvents);

    /// <summary>Frames dropped by the direct consumer to bound its engine ring.</summary>
    public long DirectTrimmedFrames => Interlocked.Read(ref _directTrimmedFrames);

    public static bool MeasureAllocations { get; set; }

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uPeriod);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uPeriod);

    /// <summary>Mixes and emits one pump chunk.</summary>
    internal void RenderOrDrainChunk(float[] mix, float[] temp, byte[] byteBuffer, int channels)
    {
        if (_nativeSource != null)
        {
            RenderNativeChunk(mix, byteBuffer, channels);
            return;
        }

        if (UseGraphEngine)
        {
            DrainEngineChunk(mix, byteBuffer, channels);
            return;
        }

        RenderChunk(mix, temp, byteBuffer, channels);
    }

    /// <summary>
    /// Waits briefly for the graph producer to submit a full block. Used by a
    /// clock-following recorder so a real-time producer can own the cadence.
    /// </summary>
    private void WaitForEngineBlock(int frames, int timeoutMs)
    {
        if (frames <= 0)
        {
            return;
        }

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        long until = Environment.TickCount64 + Math.Max(1, timeoutMs);
        try
        {
            while (_running && _engineBuffer.AvailableToRead / 2 < frames)
            {
                if (Environment.TickCount64 >= until)
                {
                    return;
                }

                Thread.Sleep(1);
            }
        }
        finally
        {
            Interlocked.Add(ref _recorderWaitTicks,
                System.Diagnostics.Stopwatch.GetTimestamp() - start);
        }
    }

    /// <summary>
    /// Renders one block for the pump. A failing effect or device must silence
    /// this block, not kill the pump thread (and with it the whole process).
    /// </summary>
    private void RenderChunkSafely(float[] mix, float[] temp, byte[] byteBuffer, int channels)
    {
        try
        {
            RenderOrDrainChunk(mix, temp, byteBuffer, channels);
            _pumpFaultStreak = 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AudioFaultLog.ReportOutputPumpFault(Title, ex);
            Array.Clear(mix, 0, mix.Length);
            WriteSilence(mix, byteBuffer, channels);

            if (++_pumpFaultStreak >= 50 && !_pumpFaultReported)
            {
                _pumpFaultReported = true;
                _stopRequested = true;
                _running = false;
                Faulted?.Invoke(this, "The output pump hit repeated errors and was stopped.");
            }
        }
    }

    private void FadeUnderrun(float[] buffer, int read, int channels)
    {
        int fadeFrames = AudioEngineConfig.CrossfadeFrames;
        int frames = buffer.Length / Math.Max(1, channels);
        int readFrames = read / Math.Max(1, channels);
        int missing = Math.Max(0, frames - readFrames);
        int fade = Math.Min(missing, fadeFrames);
        float lastLeft = readFrames > 0
            ? buffer[(readFrames - 1) * channels]
            : _engineLastLeft;
        float lastRight = channels > 1
            ? (readFrames > 0 ? buffer[((readFrames - 1) * channels) + 1] : _engineLastRight)
            : lastLeft;
        for (int frame = 0; frame < fade; frame++)
        {
            float t = 1f - ((frame + 1) / (float)Math.Max(1, fade));
            int index = (readFrames + frame) * channels;
            buffer[index] = lastLeft * t;
            if (channels > 1)
            {
                buffer[index + 1] = lastRight * t;
            }
        }

        int clearStart = (readFrames + fade) * channels;
        Array.Clear(buffer, clearStart, buffer.Length - clearStart);
        _engineLastLeft = 0f;
        _engineLastRight = 0f;
        _engineFadeIn = AudioEngineConfig.CrossfadeFrames;
    }
    private void WriteSilence(float[] mix, byte[] byteBuffer, int channels)
    {
        if (_recorder != null || _testSink != null || _buffer == null)
        {
            return;
        }

        try
        {
            Buffer.BlockCopy(mix, 0, byteBuffer, 0, byteBuffer.Length);
            _buffer.Write(byteBuffer, 0, byteBuffer.Length);
            BytesWritten += byteBuffer.Length;
            ReportOutputClock(byteBuffer.Length, channels);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The device path is already failing; keep the pump alive and retry.
        }
    }

    /// <summary>Copies native-rate source audio straight to the endpoint.</summary>
    private void DrainEngineChunk(float[] mix, byte[] byteBuffer, int channels)
    {
        int crossfadeFrames = AudioEngineConfig.CrossfadeFrames;
        if (_engineTrimFade > crossfadeFrames)
        {
            _engineTrimFade = crossfadeFrames;
        }

        if (_engineFadeIn > crossfadeFrames)
        {
            _engineFadeIn = crossfadeFrames;
        }

        int availableFrames = _engineBuffer.AvailableToRead / 2;
        int maxFrames = AudioEngineConfig.SampleRate * MaxEngineLatencyMs / 1000;
        if (!IsFileRecorder && availableFrames > maxFrames)
        {
            int keepFrames = AudioEngineConfig.SampleRate * TrimEngineLatencyMs / 1000;
            int dropped = _engineBuffer.Skip((availableFrames - keepFrames) * 2) / 2;
            if (dropped > 0)
            {
                _engineTrimFade = crossfadeFrames;
            }
        }

        if (TryGetFanOutRatio(out double fanOutRatio))
        {
            int produced = _outputResampler.Process(
                _engineBuffer, mix, channels, fanOutRatio);
            int frames = mix.Length / Math.Max(1, channels);
            if (produced < frames)
            {
                if (_renderedOnce)
                {
                    Underruns++;
                    RegisterUnderrun();
                }

                ShortReadFrames += frames - produced;
            }

            _renderedOnce = true;
            WriteSink(mix, byteBuffer, channels);

            var resamplerWake = _engineWake;
            if (resamplerWake != null)
            {
                try
                {
                    resamplerWake();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            return;
        }
        int read = _engineBuffer.Read(mix);
        bool shortRead = read < mix.Length;

        if (_engineTrimFade > 0 && read >= channels)
        {
            int frames = read / channels;
            int fade = Math.Min(frames, _engineTrimFade);
            for (int frame = 0; frame < fade; frame++)
            {
                float t = 1f - ((_engineTrimFade - frame) / (float)crossfadeFrames);
                int index = frame * channels;
                mix[index] = _engineLastLeft + ((mix[index] - _engineLastLeft) * t);
                if (channels > 1)
                {
                    mix[index + 1] = _engineLastRight + ((mix[index + 1] - _engineLastRight) * t);
                }
            }

            _engineTrimFade -= fade;
        }

        // Fade in a block that follows a starvation (or the first block after a
        // route start) before the new short-read handling sets a new fade.
        if (_engineFadeIn > 0 && read >= channels)
        {
            int readFrames = read / channels;
            int fade = Math.Min(readFrames, _engineFadeIn);
            for (int frame = 0; frame < fade; frame++)
            {
                float t = 1f - ((_engineFadeIn - frame) / (float)crossfadeFrames);
                int index = frame * channels;
                mix[index] = _engineLastLeft + ((mix[index] - _engineLastLeft) * t);
                if (channels > 1)
                {
                    mix[index + 1] = _engineLastRight + ((mix[index + 1] - _engineLastRight) * t);
                }
            }

            _engineFadeIn -= fade;
        }

        if (shortRead)
        {
            FadeUnderrun(mix, read, channels);
            if (_renderedOnce)
            {
                Underruns++;
                RegisterUnderrun();
            }

            ShortReadFrames += (mix.Length - read) / channels;
        }

        if (!shortRead && read >= channels)
        {
            _engineLastLeft = mix[read - channels];
            _engineLastRight = channels > 1 ? mix[read - 1] : _engineLastLeft;
        }

        _renderedOnce = true;
        WriteSink(mix, byteBuffer, channels);

        var wake = _engineWake;
        if (wake != null)
        {
            try
            {
                wake();
            }
            catch (ObjectDisposedException)
            {
                // The engine was disposed while this pump was finishing.
            }
        }
    }

    private void ReadDirect(Span<byte> destination)
    {
        int frameBytes = sizeof(float) * 2;
        int frames = destination.Length / frameBytes;
        if (frames <= 0 || _directMix.Length < frames * 2)
        {
            destination.Clear();
            return;
        }

        // The endpoint can ask for more than its reported period (for example
        // two shared-mode periods). Keep the graph ring at least this large so
        // a direct callback cannot short-read immediately after startup.
        if (frames > MinimumEngineTargetFrames)
        {
            MinimumEngineTargetFrames = frames;
        }

        try
        {
            FillDirectMix(frames);
            int bytes = frames * frameBytes;
            Buffer.BlockCopy(_directMix, 0, _directBytes, 0, bytes);
            _directBytes.AsSpan(0, bytes).CopyTo(destination[..bytes]);
            if (destination.Length > bytes)
            {
                destination[bytes..].Clear();
            }

            BytesWritten += bytes;
            ReportOutputClock(bytes, 2);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            destination.Clear();
            ThreadPool.QueueUserWorkItem(_ =>
                Ruse.App.Diagnostics.AppLog.Warning(
                    $"Output '{Title}' direct callback failed: {ex.Message}"));
        }
    }

    /// <summary>Pre-sizes direct scratch before a callback can run.</summary>
    internal void PrepareDirectMix(int frames)
    {
        int needed = Math.Max(1, frames) * 2;
        if (_directMix.Length < needed)
        {
            _directMix = new float[needed];
        }
    }

    /// <summary>
    /// Renders directly into an interleaved stereo float span for an ASIO
    /// callback. Mirrors <see cref="ReadDirect"/>: same fades, trim, underrun
    /// accounting and engine wake, without the byte copy in between.
    /// </summary>
    internal void ReadDirectInto(Span<float> destination)
    {
        int frames = destination.Length / 2;
        if (frames <= 0)
        {
            destination.Clear();
            return;
        }

        if (_directMix.Length < frames * 2)
        {
            _directMix = new float[frames * 2];
        }

        try
        {
            _watchdog?.Beat();
            FillDirectMix(frames);
            _directMix.AsSpan(0, frames * 2).CopyTo(destination);
            BytesWritten += frames * 2 * sizeof(float);
            ReportOutputClock(frames * 2 * sizeof(float), 2);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            destination.Clear();
            ThreadPool.QueueUserWorkItem(_ =>
                Ruse.App.Diagnostics.AppLog.Warning(
                    $"Output '{Title}' ASIO callback failed: {ex.Message}"));
        }
    }

    private bool ShouldCountUnderrun() =>
        _renderedOnce || Environment.TickCount64 - _startedAt >= StartupUnderrunGraceMs;

    private long _lastAsioCallbackTicks;
    private long _lastAsioGapLogTicks;

    /// <summary>
    /// Records the spacing between driver callbacks. A gap here means the
    /// driver or USB stack stalled, not the graph renderer.
    /// </summary>
    private void NoteAsioCallbackSpacing()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long previous = Interlocked.Exchange(ref _lastAsioCallbackTicks, now);
        if (previous == 0)
        {
            return;
        }

        double gapMs = (now - previous) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (gapMs <= 4.0)
        {
            return;
        }

        long stamp = Environment.TickCount64;
        if (stamp - Interlocked.Read(ref _lastAsioGapLogTicks) < 5000)
        {
            return;
        }

        Interlocked.Exchange(ref _lastAsioGapLogTicks, stamp);
        AudioFaultLog.ReportWarning(
            $"ASIO driver callback gap {gapMs:0.0} ms on '{Title}'.");
    }

    private void FillDirectMix(int frames)
    {
        NoteAsioCallbackSpacing();
        const int channels = 2;
        int crossfadeFrames = AudioEngineConfig.CrossfadeFrames;
        if (_engineTrimFade > crossfadeFrames)
        {
            _engineTrimFade = crossfadeFrames;
        }

        if (_engineFadeIn > crossfadeFrames)
        {
            _engineFadeIn = crossfadeFrames;
        }

        int sampleCount = frames * channels;
        int availableFrames = _engineBuffer.AvailableToRead / channels;
        TrimDirectEngineRing(channels, availableFrames);

        if (TryGetFanOutRatio(out double fanOutRatio))
        {
            int produced = _outputResampler.Process(
                _engineBuffer, _directMix.AsSpan(0, sampleCount), channels,
                fanOutRatio);
            if (produced < sampleCount / channels)
            {
                if (ShouldCountUnderrun())
                {
                    Underruns++;
                    RegisterUnderrun();
                }

                ShortReadFrames += (sampleCount / channels) - produced;
            }

            _renderedOnce = true;
            WakeEngine();
            return;
        }

        int read = _engineBuffer.Read(_directMix.AsSpan(0, sampleCount));
        bool shortRead = read < sampleCount;

        if (_engineTrimFade > 0 && read >= channels)
        {
            int readFrames = read / channels;
            int fade = Math.Min(readFrames, _engineTrimFade);
            for (int frame = 0; frame < fade; frame++)
            {
                float t = 1f - ((_engineTrimFade - frame) / (float)crossfadeFrames);
                int index = frame * channels;
                _directMix[index] = _engineLastLeft + ((_directMix[index] - _engineLastLeft) * t);
                _directMix[index + 1] = _engineLastRight + ((_directMix[index + 1] - _engineLastRight) * t);
            }

            _engineTrimFade -= fade;
        }

        if (_engineFadeIn > 0 && read >= channels)
        {
            int readFrames = read / channels;
            int fade = Math.Min(readFrames, _engineFadeIn);
            for (int frame = 0; frame < fade; frame++)
            {
                float t = 1f - ((_engineFadeIn - frame) / (float)crossfadeFrames);
                int index = frame * channels;
                _directMix[index] =
                    _engineLastLeft + ((_directMix[index] - _engineLastLeft) * t);
                _directMix[index + 1] =
                    _engineLastRight + ((_directMix[index + 1] - _engineLastRight) * t);
            }

            _engineFadeIn -= fade;
        }

        if (shortRead)
        {
            FadeUnderrun(_directMix, read, channels);
            if (ShouldCountUnderrun())
            {
                Underruns++;
                RegisterUnderrun();
            }

            ShortReadFrames += (sampleCount - read) / channels;
        }

        if (!shortRead && read >= channels)
        {
            _engineLastLeft = _directMix[read - 2];
            _engineLastRight = _directMix[read - 1];
        }

        _renderedOnce = true;
        WakeEngine();
    }

    /// <summary>
    /// Bounds the direct consumer's engine ring. The graph renderer may fill
    /// every output when a recorder or secondary pump still needs data; without
    /// a consumer-side cap the primary direct output would accumulate that
    /// burst as monitoring latency. Drops the oldest excess and fades the next
    /// block.
    /// </summary>
    private void TrimDirectEngineRing(int channels, int availableFrames)
    {
        int framesPerBlock = Math.Max(1, AudioEngineConfig.BlockFrames);
        int engineTarget = Math.Max(ElasticTargetFrames, AdaptiveTargetFrames);
        int targetFrames = engineTarget > 0
            ? engineTarget
            : Math.Max(framesPerBlock, AudioEngineConfig.EngineCushionFrames);
        int requiredFrames = Math.Max(
            Math.Max(targetFrames, MinimumEngineTargetFrames),
            framesPerBlock);
        int keepFrames = requiredFrames + framesPerBlock;
        int maxFrames = keepFrames + framesPerBlock * 2;
        if (availableFrames <= maxFrames)
        {
            return;
        }

        int dropped = _engineBuffer.Skip((availableFrames - keepFrames) * channels) / channels;
        if (dropped > 0)
        {
            Interlocked.Increment(ref _directTrimEvents);
            Interlocked.Add(ref _directTrimmedFrames, dropped);
            _engineTrimFade = AudioEngineConfig.CrossfadeFrames;
        }
    }

    internal void TrimDirectEngineRingForTest() =>
        TrimDirectEngineRing(2, _engineBuffer.AvailableToRead / 2);

    private bool TryGetFanOutRatio(out double ratio)
    {
        ratio = 1.0;
        if (!_outputClockResampler)
        {
            return false;
        }

        int engineTarget = Math.Max(ElasticTargetFrames, AdaptiveTargetFrames);
        int targetFrames = engineTarget > 0
            ? engineTarget
            : Math.Max(AudioEngineConfig.BlockFrames, AudioEngineConfig.EngineCushionFrames);
        double bufferedFrames = _engineBuffer.AvailableToRead / 2.0;
        double error = (bufferedFrames - targetFrames) / Math.Max(1.0, targetFrames);
        ratio = 1.0 + Math.Clamp(error * 0.5, -0.0005, 0.0005);
        return true;
    }

    private void WakeEngine()
    {
        var wake = _engineWake;
        if (wake == null)
        {
            return;
        }

        try
        {
            wake();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void RegisterUnderrun()
    {
        long now = Environment.TickCount64;
        if (now - _startedAt < 2000 || now - _lastEngineUnderrunLogTick < 30_000)
        {
            return;
        }

        _lastEngineUnderrunLogTick = now;
        AudioFaultLog.ReportEngineUnderrun(Title);
    }

    private void RegisterEndpointUnderrun()
    {
        if (_latencyDowngrades >= 3)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - _startedAt < 2000)
        {
            return;
        }

        if (now - _lastEndpointUnderrunTick < 2000)
        {
            _endpointUnderrunBurst++;
        }
        else
        {
            _endpointUnderrunBurst = 1;
        }

        _lastEndpointUnderrunTick = now;
        if (_endpointUnderrunBurst < 2)
        {
            return;
        }

        _endpointUnderrunBurst = 0;
        _lastUnderrunTick = now;
        _latencyDowngrades++;
        _latencyPenaltyMs += 4;
        AudioFaultLog.ReportUnderrun(Title, (int)_latencyPenaltyMs, _latencyDowngrades);
    }

    private void DecayLatencyPenalty()
    {
        if (_latencyPenaltyMs <= 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        long stableSince = Math.Max(_startedAt, _lastUnderrunTick);
        if (now - stableSince < 30_000 || now - _lastPenaltyDecayTick < 30_000)
        {
            return;
        }

        _lastPenaltyDecayTick = now;
        _latencyPenaltyMs = Math.Max(0, _latencyPenaltyMs - 2);
        _latencyDowngrades = Math.Max(0, _latencyDowngrades - 1);
    }

    private void WriteSink(float[] mix, byte[] byteBuffer, int channels)
    {
        var observer = MixObserver;
        if (observer != null)
        {
            try
            {
                observer(mix, channels);
            }
            catch
            {
            }
        }

        if (_recorder != null)
        {
            int skipFrames = Math.Min(_recorderSkipFrames, mix.Length / 2);
            _recorderSkipFrames -= skipFrames;
            int offset = skipFrames * 2;
            if (offset < mix.Length)
            {
                if (_recorderConverter == null)
                {
                    _recorder.Write(mix.AsSpan(offset, mix.Length - offset));
                }
                else
                {
                    _recorderConverted.Clear();
                    _recorderConverter.Convert(mix.AsSpan(offset, mix.Length - offset), _recorderConverted);
                    _recorder.Write(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_recorderConverted));
                }
            }
        }
        else if (_testSink != null)
        {
            _testSink(mix, mix.Length);
        }
        else
        {
            Buffer.BlockCopy(mix, 0, byteBuffer, 0, byteBuffer.Length);
            _buffer!.Write(byteBuffer, 0, byteBuffer.Length);
            BytesWritten += byteBuffer.Length;
            ReportOutputClock(byteBuffer.Length, channels);
        }
    }

    private void ResetOutputClock(int streamRate, int blockAlign)
    {
        _outputPpm = 0;
        _outputPpmReady = false;
        _outputPpmWarmup = 0;
        _outputClock.Reset();
        _outputClockFrames = 0;
        _outputClockLastTicks = 0;
        _outputClockPrimed = false;
        _clockStreamRate = streamRate > 0 ? streamRate : 48000;
        _clockBlockAlign = blockAlign > 0 ? blockAlign : 8;
        _clockLastSampleTicks = 0;
        _deviceClock.Reset();
        _deviceClock.StreamRate = _clockStreamRate;
    }

    private void ReportOutputClock(int bytes, int channels)
    {
        if (_nativeSource != null || IsFileRecorder || _testSink != null || _outputSampleRate <= 0)
        {
            return;
        }

        if (_wasapiOut != null)
        {
            SampleDeviceClock();
            return;
        }

        // ASIO and synthetic outputs expose frames through callbacks rather
        // than a WASAPI endpoint clock. Keep the write/callback estimator here.
        int frames = bytes / Math.Max(1, channels * sizeof(float));
        if (!_outputClockPrimed)
        {
            _outputClockPrimed = true;
            _outputClock.Restart();
            _outputClockFrames = 0;
            _outputClockLastTicks = 0;
            return;
        }

        _outputClockFrames += frames;
        long now = _outputClock.ElapsedTicks;
        long interval = System.Diagnostics.Stopwatch.Frequency * 5;
        if (now - _outputClockLastTicks < interval)
        {
            return;
        }

        double seconds = _outputClock.Elapsed.TotalSeconds;
        if (seconds <= 0)
        {
            return;
        }

        double rate = _outputClockFrames / seconds;
        int bufferRate = _buffer?.WaveFormat.SampleRate ??
                         (_clockStreamRate > 0 ? _clockStreamRate : AudioEngineConfig.SampleRate);
        double ppm = (rate / Math.Max(1, bufferRate) - 1.0) * 1_000_000.0;
        ppm = Math.Clamp(ppm, -200.0, 200.0);
        if (!_outputPpmReady && _outputPpmWarmup < 2)
        {
            _outputPpmWarmup++;
            _outputClock.Restart();
            _outputClockFrames = 0;
            _outputClockLastTicks = 0;
            return;
        }

        _outputPpm = _outputPpmReady ? _outputPpm * 0.5 + ppm * 0.5 : ppm;
        _outputPpmReady = true;
        AudioClock.ReportOutputPpm(_outputPpm);
        _outputClock.Restart();
        _outputClockFrames = 0;
        _outputClockLastTicks = 0;
    }

    private void SampleDeviceClock()
    {
        var player = _wasapiOut;
        if (player == null || _clockStreamRate <= 0 || _clockBlockAlign <= 0)
        {
            return;
        }

        long before = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_clockLastSampleTicks != 0)
        {
            double sinceSample = (before - _clockLastSampleTicks) /
                                 (double)System.Diagnostics.Stopwatch.Frequency;
            if (sinceSample < ClockSampleIntervalSeconds)
            {
                return;
            }
        }

        long bytes;
        try
        {
            bytes = player.GetPosition();
        }
        catch
        {
            return;
        }

        long after = System.Diagnostics.Stopwatch.GetTimestamp();
        if (bytes < 0)
        {
            return;
        }

        long sampleTicks = before + ((after - before) / 2);
        _clockLastSampleTicks = sampleTicks;
        _deviceClock.StreamRate = _clockStreamRate;
        if (_deviceClock.AddSample(sampleTicks, bytes / (double)_clockBlockAlign))
        {
            _outputPpm = _deviceClock.Ppm;
            _outputPpmReady = true;
            AudioClock.ReportOutputPpm(_outputPpm);
        }
        else if (_deviceClock.Ready)
        {
            _outputPpm = _deviceClock.Ppm;
            _outputPpmReady = true;
        }
    }

    /// <summary>Mixes and emits one pump chunk.</summary>
    internal void RenderChunk(float[] mix, float[] temp, byte[] byteBuffer, int channels)
    {
        if (!MeasureAllocations)
        {
            RenderChunkCore(mix, temp, byteBuffer, channels);
            return;
        }

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            RenderChunkCore(mix, temp, byteBuffer, channels);
        }
        finally
        {
            RenderAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        }
    }

    private void RenderChunkCore(float[] mix, float[] temp, byte[] byteBuffer, int channels)
    {
        Array.Clear(mix, 0, mix.Length);

        var routes = _routeSnapshot;
        bool anySoloSource = false;
        for (int r = 0; r < routes.Length; r++)
        {
            var candidate = routes[r].Source;
            if (candidate != null && (candidate.Solo || MixerGroupBus.Solo(candidate.GroupKey)))
            {
                anySoloSource = true;
                break;
            }
        }

        for (int r = 0; r < routes.Length; r++)
        {
            var route = routes[r];
            if (route.IsDisposed)
            {
                continue;
            }

            if (route.Source == null || route.Source.Muted ||
                MixerGroupBus.Muted(route.Source.GroupKey) ||
                (anySoloSource && !route.Source.Solo &&
                 !MixerGroupBus.Solo(route.Source.GroupKey)))
            {
                continue;
            }

            var subscription = route.Subscription;
            if (subscription == null)
            {
                continue;
            }

            int read;
            try
            {
                read = subscription.Read(temp);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AudioFaultLog.ReportEffectFault(route.Source.Title, ex);
                continue;
            }

            if (read < temp.Length)
            {
                // Pad a short/empty read with silence instead of stalling: the
                // chain must keep advancing or a delay/latency tail would be
                // stranded whenever a source momentarily underruns.
                ShortReadFrames += (temp.Length - read) / channels;
                Array.Clear(temp, read, temp.Length - read);
                read = temp.Length;
            }

            // Run any modifier effects (and alignment delay) on the freshly
            // pulled block before it joins the mix. The chain is a snapshot so
            // this stays allocation- and lock-free on the render thread.
            try
            {
                route.Process(temp.AsSpan(0, read), read / channels, channels);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AudioFaultLog.ReportEffectFault(route.Source.Title, ex);
                Array.Clear(temp, 0, read);
            }

            float gain = route.Gain * route.Source.Gain *
                         MixerGroupBus.Gain(route.Source.GroupKey);
            for (int i = 0; i < read; i++)
            {
                mix[i] += temp[i] * gain;
            }
        }

        bool clipped = false;
        for (int i = 0; i < mix.Length; i++)
        {
            if (!float.IsFinite(mix[i]))
            {
                // A broken effect must never send NaN/Infinity to the device or
                // poison the meter (which feeds the UI).
                mix[i] = 0f;
                clipped = true;
            }
        }

        float outputGain = MixerGroupBus.Muted(GroupKey)
            ? 0f
            : Volume * MasterGain * MixerGroupBus.Gain(GroupKey);
        float appliedGain = float.IsNaN(_directOutputGain) ? outputGain : _directOutputGain;
        if (appliedGain == outputGain)
        {
            if (outputGain != 1f)
            {
                for (int i = 0; i < mix.Length; i++)
                {
                    mix[i] *= outputGain;
                }
            }
        }
        else
        {
            int channelCount = Math.Max(1, channels);
            int rampFrames = Math.Max(1, mix.Length / channelCount);
            float step = (outputGain - appliedGain) / rampFrames;
            for (int frame = 0; frame < rampFrames; frame++)
            {
                appliedGain += step;
                int index = frame * channelCount;
                for (int channel = 0; channel < channelCount; channel++)
                {
                    mix[index + channel] *= appliedGain;
                }
            }
        }

        _directOutputGain = outputGain;

        if (Muted || MasterMuted ||
            (MixerGroupBus.AnyOutputSolo && !Solo && !MixerGroupBus.Solo(GroupKey)))
        {
            Array.Clear(mix, 0, mix.Length);
        }

        if (ClipGuardEnabled)
        {
            ApplyClipGuard(mix, mix.Length / 2);
        }
        else
        {
            ClipGuardActive = false;
        }

        for (int i = 0; i < mix.Length; i++)
        {
            if (!float.IsFinite(mix[i]))
            {
                mix[i] = 0f;
                clipped = true;
            }
            else if (mix[i] > 1f) { mix[i] = 1f; clipped = true; }
            else if (mix[i] < -1f) { mix[i] = -1f; clipped = true; }
        }

        Clipping = clipped;

        double sumLeft = 0;
        double sumRight = 0;
        int frames = Math.Max(1, mix.Length / 2);
        for (int i = 0; i + 1 < mix.Length; i += 2)
        {
            sumLeft += mix[i] * mix[i];
            sumRight += mix[i + 1] * mix[i + 1];
        }

        float meterLeft = Math.Min(1.0f, MathF.Sqrt((float)(sumLeft / frames)) * 3f);
        float meterRight = Math.Min(1.0f, MathF.Sqrt((float)(sumRight / frames)) * 3f);
        float dbLeft = (float)(20.0 * Math.Log10(Math.Max(1e-6, Math.Sqrt(sumLeft / frames))));
        float dbRight = (float)(20.0 * Math.Log10(Math.Max(1e-6, Math.Sqrt(sumRight / frames))));
        _meterLevelLeft = float.IsFinite(meterLeft) ? meterLeft : 0f;
        _meterLevelRight = float.IsFinite(meterRight) ? meterRight : 0f;
        _meterLevel = Math.Max(_meterLevelLeft, _meterLevelRight);
        _meterDbLeft = float.IsFinite(dbLeft) ? dbLeft : -60f;
        _meterDbRight = float.IsFinite(dbRight) ? dbRight : -60f;

        WriteSink(mix, byteBuffer, channels);
    }

    /// <summary>Total bytes handed to the render endpoint (diagnostics).</summary>
}

