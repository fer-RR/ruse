using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Ruse.App.Audio;

public sealed partial class SourceNode : IDisposable
{
    /// <summary>One consumer's private copy of this source.</summary>
    public sealed class Subscription : IDisposable
    {
        /// <summary>How much audio may pile up before the stale head is dropped.</summary>
        private const double StaleLimitMs = 150;

        /// <summary>How much audio is kept when the stale head is dropped.</summary>
        private const double KeepMs = 50;

        // Two seconds of stereo audio at 48 kHz is over six times the 150 ms
        // stale limit and keeps each consumer's buffer off the large-object
        // heap.
        private FloatRingBuffer _buffer = new(192_000, 2);
        private int _fadeRemaining;
        private int _fadeOnOverflow;
        private long _overflowedFrames;
        private long _lastOverflowLog;
        private bool _primed;
        private float _lastLeft;
        private float _lastRight;
        private SourceNode? _owner;

        internal Subscription(SourceNode owner) => _owner = owner;

        /// <summary>Frames dropped because the producer outran the consumer (diagnostics).</summary>
        public long OverflowedFrames => Volatile.Read(ref _overflowedFrames);

        /// <summary>Frames dropped because the consumer fell behind (diagnostics).</summary>
        public long SkippedFrames { get; private set; }

        /// <summary>How much audio is waiting, in ms.</summary>
        public double BufferedMs => Volatile.Read(ref _buffer).AvailableToRead / 2.0 * 1000.0 / FormatConverter.TargetSampleRate;

        internal void Reset()
        {
            // Replace the ring instead of clearing indices under a live reader.
            Volatile.Write(ref _buffer, new FloatRingBuffer(192_000, 2));
            _fadeRemaining = 0;
            Volatile.Write(ref _fadeOnOverflow, 0);
            _primed = false;
            _lastLeft = 0;
            _lastRight = 0;
        }

        internal void Write(ReadOnlySpan<float> samples)
        {
            FloatRingBuffer buffer = Volatile.Read(ref _buffer);
            int written = buffer.Write(samples);
            if (written < samples.Length)
            {
                int droppedFrames = (samples.Length - written) / 2;
                if (droppedFrames > 0)
                {
                    Interlocked.Add(ref _overflowedFrames, droppedFrames);
                    Volatile.Write(ref _fadeOnOverflow, 1);
                    long now = Environment.TickCount64;
                    if (now - Interlocked.Read(ref _lastOverflowLog) >= 5000)
                    {
                        Interlocked.Exchange(ref _lastOverflowLog, now);
                        AudioFaultLog.ReportWarning(
                            $"Capture ring for '{_owner?.Title ?? "source"}' overflowed; " +
                            $"{droppedFrames} frames were dropped.");
                    }
                }
            }
        }

        internal void RequestFadeIn() => _fadeRemaining = AudioEngineConfig.CrossfadeFrames;

