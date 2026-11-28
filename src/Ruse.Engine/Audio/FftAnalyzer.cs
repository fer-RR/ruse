using FftFlat;

namespace Ruse.App.Audio;

/// <summary>
/// Real-input FFT used by the display taps. It keeps the latest window of mono
/// audio, applies a window and produces log-spaced band levels.
/// </summary>
internal sealed class FftAnalyzer
{
    public const int DefaultSampleRate = 48000;
    public const int FftSize = 4096;
    public const int Bands = 256;
    internal const int HopSize = 1536;

    private readonly int _sampleRate;
    private readonly int _fftSize;
    private readonly int _bands;
    private readonly int _hopSize;
    private readonly int _binCount;
    private readonly RealFourierTransform _transform;
    private readonly float[] _ring;
    private readonly double[] _window;
    private readonly double[] _fftBuffer;
    private readonly float[] _levels;
    private readonly (int Start, int End)[] _edges;
    private readonly double _powerScale;

    private int _write;
    private int _filled;
    private int _since;
    private float _peakHz;

    public FftAnalyzer(
        int sampleRate = DefaultSampleRate,
        int fftSize = FftSize,
        int bands = Bands,
        int? hopSize = null,
        bool blackmanHarris = false)
    {
        _sampleRate = sampleRate > 0 ? sampleRate : DefaultSampleRate;
        _fftSize = Math.Max(256, (int)Math.Pow(2, Math.Round(Math.Log2(fftSize))));
        _bands = Math.Max(1, bands);
        _hopSize = Math.Clamp(hopSize ?? HopSize, 1, _fftSize);
        _binCount = (_fftSize / 2) + 1;
        _transform = new RealFourierTransform(_fftSize);
        _ring = new float[_fftSize];
        _window = new double[_fftSize];
        _fftBuffer = new double[_fftSize + 2];
        _levels = new float[_bands];
        _edges = new (int, int)[_bands];

        double sum = 0;
        for (int i = 0; i < _fftSize; i++)
        {
            double x = 2.0 * Math.PI * i / (_fftSize - 1);
            double value = blackmanHarris
                ? 0.35875 - (0.48829 * Math.Cos(x)) + (0.14128 * Math.Cos(2.0 * x)) -
                  (0.01168 * Math.Cos(3.0 * x))
                : 0.5 - (0.5 * Math.Cos(x));
            _window[i] = value;
            sum += value;
        }

        double coherentGain = sum / _fftSize;
        _powerScale = 4.0 / (_fftSize * (double)_fftSize * coherentGain * coherentGain);

        double ratio = 20000.0 / 20.0;
        for (int band = 0; band < _bands; band++)
        {
            double low = 20.0 * Math.Pow(ratio, band / (double)_bands);
            double high = 20.0 * Math.Pow(ratio, (band + 1) / (double)_bands);
            int start = Math.Clamp((int)Math.Floor(low * _fftSize / _sampleRate), 1, _binCount - 2);
            int end = Math.Clamp((int)Math.Ceiling(high * _fftSize / _sampleRate), start + 1, _binCount - 1);
            _edges[band] = (start, end);
        }
    }

    public int FftLength => _fftSize;
    public int BandCount => _bands;
    public int HopFrames => _hopSize;
    public ReadOnlySpan<float> Levels => _levels;
    public float PeakHz => _peakHz;

    /// <summary>Adds interleaved stereo audio and returns true when a new frame was analyzed.</summary>
    public bool Add(ReadOnlySpan<float> samples, int frames)
    {
        if (frames <= 0 || samples.Length < frames * 2) return false;
        for (int frame = 0; frame < frames; frame++)
        {
            int index = frame * 2;
            float mono = (samples[index] + samples[index + 1]) * 0.5f;
            _ring[_write] = mono;
            _write++;
            if (_write == _fftSize) _write = 0;
            if (_filled < _fftSize) _filled++;
            _since++;
        }

        if (_filled < _fftSize || _since < _hopSize) return false;
        _since = 0;
        Analyze();
        return true;
    }

    private void Analyze()
    {
        int index = _write;
        for (int i = 0; i < _fftSize; i++)
        {
            _fftBuffer[i] = _ring[index] * _window[i];
            index++;
            if (index == _fftSize) index = 0;
        }

        _fftBuffer[_fftSize] = 0.0;
        _fftBuffer[_fftSize + 1] = 0.0;
        var spectrum = _transform.Forward(_fftBuffer);

        int peakBin = 1;
        double peakPower = 0.0;
        for (int bin = 1; bin < spectrum.Length - 1; bin++)
        {
            double real = spectrum[bin].Real;
            double imaginary = spectrum[bin].Imaginary;
            double power = (real * real) + (imaginary * imaginary);
            if (power > peakPower)
            {
                peakPower = power;
                peakBin = bin;
            }
        }

        _peakHz = peakHz(peakBin);

        for (int band = 0; band < _bands; band++)
        {
            var (start, end) = _edges[band];
            // The peak bin keeps a narrow tone visible in a wide log band; an
            // average would dilute it by the band's bin count at high frequencies.
            double bandPeak = 0.0;
            for (int bin = start; bin < end; bin++)
            {
                double real = spectrum[bin].Real;
                double imaginary = spectrum[bin].Imaginary;
                double power = _powerScale * ((real * real) + (imaginary * imaginary));
                if (power > bandPeak) bandPeak = power;
            }

            _levels[band] = (float)(10.0 * Math.Log10(bandPeak + 1e-12));
        }
    }

    private float peakHz(int bin) => bin * _sampleRate / (float)_fftSize;
}
