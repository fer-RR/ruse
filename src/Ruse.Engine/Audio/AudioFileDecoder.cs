using System.Buffers.Binary;
using NAudio.Vorbis;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>
/// Opens the audio formats Ruse supports through one decoder. WAV, MP3, FLAC,
/// AIFF, M4A and WMA use NAudio's file reader; Ogg Vorbis uses NVorbis.
/// Ogg Opus is not handled by either decoder.
/// </summary>
public sealed class AudioFileDecoder : ISampleProvider, IDisposable
{
    private readonly WaveStream _stream;
    private readonly ISampleProvider _samples;
    private readonly uint _channelMask;
    private readonly bool _hasChannelMask;

    public AudioFileDecoder(string path)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".ogg":
            case ".oga":
                if (IsOggOpus(path))
                {
                    throw new NotSupportedException(
                        "Ogg Opus files are not supported yet. Convert the file to WAV, FLAC or Ogg Vorbis.");
                }

                _stream = new VorbisWaveReader(path);
                break;
            case ".opus":
                throw new NotSupportedException(
                    "Ogg Opus files are not supported yet. Convert the file to WAV, FLAC or Ogg Vorbis.");
            default:
                _stream = new AudioFileReader(path);
                break;
        }

        _samples = _stream as ISampleProvider ?? _stream.ToSampleProvider();
        _channelMask = ReadWavChannelMask(path, out _hasChannelMask);
    }

    public WaveFormat WaveFormat => _samples.WaveFormat;
    public uint ChannelMask => _channelMask;
    public bool HasChannelMask => _hasChannelMask;
    public double TotalSeconds => _stream.TotalTime.TotalSeconds;

    public TimeSpan CurrentTime
    {
        get => _stream.CurrentTime;
        set => _stream.CurrentTime = value;
    }

    public long Position
    {
        get => _stream.Position;
        set => _stream.Position = value;
    }

    public int Read(Span<float> buffer) => _samples.Read(buffer);

    public void Dispose() => _stream.Dispose();

    /// <summary>
    /// Reads the speaker mask from a WAV/RF64 fmt chunk. AudioFileReader
    /// normalizes its output to interleaved float and drops the mask, so the
    /// original file header is the only place the render layout survives.
    /// </summary>
    private static uint ReadWavChannelMask(string path, out bool hasChannelMask)
    {
        hasChannelMask = false;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length < 20)
            {
                return 0;
            }

            Span<byte> header = stackalloc byte[12];
            if (stream.Read(header) != header.Length ||
                !(header[..4].SequenceEqual("RIFF"u8) || header[..4].SequenceEqual("RF64"u8)) ||
                !header[8..12].SequenceEqual("WAVE"u8))
            {
                return 0;
            }

            Span<byte> chunk = stackalloc byte[8];
            Span<byte> fmt = stackalloc byte[40];
            long position = 12;
            while (position + 8 <= stream.Length)
            {
                stream.Position = position;
                if (stream.Read(chunk) != chunk.Length)
                {
                    return 0;
                }

                uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                long dataStart = position + 8;
                if (chunk[..4].SequenceEqual("fmt "u8))
                {
                    int readSize = (int)Math.Min(size, (uint)fmt.Length);
                    if (readSize < 24)
                    {
                        return 0;
                    }

                    stream.Position = dataStart;
                    int read = stream.Read(fmt[..readSize]);
                    if (read < 24 ||
                        BinaryPrimitives.ReadUInt16LittleEndian(fmt) != 0xFFFE)
                    {
                        return 0;
                    }

                    hasChannelMask = true;
                    return BinaryPrimitives.ReadUInt32LittleEndian(fmt[20..]);
                }

                position = dataStart + size + (size & 1);
            }
        }
        catch
        {
            // A malformed header must not stop playback; fall back to the
            // channel count and the conventional speaker order.
        }

        return 0;
    }

    private static bool IsOggOpus(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[1024];
            int read = stream.Read(header);
            return header[..read].IndexOf("OpusHead"u8) >= 0;
        }
        catch
        {
            return false;
        }
    }
}