        /// <summary>Reads the next block of audio for this consumer.</summary>
        public int Read(Span<float> destination)
        {
            FloatRingBuffer buffer = Volatile.Read(ref _buffer);

            // Cache the fade length: the property is configuration, not a
            // per-sample value, and this loop runs on the audio path.
            int crossfadeFrames = AudioEngineConfig.CrossfadeFrames;
            if (Volatile.Read(ref _fadeOnOverflow) != 0)
            {
                Volatile.Write(ref _fadeOnOverflow, 0);
                if (_primed)
                {
                    _fadeRemaining = crossfadeFrames;
                }
            }

            if (_fadeRemaining > crossfadeFrames)
            {
                _fadeRemaining = crossfadeFrames;
            }

            // If the consumer fell behind (a stall, a starved render thread),
            // the queue holds audio that is now in the past. Playing it would
            // add that delay for good, so the stale head is dropped and the
            // live edge is played instead.
            if (!_primed)
            {
                int prefillFrames = (int)((_owner?.PrebufferMs ?? 0) * FormatConverter.TargetSampleRate / 1000.0);
                if (prefillFrames > 0)
                {
                    if (buffer.AvailableToRead < prefillFrames * 2)
                    {
                        return 0;
                    }

                    _fadeRemaining = crossfadeFrames;
                }

                _primed = true;
            }

            int maxFrames = (int)(StaleLimitMs * FormatConverter.TargetSampleRate / 1000.0);
            int keepFrames = (int)(KeepMs * FormatConverter.TargetSampleRate / 1000.0);
            int available = buffer.AvailableToRead / 2;
            int targetFrames = (int)((_owner?.PrebufferMs ?? 0) * FormatConverter.TargetSampleRate / 1000.0);
            bool skipped = false;
            if (targetFrames > 0 &&
                available > targetFrames + (int)(0.040 * FormatConverter.TargetSampleRate))
            {
                // Live capture: hold the jitter buffer at its target so a burst
                // of late packets cannot turn into a permanently larger
                // monitoring delay. The fade below hides the trim.
                SkippedFrames += buffer.Skip((available - targetFrames) * 2) / 2;
                skipped = true;
            }
            else if (available > maxFrames)
            {
                SkippedFrames += buffer.Skip((available - keepFrames) * 2) / 2;
                skipped = true;
            }

            int read = buffer.Read(destination);
            if (read <= 0)
            {
                return read;
            }

            if (skipped)
            {
                _fadeRemaining = crossfadeFrames;
            }

            if (_fadeRemaining > 0)
            {
                int frames = read / 2;
                int fade = Math.Min(frames, _fadeRemaining);
                for (int f = 0; f < fade; f++)
                {
                    float t = 1f - (_fadeRemaining - f) / (float)crossfadeFrames;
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
    public sealed class NativeSubscription : IDisposable, ISampleSource
    {
        // Native passthrough has no graph queue; a little extra capture lead
        // protects it from scheduling jitter without the graph's full cushion.
        private const double NativePrefillExtraMs = 10.0;

        private FloatRingBuffer _buffer;
        private SourceNode? _owner;
        private bool _invalidated;
        private bool _primed;
        private bool _starved;
        private int _fadeRemaining;
        private int _fadeOnOverflow;
        private long _overflowedFrames;
        private long _lastOverflowLog;
        private float _lastLeft;
        private float _lastRight;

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
        public long OverflowedFrames => Volatile.Read(ref _overflowedFrames);
        public double BufferedMs => Volatile.Read(ref _buffer).AvailableToRead / (double)Math.Max(1, Channels) * 1000.0 / SampleRate;
        internal FloatRingBuffer Buffer => Volatile.Read(ref _buffer);

        internal void Write(ReadOnlySpan<float> samples)
        {
            FloatRingBuffer buffer = Volatile.Read(ref _buffer);
            int written = buffer.Write(samples);
            if (written < samples.Length)
            {
                int droppedFrames = (samples.Length - written) / Math.Max(1, Channels);
                if (droppedFrames > 0)
                {
                    Interlocked.Add(ref _overflowedFrames, droppedFrames);
                    Volatile.Write(ref _fadeOnOverflow, 1);
                    long now = Environment.TickCount64;
                    if (now - Interlocked.Read(ref _lastOverflowLog) >= 5000)
                    {
                        Interlocked.Exchange(ref _lastOverflowLog, now);
                        AudioFaultLog.ReportWarning(
                            $"Native capture ring for '{_owner?.Title ?? "source"}' overflowed; " +
                            $"{droppedFrames} frames were dropped.");
                    }
                }
            }
        }

        internal void RequestFadeIn()
        {
            _fadeRemaining = AudioEngineConfig.CrossfadeFrames;
            _starved = false;
        }

        /// <summary>Drops stale native frames when the endpoint clock lags the source.</summary>
        public int Skip(int frames)
        {
            FloatRingBuffer buffer = Volatile.Read(ref _buffer);
            int channels = Math.Max(1, Channels);
            int skipped = buffer.Skip(Math.Max(0, frames) * channels) / channels;
            if (skipped > 0)
            {
                _primed = true;
                _fadeRemaining = AudioEngineConfig.CrossfadeFrames;
                _starved = false;
            }

            return skipped;
        }

        /// <summary>
        /// Reads raw source frames, priming a small jitter buffer on first use
        /// and crossfading whenever the stream starves, trims or recovers. A
        /// test source has no capture buffer, so it is read immediately and
        /// without fades.
        /// </summary>
        public int Read(Span<float> destination)
        {
            FloatRingBuffer buffer = Volatile.Read(ref _buffer);
            if (destination.IsEmpty)
            {
                return 0;
            }

            int channels = Math.Max(1, Channels);
            int frames = destination.Length / channels;
            if (frames <= 0)
            {
                return 0;
            }

            double basePrefillMs = _owner?.PrebufferMs ?? 0;
            int prefillFrames = (int)((basePrefillMs > 0
                ? basePrefillMs + NativePrefillExtraMs
                : 0) * SampleRate / 1000.0);
            int crossfadeFrames = AudioEngineConfig.CrossfadeFrames;
            if (Volatile.Read(ref _fadeOnOverflow) != 0)
            {
                Volatile.Write(ref _fadeOnOverflow, 0);
                if (_primed)
                {
                    _fadeRemaining = crossfadeFrames;
                }
            }

            if (_fadeRemaining > crossfadeFrames)
            {
                _fadeRemaining = crossfadeFrames;
            }

            if (!_primed)
            {
                if (prefillFrames > 0 && buffer.AvailableToRead < prefillFrames * channels)
                {
                    destination.Clear();
                    return 0;
                }

                _primed = true;
                _fadeRemaining = prefillFrames > 0 ? crossfadeFrames : 0;
                _lastLeft = 0f;
                _lastRight = 0f;
            }
            else if (prefillFrames > 0 && _fadeRemaining == 0)
            {
                int availableFrames = buffer.AvailableToRead / channels;
                if (availableFrames > prefillFrames + (int)(0.040 * SampleRate))
                {
                    Skip(availableFrames - prefillFrames);
                }
            }

            if (_starved)
            {
                _fadeRemaining = crossfadeFrames;
                _starved = false;
            }

            int read = buffer.Read(destination);
            int readFrames = read / channels;

            if (_fadeRemaining > 0 && readFrames > 0)
            {
                int fade = Math.Min(readFrames, _fadeRemaining);
                for (int frame = 0; frame < fade; frame++)
                {
                    float t = 1f - ((_fadeRemaining - frame) / (float)crossfadeFrames);
                    int index = frame * channels;
                    destination[index] = _lastLeft + ((destination[index] - _lastLeft) * t);
                    if (channels > 1)
                    {
                        destination[index + 1] =
                            _lastRight + ((destination[index + 1] - _lastRight) * t);
                    }
                }

                _fadeRemaining -= fade;
            }

            if (readFrames < frames)
            {
                int missing = frames - readFrames;
                int fadeFrames = Math.Min(missing, crossfadeFrames);
                float lastLeft = readFrames > 0
                    ? destination[(readFrames - 1) * channels]
                    : _lastLeft;
                float lastRight = channels > 1
                    ? (readFrames > 0 ? destination[((readFrames - 1) * channels) + 1] : _lastRight)
                    : lastLeft;
                for (int frame = 0; frame < fadeFrames; frame++)
                {
                    float t = 1f - ((frame + 1) / (float)Math.Max(1, fadeFrames));
                    int index = (readFrames + frame) * channels;
                    destination[index] = lastLeft * t;
                    if (channels > 1)
                    {
                        destination[index + 1] = lastRight * t;
                    }
                }

                int clearStart = (readFrames + fadeFrames) * channels;
                destination[clearStart..].Clear();
                _starved = true;
                _fadeRemaining = 0;
                _lastLeft = 0f;
                _lastRight = 0f;
            }
            else if (readFrames > 0)
            {
                _lastLeft = destination[(readFrames - 1) * channels];
                _lastRight = channels > 1
                    ? destination[((readFrames - 1) * channels) + 1]
                    : _lastLeft;
            }

            return read;
        }

        internal void Invalidate()
        {
            _invalidated = true;
            Volatile.Write(ref _buffer, new FloatRingBuffer(
                Math.Max(96_000, SampleRate * Channels * 2), Math.Max(1, Channels)));
            _primed = false;
            _starved = false;
            _fadeRemaining = 0;
            Volatile.Write(ref _fadeOnOverflow, 0);
            _lastLeft = 0f;
            _lastRight = 0f;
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
}

