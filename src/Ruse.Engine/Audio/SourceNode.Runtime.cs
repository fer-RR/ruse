using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Ruse.App.Audio;

public sealed partial class SourceNode : IDisposable
{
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
        if (_driftWindows == 0)
        {
            // Seed with the first window rather than running it through the
            // IIR: a noisy startup estimate would otherwise take many minutes
            // to converge and bend the resampler while it does.
            _driftPpm = sourcePpm;
        }
        else if (Math.Abs(sourcePpm - _driftPpm) >= 100.0)
        {
            // The first window was an outlier, or the device clock changed.
            // Re-seed instead of converging at 10% per ten seconds.
            _driftPpm = sourcePpm;
        }
        else if (Math.Abs(sourcePpm - _driftPpm) >= 2.0)
        {
            // A 2 ppm deadband keeps estimator noise out of the resampler.
            _driftPpm = _driftPpm * 0.9 + sourcePpm * 0.1;
        }

        _driftWindows++;
        if (_driftWindows >= 2)
        {
            // The first window is often noisy (the capture stream is still
            // settling). Do not engage the resampler or native correction
            // until a second full window confirms the estimate.
            _driftReady = true;
        }

        if (_driftReady)
        {
            double outputPpm = double.IsNaN(_outputClockPpm) ? 0.0 : _outputClockPpm;
            double correction = Math.Clamp(_driftPpm - outputPpm, -500.0, 500.0);
            _converter.SetDriftPpm(correction);
        }

        _driftFrames = 0;
        _driftLastTicks = now;
    }

    /// <summary>Measured source clock error relative to the engine output clock.</summary>
    public double DriftPpm => _driftReady
        ? _driftPpm - (double.IsNaN(_outputClockPpm) ? 0.0 : _outputClockPpm)
        : double.NaN;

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

    /// <summary>Frames dropped because a producer outran its consumer ring (diagnostics).</summary>
    public long OverflowedFrames
    {
        get
        {
            long total = 0;
            var subscriptions = Volatile.Read(ref _subscriptionSnapshot);
            for (int i = 0; i < subscriptions.Length; i++)
            {
                total += subscriptions[i].OverflowedFrames;
            }

            var native = Volatile.Read(ref _nativeSnapshot);
            for (int i = 0; i < native.Length; i++)
            {
                total += native[i].OverflowedFrames;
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

    private static readonly float[] TimelineSilence =
        new float[AudioEngineConfig.MaxBlockFrames * 2];

    /// <summary>Feeds a zero block to timeline consumers without rescanning it.</summary>
    internal void PublishTimelineSilence(int frames)
    {
        if (!_timelineRunning || _faulted || frames <= 0)
        {
            return;
        }

        int count = Math.Min(frames * 2, TimelineSilence.Length);
        Publish(TimelineSilence.AsSpan(0, count));
        _meterLevelLeft = 0f;
        _meterLevelRight = 0f;
        _meterLevel = 0f;
        _meterDbLeft = -120f;
        _meterDbRight = -120f;
        _clipping = false;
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
            case AsioCapture asio:
                asio.DataAvailable -= OnDataAvailable;
                asio.Dispose();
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

