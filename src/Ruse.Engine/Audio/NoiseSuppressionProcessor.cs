using System.Collections.Concurrent;
using System.IO;
using Vector = System.Numerics.Vector<float>;
using NAudio.Dsp;
using NAudio.Effects;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Ruse.App.Audio;

/// <summary>
/// NAudio's adaptive spectral suppressor plus a static profile filter built from
/// a recorded noise-floor file. The profile is a lightweight average magnitude
/// spectrum; the Remove parameter controls how much of it is subtracted.
/// </summary>
public sealed class NoiseSuppressionProcessor : IAudioProcessor, IParameterizedProcessor, INoiseProfileProcessor
{
    public const string Id = "noise-suppression";

    private readonly NaudioEffectProcessor _inner;
    private readonly AudioParameter[] _parameters;
    private readonly float[] _historyLeft = new float[NoiseProfileAnalyzer.FirTaps];
    private readonly float[] _historyRight = new float[NoiseProfileAnalyzer.FirTaps];
    private int _historyPosition;
    private int _resetRequested;
    private float[]? _profile;
    private FirKernel? _fir;
    private float _removePercent = 50f;

    private sealed class FirKernel
    {
        public required float[] Taps { get; init; }
        public required float[] Reversed { get; init; }
    }
    private string? _noiseProfilePath;
    private string _noiseProfileName = "";
    private string? _noiseProfileError;
    private float[]? _calibrationBuffer;
    private int _calibrationFrames;
    private int _calibrationTargetFrames;
    private int _calibrationSampleRate = 48000;
    private int _calibrationActive;
    private int _calibrationCancelled;
    private Thread? _calibrationThread;

    public NoiseSuppressionProcessor()
    {
        _inner = new NaudioEffectProcessor(Id, "Noise suppression", new NoiseSuppressionEffect());
        var parameters = new List<AudioParameter>(_inner.Parameters)
        {
            new AudioParameter
            {
                Name = "Remove",
                Min = 0f,
                Max = 100f,
                Default = 50f,
                Unit = "%",
                IsInteger = true,
                Get = () => _removePercent,
                Set = SetRemove,
            },
        };
        _parameters = parameters.ToArray();
    }

    public string TypeId => Id;
    public string DisplayName => "Noise suppression";
    public IReadOnlyList<AudioParameter> Parameters => _parameters;

    public int LatencySamples =>
        _inner.LatencySamples + (Volatile.Read(ref _fir) != null ? NoiseProfileAnalyzer.FirLatency : 0);

    public string? NoiseProfilePath => _noiseProfilePath;
    public string NoiseProfileName => _noiseProfileName;
    public string? NoiseProfileError => _noiseProfileError;
    public bool HasNoiseProfile => _profile != null;
    public bool IsCalibrating => Volatile.Read(ref _calibrationActive) != 0;

    public void LoadNoiseProfile(string path)
    {
        try
        {
            var profile = NoiseProfileAnalyzer.Analyze(path);
            _profile = profile;
            _noiseProfilePath = path;
            _noiseProfileName = Path.GetFileName(path);
            _noiseProfileError = null;
            RebuildKernel();
            Interlocked.Exchange(ref _resetRequested, 1);
        }
        catch (Exception ex)
        {
            _noiseProfileError = ex.Message;
            throw;
        }
    }

    public bool StartLiveCalibration(float seconds = 3f)
    {
        if (Interlocked.CompareExchange(ref _calibrationActive, 1, 0) != 0)
        {
            return false;
        }

        _calibrationSampleRate = AudioEngineConfig.SampleRate > 0
            ? AudioEngineConfig.SampleRate
            : 48000;
        _calibrationTargetFrames = (int)(Math.Clamp(seconds, 1f, 10f) *
            _calibrationSampleRate);
        Interlocked.Exchange(ref _calibrationCancelled, 0);
        _calibrationFrames = 0;
        _calibrationBuffer = new float[_calibrationTargetFrames * 2];
        _noiseProfileError = null;
        _calibrationThread = new Thread(CalibrationWorker)
        {
            IsBackground = true,
            Name = "NoiseCalibration",
        };
        _calibrationThread.Start();
        return true;
    }

