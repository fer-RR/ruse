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
}
