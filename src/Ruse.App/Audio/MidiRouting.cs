namespace Ruse.App.Audio;

public static class MidiRouting
{
    /// <summary>A negative channel filter means omni; otherwise 0-15 must match.</summary>
    public static bool AcceptsChannel(int filter, int channel) =>
        filter < 0 || filter == channel;

    /// <summary>
    /// Sends All Sound Off, All Notes Off, Sustain Off and a pitch-bend reset
    /// on every channel. Safe to call when a filter, device or transport changes
    /// so a dropped note-off cannot leave the plugin sounding or bent.
    /// </summary>
    public static void EnqueueAllNotesOff(Action<byte, byte, byte> enqueue)
    {
        for (int channel = 0; channel < 16; channel++)
        {
            byte status = (byte)(0xB0 | channel);
            enqueue(status, 120, 0);
            enqueue(status, 123, 0);
            enqueue(status, 64, 0);
            enqueue((byte)(0xE0 | channel), 0, 64);
        }
    }

    /// <summary>
    /// Allocation-free panic path for the render thread. The generic overload
    /// above allocates a closure when the caller captures state.
    /// </summary>
    public static void EnqueueAllNotesOff(IVst3Processor processor, bool realtime)
    {
        for (int channel = 0; channel < 16; channel++)
        {
            byte status = (byte)(0xB0 | channel);
            if (realtime)
            {
                processor.EnqueueMidiRealtime(status, 120, 0);
                processor.EnqueueMidiRealtime(status, 123, 0);
                processor.EnqueueMidiRealtime(status, 64, 0);
                processor.EnqueueMidiRealtime((byte)(0xE0 | channel), 0, 64);
            }
            else
            {
                processor.EnqueueMidi(status, 120, 0);
                processor.EnqueueMidi(status, 123, 0);
                processor.EnqueueMidi(status, 64, 0);
                processor.EnqueueMidi((byte)(0xE0 | channel), 0, 64);
            }
        }
    }
}
