using System.Runtime.InteropServices;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>
/// Adds first-order triangular (TPDF) dither at the 16-bit quantizer step.
/// Wrap the float mix only when the device will quantize to 16-bit PCM; the
/// provider passes audio through untouched when disabled or when the endpoint
/// is float/24-bit.
/// </summary>
public sealed class TpdfDitherWaveProvider : IWaveProvider
{
    private const float SixteenBitStep = 1f / 32768f;

    private readonly IWaveProvider _source;
    private readonly Func<bool> _enabled;
    private uint _state;

    public TpdfDitherWaveProvider(
        IWaveProvider source,
        Func<bool>? enabled = null,
        uint seed = 0x9E3779B9u)
    {
        if (source.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat ||
            source.WaveFormat.BitsPerSample != 32)
        {
            throw new ArgumentException(
                "TPDF dither expects a 32-bit float source.", nameof(source));
        }

        _source = source;
        _enabled = enabled ?? (() => true);
        _state = seed == 0 ? 0x9E3779B9u : seed;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    /// <summary>
    /// True when a device/mix format is 16-bit PCM, including the extensible
    /// PCM variant. Float and 24-bit formats are deliberately excluded.
    /// </summary>
    public static bool IsSixteenBitPcm(WaveFormat format)
    {
        if (format.BitsPerSample != 16)
        {
            return false;
        }

        return format.Encoding == WaveFormatEncoding.Pcm ||
            (format is WaveFormatExtensible extensible &&
             extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_PCM);
    }

    public int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public int Read(Span<byte> buffer)
    {
        int read = _source.Read(buffer);
        if (read <= 0 || !_enabled())
        {
            return read;
        }

        // The source must return whole samples. A partial trailing sample is
        // left untouched rather than shuffled.
        int usable = read - read % sizeof(float);
        var samples = MemoryMarshal.Cast<byte, float>(buffer[..usable]);
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] += NextTriangular() * SixteenBitStep;
        }

        return read;
    }

    private float NextTriangular()
    {
        // Two independent uniform [0,1) values produce triangular noise in
        // [-1, 1] LSB. Xorshift32 is allocation-free and adequate here; Read
        // is only called from the output consumer thread.
        uint x = _state;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _state = x;
        float a = (x & 0xFFFFFF) * (1f / 0x1000000);

        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _state = x;
        float b = (x & 0xFFFFFF) * (1f / 0x1000000);

        return a - b;
    }
}
