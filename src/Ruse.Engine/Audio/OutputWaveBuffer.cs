using System.Runtime.InteropServices;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>
/// Lock-free byte ring used between the output pump and the endpoint callback.
/// Unlike a managed buffered provider, reads never allocate or block; a
/// starvation is faded out and the next read is faded back in instead of
/// stepping straight from audio to silence.
/// </summary>
internal sealed class OutputWaveBuffer : IWaveProvider, IDisposable
{
    private readonly byte[] _buffer;
    private readonly int _blockAlign;
    private readonly int _channels;
    private readonly AutoResetEvent _consumed = new(false);
    private int _read;
    private int _write;
    private long _droppedBytes;
    private long _starvedBytes;
    private long _starvedReads;
    private float _lastLeft;
    private float _lastRight;
    private bool _starved;
    private int _fadeInRemaining;
    private int _requestedReadFrames;

    public OutputWaveBuffer(WaveFormat format, int capacityMs)
    {
        WaveFormat = format;
        _blockAlign = Math.Max(1, format.BlockAlign);
        _channels = Math.Max(1, format.Channels);
        int capacity = Math.Max(4096,
            format.AverageBytesPerSecond * Math.Clamp(capacityMs, 20, 500) / 1000);
        capacity -= capacity % _blockAlign;
        if (capacity < _blockAlign) capacity = _blockAlign;
        _buffer = new byte[capacity];
        _starvedBytes = 0;
        _starvedReads = 0;
    }

    public WaveFormat WaveFormat { get; }

    public int BufferedBytes
    {
        get
        {
            int read = Volatile.Read(ref _read);
            int write = Volatile.Read(ref _write);
            int used = write - read;
            return used < 0 ? used + _buffer.Length : used;
        }
    }

    public TimeSpan BufferedDuration =>
        TimeSpan.FromSeconds(BufferedBytes / (double)Math.Max(1, WaveFormat.AverageBytesPerSecond));

    public long DroppedBytes => Interlocked.Read(ref _droppedBytes);
    public long StarvedBytes => Interlocked.Read(ref _starvedBytes);
    public long StarvedReads => Interlocked.Read(ref _starvedReads);

    /// <summary>
    /// Frames the endpoint asked for on the most recent read. The output pump
    /// uses this instead of assuming the reported device period is the read
    /// size; shared-mode WASAPI can request more than one period at a time.
    /// </summary>
    public int RequestedReadFrames => Volatile.Read(ref _requestedReadFrames);

    public int Write(byte[] buffer, int offset, int count) =>
        Write(buffer.AsSpan(offset, count));

    public int Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return 0;

        int write = Volatile.Read(ref _write);
        int read = Volatile.Read(ref _read);
        int used = write - read;
        if (used < 0) used += _buffer.Length;
        int free = _buffer.Length - 1 - used;
        if (free <= 0)
        {
            Interlocked.Add(ref _droppedBytes, data.Length);
            return 0;
        }

        int written = Math.Min(data.Length, free);
        written -= written % _blockAlign;
        if (written <= 0)
        {
            Interlocked.Add(ref _droppedBytes, data.Length);
            return 0;
        }

        int first = Math.Min(written, _buffer.Length - write);
        data[..first].CopyTo(_buffer.AsSpan(write, first));
        if (written > first)
        {
            data[first..written].CopyTo(_buffer.AsSpan(0, written - first));
        }

        int next = write + written;
        if (next >= _buffer.Length) next -= _buffer.Length;
        Volatile.Write(ref _write, next);
        if (written < data.Length)
        {
            Interlocked.Add(ref _droppedBytes, data.Length - written);
        }