    private void CalibrationWorker()
    {
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref _calibrationActive) != 0 &&
               Volatile.Read(ref _calibrationFrames) < _calibrationTargetFrames &&
               timeout.Elapsed < TimeSpan.FromSeconds(15))
        {
            Thread.Sleep(50);
        }

        try
        {
            int frames = Volatile.Read(ref _calibrationFrames);
            float[]? buffer = _calibrationBuffer;
            if (Volatile.Read(ref _calibrationActive) == 0 || buffer == null || frames < _calibrationTargetFrames)
            {
                if (Volatile.Read(ref _calibrationCancelled) == 0)
                {
                    _noiseProfileError = "Calibration did not receive enough live audio.";
                }

                return;
            }

            float[] profile = NoiseProfileAnalyzer.AnalyzeSamples(
                buffer, frames, 2, _calibrationSampleRate);
            _profile = profile;
            _noiseProfilePath = null;
            _noiseProfileName = "Live calibration";
            _noiseProfileError = null;
            RebuildKernel();
            Interlocked.Exchange(ref _resetRequested, 1);
        }
        catch (Exception ex)
        {
            _noiseProfileError = ex.Message;
        }
        finally
        {
            Volatile.Write(ref _calibrationActive, 0);
            _calibrationBuffer = null;
            Interlocked.Exchange(ref _calibrationCancelled, 0);
        }
    }

    /// <summary>Cancels a running live calibration without publishing a new profile.</summary>
    public void CancelLiveCalibration()
    {
        Interlocked.Exchange(ref _calibrationCancelled, 1);
        Interlocked.Exchange(ref _calibrationActive, 0);
    }

    public void ClearNoiseProfile()
    {
        _profile = null;
        Volatile.Write(ref _fir, null);
        _noiseProfilePath = null;
        _noiseProfileName = "";
        _noiseProfileError = null;
        Interlocked.Exchange(ref _resetRequested, 1);
    }

    public void Process(Span<float> samples, int frames)
    {
        if (Volatile.Read(ref _calibrationActive) != 0)
        {
            int start = Volatile.Read(ref _calibrationFrames);
            int take = Math.Min(frames, _calibrationTargetFrames - start);
            if (take > 0 && _calibrationBuffer is { } buffer)
            {
                samples[..(take * 2)].CopyTo(buffer.AsSpan(start * 2));
                Volatile.Write(ref _calibrationFrames, start + take);
            }
        }

        _inner.Process(samples, frames);

        var fir = Volatile.Read(ref _fir);
        if (fir == null)
        {
            return;
        }

        if (Interlocked.Exchange(ref _resetRequested, 0) != 0)
        {
            Array.Clear(_historyLeft);
            Array.Clear(_historyRight);
            _historyPosition = 0;
        }

        float[] taps = fir.Taps;
        float[] reversed = fir.Reversed;
        int tapCount = taps.Length;
        for (int frame = 0; frame < frames; frame++)
        {
            int index = frame * 2;
            _historyLeft[_historyPosition] = samples[index];
            _historyRight[_historyPosition] = samples[index + 1];

            int olderStart = _historyPosition + 1;
            int olderCount = tapCount - olderStart;
            int newerCount = olderStart;
            float sumLeft = 0f;
            float sumRight = 0f;
            if (olderCount > 0)
            {
                sumLeft += Dot(_historyLeft, olderStart, reversed, 0, olderCount);
                sumRight += Dot(_historyRight, olderStart, reversed, 0, olderCount);
            }

            if (newerCount > 0)
            {
                sumLeft += Dot(_historyLeft, 0, reversed, olderCount, newerCount);
                sumRight += Dot(_historyRight, 0, reversed, olderCount, newerCount);
            }

            samples[index] = sumLeft;
            samples[index + 1] = sumRight;
            _historyPosition = olderStart == tapCount ? 0 : olderStart;
        }
    }

    public void Reset()
    {
        _inner.Reset();
        Interlocked.Exchange(ref _resetRequested, 1);
    }

    private void SetRemove(float value)
    {
        _removePercent = Math.Clamp(value, 0f, 100f);
        RebuildKernel();
    }

    private void RebuildKernel()
    {
        var profile = _profile;
        if (profile == null)
        {
            Volatile.Write(ref _fir, null);
            return;
        }

        float[] taps = NoiseProfileAnalyzer.BuildKernel(
            profile, _removePercent / 100f, AudioEngineConfig.SampleRate);
        var reversed = new float[taps.Length];
        for (int i = 0; i < taps.Length; i++)
        {
            reversed[i] = taps[taps.Length - 1 - i];
        }

        Volatile.Write(ref _fir, new FirKernel { Taps = taps, Reversed = reversed });
    }

    private static float Dot(
        float[] history, int historyOffset, float[] kernel, int kernelOffset, int count)
    {
        int i = 0;
        Vector vector = Vector.Zero;
        int width = Vector.Count;
        for (; i + width <= count; i += width)
        {
            vector += new Vector(history, historyOffset + i) *
                      new Vector(kernel, kernelOffset + i);
        }

        float sum = 0f;
        for (int lane = 0; lane < width; lane++)
        {
            sum += vector[lane];
        }

        for (; i < count; i++)
        {
            sum += history[historyOffset + i] * kernel[kernelOffset + i];
        }

        return sum;
    }
}

