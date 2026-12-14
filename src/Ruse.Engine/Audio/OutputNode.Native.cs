using System.Numerics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Ruse.App.Audio;

public sealed partial class OutputNode : IDisposable
{
    public bool CanNativePassthrough(SourceNode source, out string reason)
    {
        reason = "";
        if (IsAsioOutput)
        {
            reason = "Native passthrough is not available on ASIO outputs; the graph path is used.";
            return false;
        }

        if (IsNetworkOutput)
        {
            reason = "Native passthrough is only available for device or file outputs.";
            return false;
        }

        if (source.Kind == SourceKind.Timeline || source.IsMetronome)
        {
            reason = "Timeline tracks and the metronome are gated by the timeline; native passthrough is not available.";
            return false;
        }

        if (source.SampleRate <= 0)
        {
            reason = "Start the source so its native format is known.";
            return false;
        }

        if (source.Channels is < 1 or > 8)
        {
            reason = $"Native passthrough supports up to eight source channels ({source.Channels} detected).";
            return false;
        }

        bool multichannel = source.Channels > 2;
        if (multichannel)
        {
            if (source.ChannelLayout.IsDiscrete ||
                source.ChannelLayout.SpeakerMask == 0 ||
                BitOperations.PopCount(source.ChannelLayout.SpeakerMask) != source.Channels)
            {
                reason = "Multichannel native passthrough needs a complete speaker layout; this source is discrete or its mask does not cover every channel.";
                return false;
            }

            if (_nativeProcessors.Length > 0)
            {
                reason = "Multichannel native passthrough does not support effects; bypass the effects or use the normal route.";
                return false;
            }
        }

        if (IsFileRecorder)
        {
            if (multichannel)
            {
                reason = "Multichannel native recording is not supported yet.";
                return false;
            }

            if (_recorderSampleRate != source.SampleRate)
            {
                reason = $"The recorder is set to {_recorderSampleRate} Hz; the source is {source.SampleRate} Hz.";
                return false;
            }

            if (!AudioFileFormats.SupportsSampleRate(_recordingFormat, source.SampleRate))
            {
                reason = $"{AudioFileFormats.Get(_recordingFormat).DisplayName} cannot record at {source.SampleRate} Hz.";
                return false;
            }

            return true;
        }

        if (_device != null)
        {
            try
            {
                using var client = _device.CreateAudioClient();
                int mixRate = client.MixFormat.SampleRate;
                if ((!ExclusiveMode || !multichannel) &&
                    mixRate > 0 &&
                    mixRate != source.SampleRate)
                {
                    reason = $"The device shared mix is {mixRate} Hz; the source is {source.SampleRate} Hz. Set the device to {source.SampleRate} Hz or use the normal route.";
                    return false;
                }

                if (multichannel)
                {
                    var sourceFormat = new WaveFormatExtensible(
                        source.SampleRate,
                        32,
                        source.Channels,
                        unchecked((int)source.ChannelLayout.SpeakerMask));
                    if (ExclusiveMode)
                    {
                        if (!client.IsFormatSupported(
                                AudioClientShareMode.Exclusive, sourceFormat))
                        {
                            reason = $"The device does not support {source.ChannelLayout.Name} " +
                                     $"({source.Channels} channels) in exclusive mode.";
                            return false;
                        }
                    }
                    else
                    {
                        if (client.MixFormat.Channels != source.Channels)
                        {
                            reason = $"The device shared mix has {client.MixFormat.Channels} " +
                                     $"channels; the source is {source.Channels}.";
                            return false;
                        }

                        uint mixMask = AudioChannelLayout.ChannelMaskOf(client.MixFormat);
                        if (mixMask != 0 && mixMask != source.ChannelLayout.SpeakerMask)
                        {
                            reason = $"The device shared mix layout does not match the source " +
                                     $"({source.ChannelLayout.Name}).";
                            return false;
                        }
                    }
                }
                else if (client.MixFormat.Channels > 2)
                {
                    reason = $"The device shared mix has {client.MixFormat.Channels} channels; native passthrough supports mono/stereo endpoints only for a mono/stereo source.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                reason = "Could not query the device format: " + ex.Message;
                return false;
            }
        }

        return true;
    }

    /// <summary>Selects or clears the raw source used by native passthrough.</summary>
    public void SetNativeSource(SourceNode? source) =>
        SetNativeChain(source, Array.Empty<IAudioProcessor>());

    /// <summary>Selects the source and native-rate processor chain.</summary>
    public void SetNativeChain(SourceNode? source, IAudioProcessor[] processors)
    {
        var templates = processors ?? Array.Empty<IAudioProcessor>();
        var instances = new IAudioProcessor[templates.Length];
        for (int i = 0; i < templates.Length; i++)
        {
            // Native taps and shared plugins stay attached to their owners;
            // ordinary processors get a private instance so native rate/state
            // never leaks into the 48 kHz graph chain.
            instances[i] = templates[i] is ISharedProcessor or ITapProcessor
                ? templates[i]
                : Route.Clone(templates[i]);
        }

        var bindings = Route.BuildBindings(templates, instances);
        IAudioProcessor[] oldInstances = _nativeProcessors;
        _nativeTemplates = templates;
        _nativeProcessors = instances;
        _nativeBindings = bindings;

        bool sameSource = ReferenceEquals(_nativeSource, source);
        if (!sameSource)
        {
            _nativeSubscription?.Dispose();
            _nativeSubscription = null;
            _nativeSource = source;
            _nativeSampleRate = source?.SampleRate ?? 0;
            _nativeChannels = source?.Channels ?? 0;
            _nativeFaultReported = false;
            _nativeAppliedGain = float.NaN;
            if (source != null && source.SampleRate > 0)
            {
                _nativeSubscription = source.SubscribeNative();
            }
        }

        if (_nativeSampleRate > 0)
        {
            for (int i = 0; i < instances.Length; i++)
            {
                (instances[i] as INativeProcessor)?.ConfigureNative(_nativeSampleRate, 2);
            }
        }

        RetireNativeInstances(oldInstances, instances);
    }

    private void RetireNativeInstances(IAudioProcessor[] oldInstances, IAudioProcessor[] current)
    {
        if (oldInstances.Length == 0)
        {
            return;
        }

        for (int i = 0; i < oldInstances.Length; i++)
        {
            var instance = oldInstances[i];
            if (instance == null || instance is ISharedProcessor or ITapProcessor ||
                current.Contains(instance))
            {
                continue;
            }

            if (IsRunning)
            {
                _retiredNativeProcessors.Add(instance);
            }
            else
            {
                (instance as IDisposable)?.Dispose();
            }
        }
    }

    private void DisposeRetiredNativeInstances()
    {
        if (_retiredNativeProcessors.Count == 0)
        {
            return;
        }

        foreach (var instance in _retiredNativeProcessors)
        {
            (instance as IDisposable)?.Dispose();
        }

        _retiredNativeProcessors.Clear();
    }

    private bool UseNativeDriftCorrection(SourceNode source)
    {
        double ppm = source.DriftPpm;
        if (!double.IsFinite(ppm))
        {
            // Before drift lock, keep the current mode. If a source restarts,
            // the output start path resets the flag.
            return _nativeDriftActive;
        }

        double magnitude = Math.Abs(ppm);
        return _nativeDriftActive ? magnitude >= 2.0 : magnitude > 5.0;
    }

    /// <summary>Creates a device-less output that pushes mixed frames to a sink.</summary>
    private void RenderNativeChunk(float[] mix, byte[] byteBuffer, int channels)
    {
        var source = _nativeSource;
        var subscription = _nativeSubscription;
        if (source == null || subscription == null ||
            subscription.Invalidated ||
            source.SampleRate != _nativeSampleRate ||
            source.Channels != _nativeChannels)
        {
            Array.Clear(mix);
            if (!_nativeFaultReported)
            {
                _nativeFaultReported = true;
                Faulted?.Invoke(this, "The source format changed; native passthrough stopped.");
            }

            return;
        }

        int sourceChannels = _nativeChannels;
        int outFrames = mix.Length / Math.Max(1, channels);
        if (subscription.BufferedMs > 200 && subscription.SampleRate > 0)
        {
            // A native path has no resampler, so let a lagging endpoint trim
            // the backlog instead of growing latency forever.
            int bufferedFrames = (int)(subscription.BufferedMs * subscription.SampleRate / 1000.0);
            int keepFrames = (int)(80.0 * subscription.SampleRate / 1000.0);
            int excess = bufferedFrames - keepFrames;
            if (excess > 0)
            {
                NativeSkippedFrames += subscription.Skip(excess);
            }
        }

        bool driftCorrection = sourceChannels == channels && channels <= 2 &&
            UseNativeDriftCorrection(source);
        if (driftCorrection != _nativeDriftActive)
        {
            _nativeModeCrossfade.Begin(_nativeLastRawLeft, _nativeLastRawRight);
            if (driftCorrection)
            {
                _nativeDriftResampler.Reset();
                ThreadPool.QueueUserWorkItem(_ =>
                    Ruse.App.Diagnostics.AppLog.Info(
                        $"Output '{Title}': native clock drift {source.DriftPpm:0.0} ppm; enabling drift resampler."));
            }
            else
            {
                ThreadPool.QueueUserWorkItem(_ =>
                    Ruse.App.Diagnostics.AppLog.Info(
                        $"Output '{Title}': native clock drift back near zero; disabling drift resampler."));
            }

            _nativeDriftActive = driftCorrection;
        }

        if (driftCorrection)
        {
            double ratio = 1.0 + (Math.Clamp(source.DriftPpm, -500.0, 500.0) * 1e-6);
            int produced = _nativeDriftResampler.Process(
                subscription, mix.AsSpan(0, outFrames * channels), channels, ratio);
            if (produced < outFrames)
            {
                ShortReadFrames += outFrames - produced;
                if (_renderedOnce)
                {
                    Underruns++;
                    RegisterUnderrun();
                }
            }
        }
        else if (sourceChannels == channels)
        {
            int read = subscription.Read(mix);
            if (read < mix.Length)
            {
                ShortReadFrames += (mix.Length - read) / Math.Max(1, channels);
                // NativeSubscription already faded the missing tail and ramps
                // the next block back in; do not overwrite it with a hard zero.
                if (_renderedOnce)
                {
                    Underruns++;
                    RegisterUnderrun();
                }
            }
        }
        else
        {
            if (_nativeScratch.Length < outFrames * sourceChannels)
            {
                Array.Clear(mix);
                if (!_nativeFaultReported)
                {
                    _nativeFaultReported = true;
                    Faulted?.Invoke(this, "Native passthrough buffer was too small; restart the route.");
                }

                return;
            }

            int read = subscription.Read(_nativeScratch);
            int readFrames = read / Math.Max(1, sourceChannels);
            for (int frame = 0; frame < outFrames; frame++)
            {
                // NativeSubscription already filled the whole span, fading any
                // missing tail instead of leaving a hard zero step.
                int sourceIndex = frame * sourceChannels;
                float left = _nativeScratch[sourceIndex];
                float right = sourceChannels > 1 ? _nativeScratch[sourceIndex + 1] : left;
                mix[frame * channels] = left;
                if (channels > 1)
                {
                    mix[(frame * channels) + 1] = right;
                }
            }

            if (readFrames < outFrames)
            {
                ShortReadFrames += outFrames - readFrames;
                if (_renderedOnce)
                {
                    Underruns++;
                    RegisterUnderrun();
                }
            }
        }

        if (outFrames > 0)
        {
            int sampleCount = outFrames * channels;
            _nativeModeCrossfade.Apply(mix.AsSpan(0, sampleCount), channels, 0, outFrames);
            _nativeLastRawLeft = mix[(outFrames - 1) * channels];
            _nativeLastRawRight = channels > 1 ? mix[((outFrames - 1) * channels) + 1] : _nativeLastRawLeft;
        }

        var processors = _nativeProcessors;
        Route.SyncParameters(_nativeBindings);
        for (int i = 0; i < processors.Length; i++)
        {
            try
            {
                processors[i].Process(mix.AsSpan(0, mix.Length), outFrames);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AudioFaultLog.ReportEffectFault(processors[i].DisplayName, ex);
                Array.Clear(mix);
                break;
            }
        }

        bool sourceSoloSuppressed = MixerGroupBus.AnySourceSolo &&
                                    !source.Solo && !MixerGroupBus.Solo(source.GroupKey);
        bool outputSoloSuppressed = MixerGroupBus.AnyOutputSolo &&
                                    !Solo && !MixerGroupBus.Solo(GroupKey);
        float targetGain = Muted || MasterMuted || source.Muted ||
            MixerGroupBus.Muted(GroupKey) || MixerGroupBus.Muted(source.GroupKey) ||
            sourceSoloSuppressed || outputSoloSuppressed
            ? 0f
            : Volume * MasterGain * source.Gain *
              MixerGroupBus.Gain(GroupKey) * MixerGroupBus.Gain(source.GroupKey);

        if (float.IsNaN(_nativeAppliedGain))
        {
            _nativeAppliedGain = targetGain;
        }

        if (targetGain != _nativeAppliedGain)
        {
            float step = (targetGain - _nativeAppliedGain) / Math.Max(1, outFrames);
            for (int frame = 0; frame < outFrames; frame++)
            {
                _nativeAppliedGain += step;
                int index = frame * channels;
                for (int channel = 0; channel < channels; channel++)
                {
                    mix[index + channel] *= _nativeAppliedGain;
                }
            }

            _nativeAppliedGain = targetGain;
        }
        else if (targetGain != 1f)
        {
            for (int i = 0; i < mix.Length; i++)
            {
                mix[i] *= targetGain;
            }
        }

        // The clip guard is a stereo look-ahead stage. A discrete native path
        // stays bit-perfect and leaves the endpoint/driver to handle headroom.
        if (ClipGuardEnabled && !BypassClipGuardForTest && channels <= 2)
        {
            _nativeClipGuard.Process(mix.AsSpan(0, outFrames * channels), outFrames);
            ClipGuardActive = _nativeClipGuard.Engaged;
        }
        else
        {
            ClipGuardActive = false;
        }

        double sumLeft = 0;
        double sumRight = 0;
        float peak = 0;
        int frames = Math.Max(1, mix.Length / channels);
        for (int frame = 0; frame < frames; frame++)
        {
            int index = frame * channels;
            float left = mix[index];
            float right = channels > 1 ? mix[index + 1] : left;
            sumLeft += left * left;
            sumRight += right * right;
            peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
        }

        float meterLeft = Math.Min(1.0f, MathF.Sqrt((float)(sumLeft / frames)) * 3f);
        float meterRight = Math.Min(1.0f, MathF.Sqrt((float)(sumRight / frames)) * 3f);
        _meterLevelLeft = float.IsFinite(meterLeft) ? meterLeft : 0f;
        _meterLevelRight = float.IsFinite(meterRight) ? meterRight : 0f;
        _meterLevel = Math.Max(_meterLevelLeft, _meterLevelRight);
        _meterDbLeft = (float)(20.0 * Math.Log10(Math.Max(1e-6, Math.Sqrt(sumLeft / frames))));
        _meterDbRight = (float)(20.0 * Math.Log10(Math.Max(1e-6, Math.Sqrt(sumRight / frames))));
        Clipping = peak > 1f;

        _renderedOnce = true;
        WriteSink(mix, byteBuffer, channels);
    }

    /// <summary>Emits one block produced by the shared graph renderer.</summary>
}
