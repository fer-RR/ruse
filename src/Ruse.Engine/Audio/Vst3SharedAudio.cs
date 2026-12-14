using System.Diagnostics;
using System.IO.MemoryMappedFiles;

namespace Ruse.App.Audio;

/// <summary>
/// Shared-memory audio transport for the isolated VST3 host. The named pipe is
/// kept for process lifetime/control; PCM blocks move through this mapping so
/// the host does not pay a pipe round-trip for every render block.
/// </summary>
internal sealed class Vst3SharedAudio : IDisposable
{
    public const int MaxFrames = 2048;
    public const int Channels = 2;
    public const int MaxMidiEvents = 128;

    private const int HeaderBytes = 40;
    private const int SequenceOffset = 20;
    private const int TempoOffset = 24;
    private const int TransportOffset = 32;
    private const int TransportResetOffset = 36;
    private const int InputOffset = HeaderBytes;
    private const int SampleBytes = MaxFrames * Channels * sizeof(float);
    private const int OutputOffset = InputOffset + SampleBytes;
    private const int MidiOffset = OutputOffset + SampleBytes;
    private const int MidiEventBytes = 16;
    private const int Capacity = MidiOffset + MaxMidiEvents * MidiEventBytes;
    private const int TimeoutMs = 150;

    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly EventWaitHandle _inputReady;
    private readonly EventWaitHandle _outputReady;
    private long _lastRoundTripTicks;
    private int _sequence;
    private int _lastInputSequence;

    /// <summary>Duration of the last successful host round trip, in ms.</summary>
    public double LastRoundTripMs =>
        Volatile.Read(ref _lastRoundTripTicks) * 1000.0 / Stopwatch.Frequency;

    private Vst3SharedAudio(string name, bool owner)
    {
        _file = owner
            ? MemoryMappedFile.CreateOrOpen(name + ".shm", Capacity)
            : MemoryMappedFile.OpenExisting(name + ".shm");
        _view = _file.CreateViewAccessor(0, Capacity);
        _inputReady = owner
            ? new EventWaitHandle(false, EventResetMode.AutoReset, name + ".in")
            : EventWaitHandle.OpenExisting(name + ".in");
        _outputReady = owner
            ? new EventWaitHandle(false, EventResetMode.AutoReset, name + ".out")
            : EventWaitHandle.OpenExisting(name + ".out");
        if (owner)
        {
            _view.Write(TempoOffset, BitConverter.DoubleToInt64Bits(120.0));
            _view.Write(TransportOffset, 0);
            _view.Write(TransportResetOffset, 0);
        }
    }

    public void SetTempo(double bpm)
    {
        if (double.IsFinite(bpm) && bpm > 0)
        {
            _view.Write(TempoOffset, BitConverter.DoubleToInt64Bits(bpm));
        }
    }

    public double ReadTempo()
    {
        long bits = _view.ReadInt64(TempoOffset);
        double bpm = BitConverter.Int64BitsToDouble(bits);
        return double.IsFinite(bpm) && bpm > 0 ? bpm : 120.0;
    }

    public void SetTransportState(bool playing) =>
        _view.Write(TransportOffset, playing ? 1 : 0);

    public bool ReadTransportState() => _view.ReadInt32(TransportOffset) != 0;

    public void ResetTransportPosition() =>
        _view.Write(TransportResetOffset, _view.ReadInt32(TransportResetOffset) + 1);

    public void WriteTransportReset(int value) => _view.Write(TransportResetOffset, value);

    public int ReadTransportReset() => _view.ReadInt32(TransportResetOffset);

    public static Vst3SharedAudio Create(string name) => new(name, owner: true);

    public static Vst3SharedAudio Open(string name) => new(name, owner: false);

    public bool Process(float[] samples, int frames) =>
        Process(samples, frames, ReadOnlySpan<Vst3MidiEvent>.Empty);