/// <summary>
/// Lightweight noise-floor analysis and FIR design. Only the first few seconds
/// of the file are used, with a 1024-point FFT and a 257-tap linear-phase
/// filter, so loading and processing stay cheap.
/// </summary>
internal static class NoiseProfileAnalyzer
{
    internal const int FirTaps = 257;
    internal const int FirLatency = (FirTaps - 1) / 2;

    private const int FftSize = 1024;
    private const int FftLog2 = 10;
    private const int BinCount = FftSize / 2 + 1;
    private const int Hop = FftSize / 2;
    private const int TargetSampleRate = 48000;
    private const int MaxSeconds = 5;

    private static readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, float[] Profile)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static float[] Analyze(string path)
    {
        var file = new FileInfo(path);
        if (Cache.TryGetValue(path, out var cached) && cached.LastWriteUtc == file.LastWriteTimeUtc)
        {
            return cached.Profile;
        }

        using var reader = new AudioFileReader(path);
        ISampleProvider source = reader;
        if (source.WaveFormat.SampleRate != TargetSampleRate)
        {
            source = new WdlResamplingSampleProvider(source, TargetSampleRate);
        }

        int channels = Math.Max(1, source.WaveFormat.Channels);
        var window = BuildWindow(FftSize);
        var complex = new Complex[FftSize];
        var accumulator = new double[BinCount];
        var samples = new float[FftSize * channels];
        int framesProcessed = 0;
        int totalFrames = 0;
        int maxFrames = TargetSampleRate * MaxSeconds;
        int valid = ReadFrames(source, samples, 0, FftSize);

        while (valid > 0)
        {
            int windowFrames = Math.Min(valid, FftSize);
            for (int i = 0; i < FftSize; i++)
            {
                float mono = 0f;
                if (i < windowFrames)
                {
                    int offset = i * channels;
                    for (int channel = 0; channel < channels; channel++)
                    {
                        mono += samples[offset + channel];
                    }

                    mono /= channels;
                }

                complex[i] = new Complex { X = mono * window[i], Y = 0f };
            }

            FastFourierTransform.FFT(true, FftLog2, complex);
            for (int bin = 0; bin < BinCount; bin++)
            {
                float real = complex[bin].X;
                float imaginary = complex[bin].Y;
                accumulator[bin] += Math.Sqrt(real * real + imaginary * imaginary);
            }

            framesProcessed++;
            totalFrames += windowFrames;
            if (windowFrames < FftSize || totalFrames >= maxFrames)
            {
                break;
            }

            Array.Copy(samples, Hop * channels, samples, 0, (FftSize - Hop) * channels);
            int read = ReadFrames(source, samples, (FftSize - Hop) * channels, Hop);
            valid = (FftSize - Hop) + read;
        }

        if (framesProcessed == 0)
        {
            throw new InvalidDataException("The file contains no audio.");
        }

        var raw = new float[BinCount];
        for (int i = 0; i < BinCount; i++)
        {
            raw[i] = (float)(accumulator[i] / framesProcessed);
        }

        var profile = new float[BinCount];
        float max = 0f;
        for (int i = 0; i < BinCount; i++)
        {
            float sum = 0f;
            int count = 0;
            for (int k = -2; k <= 2; k++)
            {
                int index = i + k;
                if (index < 0 || index >= BinCount)
                {
                    continue;
                }

                sum += raw[index];
                count++;
            }

            profile[i] = sum / Math.Max(1, count);
            max = Math.Max(max, profile[i]);
        }

        if (max <= 1e-9f)
        {
            throw new InvalidDataException("The noise-floor file is silent.");
        }

        for (int i = 0; i < BinCount; i++)
        {
            profile[i] /= max;
        }

        Cache[path] = (file.LastWriteTimeUtc, profile);
        return profile;
    }

    internal static float[] AnalyzeSamples(
        float[] samples, int frames, int channels, int sampleRate = TargetSampleRate)
    {
        channels = Math.Max(1, channels);
        if (sampleRate > 0 && sampleRate != TargetSampleRate && frames > 0)
        {
            var converter = new FormatConverter(channels, sampleRate, TargetSampleRate);
            var converted = new List<float>(frames * 2);
            converter.Convert(samples.AsSpan(0, frames * channels), converted);
            samples = converted.ToArray();
            frames = samples.Length / 2;
            channels = 2;
        }

        int usable = Math.Min(frames, TargetSampleRate * MaxSeconds);
        var window = BuildWindow(FftSize);
        var complex = new Complex[FftSize];
        var accumulator = new double[BinCount];
        int framesProcessed = 0;
        for (int offset = 0; offset + FftSize <= usable; offset += Hop)
        {
            for (int i = 0; i < FftSize; i++)
            {
                float mono = 0f;
                int sampleOffset = (offset + i) * channels;
                for (int channel = 0; channel < channels; channel++)
                {
                    mono += samples[sampleOffset + channel];
                }

                complex[i] = new Complex { X = (mono / channels) * window[i], Y = 0f };
            }

            FastFourierTransform.FFT(true, FftLog2, complex);
            for (int bin = 0; bin < BinCount; bin++)
            {
                float real = complex[bin].X;
                float imaginary = complex[bin].Y;
                accumulator[bin] += Math.Sqrt(real * real + imaginary * imaginary);
            }

            framesProcessed++;
        }

        if (framesProcessed == 0)
        {
            throw new InvalidDataException("The live calibration contains no audio.");
        }

        var raw = new float[BinCount];
        for (int i = 0; i < BinCount; i++)
        {
            raw[i] = (float)(accumulator[i] / framesProcessed);
        }

        var profile = new float[BinCount];
        float max = 0f;
        for (int i = 0; i < BinCount; i++)
        {
            float sum = 0f;
            int count = 0;
            for (int k = -2; k <= 2; k++)
            {
                int index = i + k;
                if (index < 0 || index >= BinCount) continue;
                sum += raw[index];
                count++;
            }

            profile[i] = sum / Math.Max(1, count);
            max = Math.Max(max, profile[i]);
        }

        if (max <= 1e-9f)
        {
            throw new InvalidDataException("The live noise floor is silent.");
        }

        for (int i = 0; i < BinCount; i++)
        {
            profile[i] /= max;
        }

        return profile;
    }

    internal static float[] BuildKernel(
        float[] profile, float remove, int sampleRate = TargetSampleRate)
    {
        int rate = sampleRate > 0 ? sampleRate : TargetSampleRate;
        double binScale = rate / (double)TargetSampleRate;
        var response = new Complex[FftSize];
        for (int i = 0; i <= FftSize / 2; i++)
        {
            double sourceIndex = i * binScale;
            float profileValue;
            if (sourceIndex > profile.Length - 1)
            {
                // Frequencies above the 24 kHz profile range are left alone.
                profileValue = 0f;
            }
            else
            {
                int low = (int)Math.Floor(sourceIndex);
                int high = Math.Min(profile.Length - 1, low + 1);
                float fraction = (float)(sourceIndex - low);
                profileValue = profile[low] + ((profile[high] - profile[low]) * fraction);
            }

            float gain = Math.Clamp(1f - remove * profileValue, 0f, 1f);
            response[i] = new Complex { X = gain, Y = 0f };
            if (i > 0 && i < FftSize / 2)
            {
                response[FftSize - i] = new Complex { X = gain, Y = 0f };
            }
        }

        FastFourierTransform.FFT(false, FftLog2, response);

        // The profile is already smoothed, so a rectangular truncation is
        // enough and keeps remove=0 as an exact delayed pass-through.
        var kernel = new float[FirTaps];
        int half = FirTaps / 2;
        for (int i = 0; i < FirTaps; i++)
        {
            // The inverse FFT is zero-phase (impulse at index 0). Shift it so
            // the causal kernel is centred at its midpoint.
            int index = (i - half + FftSize) % FftSize;
            kernel[i] = response[index].X / FftSize;
        }

        return kernel;
    }

    private static int ReadFrames(ISampleProvider source, float[] buffer, int offset, int frames)
    {
        int channels = Math.Max(1, source.WaveFormat.Channels);
        int wanted = frames * channels;
        int total = 0;
        while (total < wanted)
        {
            int read = source.Read(buffer.AsSpan(offset + total, wanted - total));
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total / channels;
    }

    private static float[] BuildWindow(int size)
    {
        var window = new float[size];
        for (int i = 0; i < size; i++)
        {
            window[i] = (float)(0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / Math.Max(1, size - 1)));
        }

        return window;
    }
}
