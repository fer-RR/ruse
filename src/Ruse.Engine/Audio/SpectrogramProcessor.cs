using System.Collections.Concurrent;

namespace Ruse.App.Audio;

/// <summary>Pass-through tap that keeps a short scrolling FFT history.</summary>
public sealed class SpectrogramProcessor : IAudioProcessor, IParameterizedProcessor, ITapProcessor, INativeProcessor
{
    public const string Id = "spectrogram";
    public const string TapParameterName = "__tap";
    public const int Columns = 256;
    private static readonly int[] HistoryOptions = [128, 256, 512, 1024];

    private static readonly ConcurrentDictionary<int, SpectrogramTap> Taps = new();
    private static int _nextTapId = Random.Shared.Next(1, 1_000_000);

    private volatile float _tapId;
    private volatile float _contrast = 1f;
    private volatile float _floor = -100f;
    private volatile float _ceiling = -30f;
    private volatile int _palette;
    private volatile int _quality;
    private volatile int _history = 1;

    public SpectrogramProcessor()
    {
        Parameters = new[]
        {
            new AudioParameter
            {
                Name = TapParameterName,
                Min = 0,
                Max = 16_000_000,
                IsInteger = true,
                Get = () => _tapId,
                Set = value => _tapId = Math.Clamp(MathF.Round(value), 0, 16_000_000),
            },
            new AudioParameter
            {
                Name = "Contrast",
                Min = 0.5f,
                Max = 2.5f,
                Default = 1f,
                Get = () => _contrast,
                Set = value => _contrast = Math.Clamp(value, 0.5f, 2.5f),
                Unit = "x",
            },
            new AudioParameter
            {
                Name = "Quality",
                Min = 0,
                Max = 2,
                Default = 0,
                IsInteger = true,
                IsChoice = true,
                Options = ["Standard", "High", "Ultra"],
                Get = () => _quality,
                Set = value => _quality = Math.Clamp((int)MathF.Round(value), 0, 2),
            },
            new AudioParameter
            {
                Name = "History",
                Min = 0,
                Max = 3,
                Default = 1,
                IsInteger = true,
                IsChoice = true,
                Options = ["128 columns", "256 columns", "512 columns", "1024 columns"],
                Get = () => _history,
                Set = value => _history = Math.Clamp((int)MathF.Round(value), 0, 3),
            },
            new AudioParameter
            {
                Name = "Floor",
                Min = -140f,
                Max = -20f,
                Default = -100f,
                Get = () => _floor,
                Set = value => _floor = Math.Clamp(value, -140f, -20f),
                Unit = "dB",
            },
            new AudioParameter
            {
                Name = "Ceiling",
                Min = -60f,
                Max = 0f,
                Default = -30f,
                Get = () => _ceiling,
                Set = value => _ceiling = Math.Clamp(value, -60f, 0f),
                Unit = "dB",
            },
            new AudioParameter
            {
                Name = "Palette",
                Min = 0,
                Max = 1,
                Default = 0,
                IsInteger = true,
                IsChoice = true,
                Options = ["Classic", "Viridis"],
                Get = () => _palette,
                Set = value => _palette = Math.Clamp((int)MathF.Round(value), 0, 1),
            },
        };
    }

    public string TypeId => Id;
    public string DisplayName => "Spectrogram";
    public IReadOnlyList<AudioParameter> Parameters { get; }
    public int TapId => (int)MathF.Round(_tapId);
    public float Contrast => _contrast;
    public float Floor => _floor;
    public float Ceiling => _ceiling;
    public int Palette => _palette;
    public int Quality => _quality;
    public int HistoryColumns => HistoryOptions[Math.Clamp(_history, 0, HistoryOptions.Length - 1)];

    public void SetTapId(int id)
    {
        _tapId = id;
        if (id > 0) Taps.GetOrAdd(id, _ => new SpectrogramTap(AudioEngineConfig.SampleRate));
    }

    public void Process(Span<float> samples, int frames) =>
        WriteTap(TapId, samples, frames, Contrast, Floor, Ceiling, Quality, HistoryColumns);

    public void ConfigureNative(int sampleRate, int channels)
    {
        if (TapId > 0)
        {
            Taps[TapId] = new SpectrogramTap(sampleRate);
        }
    }

    public static void WriteTap(int id, ReadOnlySpan<float> samples, int frames,
        float contrast, float floor, float ceiling, int quality, int historyColumns = Columns)
    {
        if (Taps.TryGetValue(id, out var tap))
        {
            tap.Write(samples, frames, contrast, floor, ceiling, quality, historyColumns);
        }
    }

    public void Reset()
    {
        if (TapId > 0)
        {
            Taps[TapId] = new SpectrogramTap(AudioEngineConfig.SampleRate);
        }
    }

    public static byte[]? GetColumns(int id) =>
        Taps.TryGetValue(id, out var tap) ? tap.Snapshot() : null;

    public static SpectrogramUpdate? GetUpdate(int id, long since) =>
        Taps.TryGetValue(id, out var tap) ? tap.SnapshotSince(since) : null;

    public static float GetPeakHz(int id) =>
        Taps.TryGetValue(id, out var tap) ? tap.PeakHz : 0f;

