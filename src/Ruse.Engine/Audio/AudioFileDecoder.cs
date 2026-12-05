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
    }

    public WaveFormat WaveFormat => _samples.WaveFormat;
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