    public bool Process(float[] samples, int frames, ReadOnlySpan<Vst3MidiEvent> midi)
    {
        if (frames <= 0 || frames > MaxFrames || samples.Length < frames * Channels)
        {
            return false;
        }

        int midiCount = Math.Min(midi.Length, MaxMidiEvents);
        int sequence = ++_sequence;
        _view.Write(0, 1);
        _view.Write(4, frames);
        _view.Write(8, 0);
        _view.Write(12, Channels);
        _view.Write(16, midiCount);
        _view.Write(SequenceOffset, sequence);
        _view.WriteArray(InputOffset, samples, 0, frames * Channels);
        for (int i = 0; i < midiCount; i++)
        {
            Vst3MidiEvent value = midi[i];
            int offset = MidiOffset + i * MidiEventBytes;
            _view.Write(offset, (int)value.Status);
            _view.Write(offset + 4, (int)value.Data1);
            _view.Write(offset + 8, (int)value.Data2);
            _view.Write(offset + 12, value.SampleOffset);
        }

        // A timed-out block can leave a stale output signal behind. Drain it
        // before publishing this request so responses cannot shift by one.
        while (_outputReady.WaitOne(0))
        {
        }

        long callStarted = Stopwatch.GetTimestamp();
        _inputReady.Set();

        long deadline = Environment.TickCount64 + TimeoutMs;
        while (true)
        {
            int remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
            if (remaining <= 0 || !_outputReady.WaitOne(remaining))
            {
                while (_outputReady.WaitOne(0))
                {
                }

                return false;
            }

            if (_view.ReadInt32(SequenceOffset) == sequence)
            {
                break;
            }
        }

        long finished = Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastRoundTripTicks, finished - callStarted);

        int outputFrames = _view.ReadInt32(8);
        int outputChannels = _view.ReadInt32(12);
        if (outputFrames <= 0 || outputFrames > frames || outputChannels != Channels)
        {
            return false;
        }

        _view.ReadArray(OutputOffset, samples, 0, outputFrames * outputChannels);
        return true;
    }

    public bool Receive(float[] destination, out int frames) =>
        Receive(destination, Span<Vst3MidiEvent>.Empty, out frames, out _);

    public bool Receive(
        float[] destination,
        Span<Vst3MidiEvent> midi,
        out int frames,
        out int midiCount)
    {
        frames = 0;
        midiCount = 0;
        if (!_inputReady.WaitOne(Timeout.Infinite))
        {
            return false;
        }

        frames = _view.ReadInt32(4);
        int channels = _view.ReadInt32(12);
        int count = _view.ReadInt32(16);
        _lastInputSequence = _view.ReadInt32(SequenceOffset);
        if (_view.ReadInt32(0) != 1 ||
            frames <= 0 || frames > MaxFrames || channels != Channels ||
            destination.Length < frames * channels ||
            count < 0 || count > MaxMidiEvents || count > midi.Length)
        {
            return false;
        }

        _view.ReadArray(InputOffset, destination, 0, frames * channels);
        for (int i = 0; i < count; i++)
        {
            int offset = MidiOffset + i * MidiEventBytes;
            midi[i] = new Vst3MidiEvent(
                (byte)_view.ReadInt32(offset),
                (byte)_view.ReadInt32(offset + 4),
                (byte)_view.ReadInt32(offset + 8),
                _view.ReadInt32(offset + 12));
        }

        midiCount = count;
        return true;
    }

    public void Send(float[] samples, int frames)
    {
        _view.Write(8, frames);
        _view.Write(12, Channels);
        _view.Write(16, 0);
        _view.Write(SequenceOffset, _lastInputSequence);
        _view.WriteArray(OutputOffset, samples, 0, frames * Channels);
        _outputReady.Set();
    }

    public void Dispose()
    {
        _inputReady.Dispose();
        _outputReady.Dispose();
        _view.Dispose();
        _file.Dispose();
    }
}
