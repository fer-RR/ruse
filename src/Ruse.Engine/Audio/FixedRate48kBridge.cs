using System.Runtime.InteropServices;

namespace Ruse.App.Audio;

/// <summary>
/// Streams stereo graph audio to and from a fixed 48 kHz processor using the
/// graph's windowed-sinc converter. The native path is left untouched when the
/// graph already runs at 48 kHz.
/// </summary>
internal sealed class FixedRate48kBridge
{
    public const int ModelSampleRate = 48000;

    private readonly int _graphRate;
    private readonly FormatConverter? _to48;
    private readonly FormatConverter? _from48;
    private readonly List<float> _to48Buffer = new(8192);
    private readonly List<float> _from48Buffer = new(8192);
    private readonly FloatRingBuffer _outputRing = new(16384 * 2, 2);

    public FixedRate48kBridge(int graphRate)
    {
        _graphRate = graphRate > 0 ? graphRate : AudioEngineConfig.SampleRate;
        if (_graphRate == ModelSampleRate)
        {
            return;
        }

        _to48 = new FormatConverter(
            2, _graphRate, ModelSampleRate, FormatConverterQuality.Auto,
            channelMode: SourceChannelMode.StereoPair);
        _from48 = new FormatConverter(
            2, ModelSampleRate, _graphRate, FormatConverterQuality.Auto,
            channelMode: SourceChannelMode.StereoPair);
        _to48.PrepareResampler();
        _from48.PrepareResampler();
        int to48Latency = (int)Math.Ceiling(
            _to48.LatencyMilliseconds * _graphRate / 1000.0);
        int from48Latency = (int)Math.Ceiling(
            _from48.LatencyMilliseconds * _graphRate / 1000.0);
        ConversionLatencyFrames = Math.Max(0, to48Latency + from48Latency);
    }

    public bool IsNative => _graphRate == ModelSampleRate;

    public int GraphSampleRate => _graphRate;

    /// <summary>Combined conversion delay in graph frames.</summary>
    public int ConversionLatencyFrames { get; }

    /// <summary>Converts one graph-rate stereo block to 48 kHz. The span is valid until the next call.</summary>
    public ReadOnlySpan<float> ConvertTo48(ReadOnlySpan<float> graphInput, int frames)
    {
        if (IsNative || frames <= 0)
        {
            return ReadOnlySpan<float>.Empty;
        }

        _to48Buffer.Clear();
        int neededFloats = (int)Math.Ceiling(
            frames * ((double)ModelSampleRate / _graphRate)) * 2 + 256;
        _to48Buffer.EnsureCapacity(neededFloats);
        _to48!.Convert(graphInput[..(frames * 2)], _to48Buffer);
        return CollectionsMarshal.AsSpan(_to48Buffer);
    }

    /// <summary>
    /// Converts a 48 kHz stereo block back to the graph rate, queues it and
    /// reads exactly <paramref name="graphFrames"/> frames (zero-padding while
    /// the converter pipeline primes).
    /// </summary>
    public void ConvertFrom48AndDrain(
        ReadOnlySpan<float> input48,
        int frames48,
        Span<float> graphOutput,
        int graphFrames)
    {
        int wanted = Math.Max(0, graphFrames) * 2;
        if (wanted == 0)
        {
            return;
        }

        if (IsNative)
        {
            int copy = Math.Min(wanted, Math.Max(0, frames48) * 2);
            if (copy > 0)
            {
                input48[..copy].CopyTo(graphOutput);
            }

            if (copy < wanted)
            {
                graphOutput[copy..wanted].Clear();
            }

            return;
        }

        if (frames48 > 0)
        {
            _from48Buffer.Clear();
            int neededFloats = (int)Math.Ceiling(
                frames48 * ((double)_graphRate / ModelSampleRate)) * 2 + 256;
            _from48Buffer.EnsureCapacity(neededFloats);
            _from48!.Convert(input48[..(frames48 * 2)], _from48Buffer);
            if (_from48Buffer.Count > 0)
            {
                _outputRing.Write(CollectionsMarshal.AsSpan(_from48Buffer));
            }
        }

        int read = _outputRing.Read(graphOutput[..wanted]);
        if (read < wanted)
        {
            graphOutput[read..wanted].Clear();
        }
    }

    public void Reset()
    {
        _to48Buffer.Clear();
        _from48Buffer.Clear();
        _outputRing.Clear();
        _to48?.Reset();
        _from48?.Reset();
    }
}
