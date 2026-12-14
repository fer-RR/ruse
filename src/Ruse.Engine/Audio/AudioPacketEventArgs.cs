namespace Ruse.App.Audio;

/// <summary>
/// Reusable capture packet payload. The capture thread sets the buffer and
/// length before every event, so the steady state does not allocate a new
/// event-args object for each audio block.
/// </summary>
public sealed class AudioPacketEventArgs : EventArgs
{
    public byte[] Buffer { get; private set; } = Array.Empty<byte>();
    public int BytesRecorded { get; private set; }

    /// <summary>True when the capture endpoint reported a timestamp gap.</summary>
    public bool Discontinuity { get; private set; }

    /// <summary>Endpoint frame position of the first frame, or 0 without timestamps.</summary>
    public long DevicePosition { get; private set; }

    /// <summary>QPC timestamp in 100-ns units, or 0 without timestamps.</summary>
    public long QpcPosition { get; private set; }

    /// <summary>True when the capture provided a usable device/QPC pair.</summary>
    public bool HasTimestamps { get; private set; }

    public ReadOnlySpan<byte> BufferSpan => Buffer.AsSpan(0, BytesRecorded);

    public void Set(
        byte[] buffer,
        int bytesRecorded,
        bool discontinuity = false,
        long devicePosition = 0,
        long qpcPosition = 0,
        bool hasTimestamps = false)
    {
        Buffer = buffer;
        BytesRecorded = bytesRecorded;
        Discontinuity = discontinuity;
        DevicePosition = devicePosition;
        QpcPosition = qpcPosition;
        HasTimestamps = hasTimestamps;
    }
}
