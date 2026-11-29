using System.Diagnostics;
using System.Threading;

namespace Ruse.App.Audio;

public readonly record struct Vst3MidiEvent(
    byte Status,
    byte Data1,
    byte Data2,
    int SampleOffset = 0);

/// <summary>
/// Two single-producer/single-consumer rings: one fed by the render thread
/// (timeline playback and panics) and one by UI/device threads. This keeps the
/// audio path lock-free; UI producers are serialized with a small lock because
/// several device/UI paths can enqueue at once.
/// </summary>
internal sealed class Vst3MidiQueue
{
    public const int Capacity = 2048;
    private static readonly long MaxAgeTicks = 250 * Stopwatch.Frequency / 1000;

    private readonly Ring _realtime = new(Capacity);
    private readonly Ring _ui = new(Capacity);
    private readonly object _uiGate = new();

    public int Dropped => _realtime.Dropped + _ui.Dropped;

    public bool TryWrite(Vst3MidiEvent value)
    {
        lock (_uiGate)
        {
            return _ui.TryWrite(value);
        }
    }

    public bool TryWriteRealtime(Vst3MidiEvent value) => _realtime.TryWrite(value);

    public int Read(Span<Vst3MidiEvent> destination)
    {
        int count = _realtime.Read(destination);
        if (count < destination.Length)
        {
            count += _ui.Read(destination[count..]);
        }

        for (int i = 1; i < count; i++)
        {
            var item = destination[i];
            int j = i - 1;
            while (j >= 0 && destination[j].SampleOffset > item.SampleOffset)
            {
                destination[j + 1] = destination[j];
                j--;
            }

            destination[j + 1] = item;
        }

        return count;
    }

    private sealed class Ring
    {
        private readonly Vst3MidiEvent[] _events;
        private readonly long[] _timestamps;
        private readonly int _capacity;
        private int _head;
        private int _tail;
        private int _dropped;
        private long _lastDropLog;

        public Ring(int capacity)
        {
            _capacity = capacity;
            _events = new Vst3MidiEvent[capacity];
            _timestamps = new long[capacity];
        }

        public int Dropped => Volatile.Read(ref _dropped);

        public bool TryWrite(Vst3MidiEvent value)
        {
            int tail = _tail;
            int next = (tail + 1) % _capacity;
            if (next == Volatile.Read(ref _head))
            {
                Interlocked.Increment(ref _dropped);
                long now = Environment.TickCount64;
                if (now - Interlocked.Read(ref _lastDropLog) >= 5000)
                {
                    Interlocked.Exchange(ref _lastDropLog, now);
                    AudioFaultLog.ReportWarning(
                        "The VST3 MIDI queue is full; dropping MIDI events.");
                }

                return false;
            }

            _events[tail] = value;
            _timestamps[tail] = Stopwatch.GetTimestamp();
            Volatile.Write(ref _tail, next);
            return true;
        }

        public int Read(Span<Vst3MidiEvent> destination)
        {
            int head = _head;
            int tail = Volatile.Read(ref _tail);
            int count = 0;
            long now = Stopwatch.GetTimestamp();
            while (head != tail && count < destination.Length)
            {
                Vst3MidiEvent value = _events[head];
                long timestamp = _timestamps[head];
                head = (head + 1) % _capacity;
                if (now - timestamp > MaxAgeTicks && !IsRelease(value))
                {
                    Interlocked.Increment(ref _dropped);
                    continue;
                }

                destination[count++] = value;
            }

            Volatile.Write(ref _head, head);
            return count;
        }

        private static bool IsRelease(Vst3MidiEvent value)
        {
            int kind = value.Status & 0xF0;
            return kind == 0x80 ||
                   (kind == 0x90 && value.Data2 == 0) ||
                   (kind == 0xB0 && value.Data1 == 64 && value.Data2 < 64);
        }
    }
}