    public static int GetBands(int id) =>
        Taps.TryGetValue(id, out var tap) ? tap.Bands : FftAnalyzer.Bands;

    public static int GetCapacity(int id) =>
        Taps.TryGetValue(id, out var tap) ? tap.Capacity : Columns;

    public static double GetWindowSeconds(int id) =>
        Taps.TryGetValue(id, out var tap)
            ? tap.WindowSeconds
            : SpectrogramProcessor.Columns * FftAnalyzer.HopSize / (double)FftAnalyzer.DefaultSampleRate;

    public static int NextTapId() => Interlocked.Increment(ref _nextTapId);
    public static void RemoveTap(int id) => Taps.TryRemove(id, out _);
}

public readonly record struct SpectrogramUpdate(byte[] Data, int Count, long Total, bool Full, int Bands);

internal sealed class SpectrogramTap
{
    private readonly object _lock = new();
    private readonly int _sampleRate;
    private FftAnalyzer _fft;
    private byte[] _columns;
    private int _bands = FftAnalyzer.Bands;
    private int _capacity = SpectrogramProcessor.Columns;
    private int _quality = -1;
    private int _write;
    private long _totalColumns;

    public SpectrogramTap(int sampleRate = FftAnalyzer.DefaultSampleRate)
    {
        _sampleRate = sampleRate;
        _fft = new FftAnalyzer(sampleRate);
        _columns = new byte[_capacity * _bands];
    }

    public float PeakHz
    {
        get { lock (_lock) return _fft.PeakHz; }
    }

    public int Bands
    {
        get { lock (_lock) return _bands; }
    }

    public int Capacity
    {
        get { lock (_lock) return _capacity; }
    }

    public double WindowSeconds
    {
        get
        {
            lock (_lock)
            {
                return _capacity * (double)_fft.HopFrames / _sampleRate;
            }
        }
    }

    public void Write(ReadOnlySpan<float> samples, int frames,
        float contrast, float floor, float ceiling, int quality, int historyColumns = SpectrogramProcessor.Columns)
    {
        float low = Math.Min(floor, ceiling - 1f);
        float high = Math.Max(ceiling, low + 1f);
        float curve = 1f / Math.Clamp(contrast, 0.5f, 2.5f);

        lock (_lock)
        {
            EnsureQuality(quality);
            EnsureCapacity(historyColumns);
            if (!_fft.Add(samples, frames)) return;
            var levels = _fft.Levels;
            int offset = _write * _bands;
            for (int band = 0; band < _bands; band++)
            {
                float normalized = (Math.Clamp(levels[band], low, high) - low) / (high - low);
                int value = (int)MathF.Round(MathF.Pow(normalized, curve) * 255f);
                _columns[offset + band] = (byte)Math.Clamp(value, 0, 255);
            }

            _write = (_write + 1) % _capacity;
            _totalColumns++;
        }
    }

    private void EnsureQuality(int quality)
    {
        if (quality == _quality)
        {
            return;
        }

        var (fftSize, bands, hopSize, blackmanHarris) = quality switch
        {
            1 => (8192, 512, 1600, true),
            2 => (16384, 1024, 2048, true),
            _ => (4096, 256, FftAnalyzer.HopSize, false),
        };

        _bands = bands;
        _fft = new FftAnalyzer(_sampleRate, fftSize, bands, hopSize, blackmanHarris);
        _columns = new byte[_capacity * _bands];
        _write = 0;
        _totalColumns = 0;
        _quality = quality;
    }

    private void EnsureCapacity(int columns)
    {
        int next = Math.Clamp(columns, 128, 1024);
        if (next == _capacity) return;
        _capacity = next;
        _columns = new byte[_capacity * _bands];
        _write = 0;
        _totalColumns = 0;
    }

    public SpectrogramUpdate? SnapshotSince(long since)
    {
        lock (_lock)
        {
            long total = _totalColumns;
            if (since < 0 || total < since || total - since > _capacity)
            {
                var full = new byte[_columns.Length];
                int first = _capacity - _write;
                Array.Copy(_columns, _write * _bands, full, 0, first * _bands);
                if (_write > 0)
                {
                    Array.Copy(_columns, 0, full, first * _bands, _write * _bands);
                }

                return new SpectrogramUpdate(
                    full, _capacity, total, true, _bands);
            }

            int count = (int)(total - since);
            if (count <= 0)
            {
                return null;
            }

            var data = new byte[count * _bands];
            int start = (_write - count + _capacity) % _capacity;
            int dataOffset = 0;
            for (int column = 0; column < count; column++)
            {
                int source = (start + column) % _capacity;
                Array.Copy(_columns, source * _bands, data, dataOffset, _bands);
                dataOffset += _bands;
            }

            return new SpectrogramUpdate(data, count, total, false, _bands);
        }
    }

    public byte[] Snapshot()
    {
        lock (_lock)
        {
            var result = new byte[_columns.Length];
            int first = _capacity - _write;
            Array.Copy(_columns, _write * _bands, result, 0, first * _bands);
            if (_write > 0)
            {
                Array.Copy(_columns, 0, result, first * _bands, _write * _bands);
            }

            return result;
        }
    }
}