        return written;
    }

    public int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public int Read(Span<byte> destination)
    {
        if (destination.IsEmpty) return 0;

        Volatile.Write(
            ref _requestedReadFrames,
            destination.Length / Math.Max(1, _blockAlign));
        int read = Volatile.Read(ref _read);
        int write = Volatile.Read(ref _write);
        int available = write - read;
        if (available < 0) available += _buffer.Length;

        int copied = Math.Min(available, destination.Length);
        copied -= copied % _blockAlign;
        if (copied > 0)
        {
            int first = Math.Min(copied, _buffer.Length - read);
            _buffer.AsSpan(read, first).CopyTo(destination);
            if (copied > first)
            {
                _buffer.AsSpan(0, copied - first).CopyTo(destination[first..]);
            }

            int next = read + copied;
            if (next >= _buffer.Length) next -= _buffer.Length;
            Volatile.Write(ref _read, next);
            try
            {
                _consumed.Set();
            }
            catch (ObjectDisposedException)
            {
                // The pump is tearing down while the endpoint finishes a read.
            }
        }

        // Always give the endpoint a full buffer; missing samples are faded to
        // silence and the next read is faded back in.
        if (copied < destination.Length)
        {
            Interlocked.Add(ref _starvedBytes, destination.Length - copied);
            Interlocked.Increment(ref _starvedReads);
        }

        if (WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat &&
            WaveFormat.BitsPerSample == 32)
        {
            var samples = MemoryMarshal.Cast<byte, float>(destination);
            int frames = samples.Length / _channels;
            int readFrames = copied / (sizeof(float) * _channels);
            int crossfadeFrames = AudioEngineConfig.CrossfadeFrames;
            if (_fadeInRemaining > crossfadeFrames)
            {
                _fadeInRemaining = crossfadeFrames;
            }

            if (_starved && readFrames > 0)
            {
                _fadeInRemaining = crossfadeFrames;
                _starved = false;
            }

            if (_fadeInRemaining > 0 && readFrames > 0)
            {
                int fade = Math.Min(readFrames, _fadeInRemaining);
                for (int frame = 0; frame < fade; frame++)
                {
                    float t = 1f - ((_fadeInRemaining - frame) / (float)crossfadeFrames);
                    int index = frame * _channels;
                    samples[index] = _lastLeft + ((samples[index] - _lastLeft) * t);
                    if (_channels > 1)
                    {
                        samples[index + 1] =
                            _lastRight + ((samples[index + 1] - _lastRight) * t);
                    }
                }

                _fadeInRemaining -= fade;
            }

            if (copied < destination.Length)
            {
                int missingFrames = Math.Max(0, frames - readFrames);
                int fade = Math.Min(missingFrames, crossfadeFrames);
                float lastLeft = readFrames > 0
                    ? samples[(readFrames - 1) * _channels]
                    : _lastLeft;
                float lastRight = _channels > 1
                    ? (readFrames > 0 ? samples[((readFrames - 1) * _channels) + 1] : _lastRight)
                    : lastLeft;
                for (int frame = 0; frame < fade; frame++)
                {
                    float t = 1f - ((frame + 1) / (float)Math.Max(1, fade));
                    int index = (readFrames + frame) * _channels;
                    samples[index] = lastLeft * t;
                    if (_channels > 1)
                    {
                        samples[index + 1] = lastRight * t;
                    }
                }

                int clearStart = (readFrames + fade) * _channels * sizeof(float);
                if (clearStart < destination.Length)
                {
                    destination[clearStart..].Clear();
                }

                _starved = true;
                _fadeInRemaining = 0;
                _lastLeft = 0f;
                _lastRight = 0f;
            }
            else if (readFrames > 0)
            {
                _lastLeft = samples[(readFrames - 1) * _channels];
                _lastRight = _channels > 1
                    ? samples[((readFrames - 1) * _channels) + 1]
                    : _lastLeft;
            }
        }
        else if (copied < destination.Length)
        {
            destination[copied..].Clear();
        }

        return destination.Length;
    }

    public void Clear()
    {
        Volatile.Write(ref _read, 0);
        Volatile.Write(ref _write, 0);
        _lastLeft = 0f;
        _lastRight = 0f;
        _starved = false;
        _fadeInRemaining = 0;
    }

    /// <summary>
    /// Waits until the endpoint consumes audio or <paramref name="milliseconds"/>
    /// elapses. The output pump uses this instead of polling, so a queue sitting
    /// at its cushion target does not spin a core.
    /// </summary>
    public bool WaitForConsumption(int milliseconds)
    {
        try
        {
            return _consumed.WaitOne(Math.Max(1, milliseconds));
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose() => _consumed.Dispose();
}

