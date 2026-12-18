using System.Runtime.InteropServices;

namespace Ruse.App.Audio;

/// <summary>Windowed-sinc kernel quality for <see cref="FormatConverter"/>.</summary>
public enum FormatConverterQuality
{
    /// <summary>Transparent for high-rate downsampling, balanced otherwise.</summary>
    Auto,

    /// <summary>The original 63-tap/1024-phase kernel.</summary>
    Balanced,

    /// <summary>A longer kernel for high-rate downsampling.</summary>
    Transparent,
}

/// <summary>
/// Converts arbitrary interleaved float PCM (any channel count, any sample rate)
/// into the active graph format: stereo interleaved float at
/// <see cref="AudioEngineConfig.SampleRate"/>.
///
/// Channel mapping:
///   mono    -> duplicated to L/R
///   stereo  -> passthrough
///   3-6 ch  -> ITU-style L/R downmix (center and surrounds included)
///   >6 ch   -> first six channels use the 5.1 downmix; extra channels are ignored
///
/// Sample-rate conversion uses a precomputed windowed-sinc polyphase kernel.
/// The kernel is band-limited for downsampling, and all work is allocation-free
/// after construction so it can run on capture threads.
/// </summary>
public sealed class FormatConverter
{
    public static int TargetSampleRate => AudioEngineConfig.SampleRate;
    public const int TargetChannels = 2;

    public const int BalancedTaps = 63;
    public const int TransparentTaps = 127;
    private const int BalancedPhases = 1024;
    private const int TransparentPhases = 2048;
    private const int MaxInputFrames = 8192;
    private static readonly object CoefficientCacheGate = new();
    private static readonly Dictionary<(double Cutoff, int Taps, int Phases), float[]> CoefficientCache = new();
    private const float Surround = 0.70710678f;

    private readonly int _srcChannels;
    private readonly int _sourceRate;
    private readonly double _nominalRatio;
    private readonly double _resampleCutoff;
    private readonly int _taps;
    private readonly int _phases;
    private readonly int _center;
    private double _ratio;      // srcRate / targetRate, corrected for clock drift
    private readonly bool _rateConversion;
    private bool _driftActive;
    private bool _needsResample;
    private float[] _coefficients = Array.Empty<float>();
    private readonly ModeCrossfade _modeCrossfade = new();
    private readonly float[] _preRoll;
    private int _preRollWrite;
    private int _preRollCount;
    private float _lastOutputLeft;
    private float _lastOutputRight;

    private readonly AudioChannelLayout _layout;
    private readonly SourceChannelMode _mixMode;
    private readonly int _pairStart;
    private readonly int _monoIndex;
    private float[] _leftMatrix = Array.Empty<float>();
    private float[] _rightMatrix = Array.Empty<float>();
    private int _lfeIndex = -1;
    private float _lfeGain;
    private float _lfeAlpha;
    private float _lfeLowPass1;
    private float _lfeLowPass2;

    // Streaming resampler history. Only used when rates differ.
    private float[] _history = Array.Empty<float>();
    private int _historyFrames;
    private double _position;

    /// <summary>Rate the converter produces.</summary>
    public int TargetRate { get; }

    /// <summary>True when the source rate differs from the target rate.</summary>
    public bool IsResampling => _needsResample;

    /// <summary>Approximate kernel group delay in milliseconds.</summary>
    public double LatencyMilliseconds => _needsResample ? _center * 1000.0 / Math.Max(1, _sourceRate) : 0;

    public FormatConverter(
        int sourceChannels,
        int sourceSampleRate,
        int targetSampleRate = 0,
        FormatConverterQuality quality = FormatConverterQuality.Auto,
        AudioChannelLayout? layout = null,
        SourceChannelMode channelMode = SourceChannelMode.Auto,
        int pair = 0,
        int monoChannel = 0,
        bool includeLfe = false)
    {
        _srcChannels = Math.Max(1, sourceChannels);
        _sourceRate = Math.Max(1, sourceSampleRate);
        TargetRate = targetSampleRate > 0 ? targetSampleRate : TargetSampleRate;
        _nominalRatio = (double)_sourceRate / TargetRate;
        _ratio = _nominalRatio;
        _rateConversion = _sourceRate != TargetRate;
        _needsResample = _rateConversion;
        _resampleCutoff = Math.Min(1.0, (double)TargetRate / _sourceRate) * 0.97;
        (_taps, _phases) = ResolveKernel(quality, _sourceRate, TargetRate);
        _center = _taps / 2;
        _preRoll = new float[_center * TargetChannels];

        _layout = layout ?? AudioChannelLayout.Resolve(_srcChannels);
        _mixMode = ResolveChannelMode(channelMode);
        _pairStart = Math.Clamp(pair, 0, Math.Max(0, (_srcChannels - 1) / 2)) * 2;
        _monoIndex = Math.Clamp(monoChannel, 0, _srcChannels - 1);
        if (_mixMode == SourceChannelMode.SurroundDownmix)
        {
            BuildDownmix(includeLfe);
        }

        if (_needsResample)
        {
            InitializeResampler();
        }
    }

    private SourceChannelMode ResolveChannelMode(SourceChannelMode requested)
    {
        if (requested != SourceChannelMode.Auto)
        {
            return requested;
        }

        if (_srcChannels <= 2 || _layout.IsDiscrete || !_layout.HasSurroundRoles)
        {
            return SourceChannelMode.StereoPair;
        }

        return SourceChannelMode.SurroundDownmix;
    }

    private void BuildDownmix(bool includeLfe)
    {
        _leftMatrix = new float[_srcChannels];
        _rightMatrix = new float[_srcChannels];
        bool hasBack = _layout.IndexOf(AudioChannelRole.BackLeft) >= 0 ||
            _layout.IndexOf(AudioChannelRole.BackRight) >= 0;
        bool hasSide = _layout.IndexOf(AudioChannelRole.SideLeft) >= 0 ||
            _layout.IndexOf(AudioChannelRole.SideRight) >= 0;
        float surround = hasBack && hasSide ? 0.5f : Surround;
        float height = 0.5f;
        for (int i = 0; i < _layout.Roles.Count && i < _srcChannels; i++)
        {
            switch (_layout.Roles[i])
            {
                case AudioChannelRole.FrontLeft:
                    _leftMatrix[i] += 1.0f;
                    break;
                case AudioChannelRole.FrontRight:
                    _rightMatrix[i] += 1.0f;
                    break;
                case AudioChannelRole.FrontCenter:
                    _leftMatrix[i] += Surround;
                    _rightMatrix[i] += Surround;
                    break;
                case AudioChannelRole.LowFrequency:
                    if (includeLfe)
                    {
                        _lfeIndex = i;
                        _lfeGain = 0.31622776f; // -10 dB
                        _lfeAlpha = 1f - MathF.Exp(-2f * MathF.PI * 120f / _sourceRate);
                    }

                    break;
                case AudioChannelRole.BackLeft:
                case AudioChannelRole.SideLeft:
                    _leftMatrix[i] += surround;
                    break;
                case AudioChannelRole.BackRight:
                case AudioChannelRole.SideRight:
                    _rightMatrix[i] += surround;
                    break;
                case AudioChannelRole.BackCenter:
                    _leftMatrix[i] += 0.5f;
                    _rightMatrix[i] += 0.5f;
                    break;
                case AudioChannelRole.FrontLeftOfCenter:
                    _leftMatrix[i] += Surround;
                    break;
                case AudioChannelRole.FrontRightOfCenter:
                    _rightMatrix[i] += Surround;
                    break;
                case AudioChannelRole.TopCenter:
                case AudioChannelRole.TopFrontCenter:
                case AudioChannelRole.TopBackCenter:
                    _leftMatrix[i] += 0.35355338f;
                    _rightMatrix[i] += 0.35355338f;
                    break;
                case AudioChannelRole.TopFrontLeft:
                case AudioChannelRole.TopBackLeft:
                    _leftMatrix[i] += height;
                    break;
                case AudioChannelRole.TopFrontRight:
                case AudioChannelRole.TopBackRight:
                    _rightMatrix[i] += height;
                    break;
            }
        }

        if (_leftMatrix.All(value => value == 0f) &&
            _rightMatrix.All(value => value == 0f))
        {
            // A mask with no usable roles: keep the first two channels audible.
            _leftMatrix[0] = 1f;
            _rightMatrix[Math.Min(1, _srcChannels - 1)] = 1f;
        }
    }

    /// <summary>Active kernel tap count (diagnostics).</summary>
    public int KernelTaps => _taps;

    /// <summary>Active kernel phase count (diagnostics).</summary>
    public int KernelPhases => _phases;

    private static (int Taps, int Phases) ResolveKernel(
        FormatConverterQuality quality, int sourceRate, int targetRate)
    {
        bool transparent = quality switch
        {
            FormatConverterQuality.Transparent => true,
            FormatConverterQuality.Balanced => false,
            _ => sourceRate >= targetRate * 3 / 2,
        };
        return transparent
            ? (TransparentTaps, TransparentPhases)
            : (BalancedTaps, BalancedPhases);
    }

    /// <summary>
    /// Corrects the conversion ratio by a measured clock error in parts per
    /// million. Values below 5 ppm are ignored; the correction is capped so a
    /// noisy estimator cannot audibly bend pitch.
    /// </summary>
    public void SetDriftPpm(double ppm)
    {
        if (!double.IsFinite(ppm))
        {
            return;
        }

        ppm = Math.Clamp(ppm, -1000.0, 1000.0);
        if (_rateConversion)
        {
            // The converter already resamples because the rates differ; only
            // the ratio changes, so no mode crossfade is needed.
            _ratio = _nominalRatio * (1.0 + (ppm / 1_000_000.0));
            return;
        }

        double magnitude = Math.Abs(ppm);
        if (!_driftActive)
        {
            if (magnitude < 5.0)
            {
                _ratio = _nominalRatio;
                return;
            }

            // Hysteresis: engage after the estimator has locked; leave it on
            // until the estimate is clearly back near zero.
            ActivateDrift(crossfade: true);
        }
        else if (magnitude < 2.0)
        {
            DeactivateDrift(crossfade: true);
            return;
        }

        _ratio = _nominalRatio * (1.0 + (ppm / 1_000_000.0));
    }

    private void ActivateDrift(bool crossfade)
    {
        EnsureResampler();
        SeedHistoryFromPreRoll();
        if (crossfade)
        {
            _modeCrossfade.Begin(_lastOutputLeft, _lastOutputRight);
        }

        _driftActive = true;
        _needsResample = true;
    }

    private void DeactivateDrift(bool crossfade)
    {
        if (crossfade)
        {
            _modeCrossfade.Begin(_lastOutputLeft, _lastOutputRight);
        }

        _driftActive = false;
        _needsResample = false;
        _ratio = _nominalRatio;
    }

    /// <summary>
    /// Resets streaming history and filter state without allocating. Used when
    /// a processing chain is reset or restarted.
    /// </summary>
    public void Reset()
    {
        _position = _center;
        _historyFrames = _center;
        if (_history.Length > 0)
        {
            Array.Clear(_history);
        }

        if (_preRoll.Length > 0)
        {
            Array.Clear(_preRoll);
        }

        _preRollWrite = 0;
        _preRollCount = 0;
        _lastOutputLeft = 0f;
        _lastOutputRight = 0f;
        _modeCrossfade.Reset();
        _lfeLowPass1 = 0f;
        _lfeLowPass2 = 0f;
        _driftActive = false;
        _needsResample = _rateConversion;
        _ratio = _nominalRatio;
    }

    /// <summary>
    /// Builds the resampler state ahead of time so the first drift correction
    /// does not allocate on the capture callback.
    /// </summary>
    public void PrepareResampler()
    {
        if (_coefficients.Length == 0)
        {
            InitializeResampler();
        }
    }

    private void InitializeResampler()
    {
        if (_coefficients.Length != 0)
        {
            return;
        }

        _coefficients = GetCoefficients(_resampleCutoff, _taps, _phases);
        _history = new float[16384 * TargetChannels];
        _historyFrames = _center;
        _position = _center;
    }

    private void EnsureResampler()
    {
        if (_coefficients.Length == 0)
        {
            InitializeResampler();
        }
    }

    /// <summary>
    /// Fills the resampler's leading history with the frames the direct path
    /// just played. Without this the first filtered block starts from zeros and
    /// ramps in; with it the mode transition starts from the real last sample.
    /// </summary>
    private void SeedHistoryFromPreRoll()
    {
        int missing = _center - _preRollCount;
        int oldest = _preRollCount > 0
            ? (_preRollWrite - _preRollCount + _center) % _center
            : 0;
        for (int frame = 0; frame < _center; frame++)
        {
            int index = frame * TargetChannels;
            if (frame < missing)
            {
                _history[index] = 0f;
                _history[index + 1] = 0f;
                continue;
            }

            int ring = (oldest + (frame - missing)) % _center;
            int source = ring * TargetChannels;
            _history[index] = _preRoll[source];
            _history[index + 1] = _preRoll[source + 1];
        }

        _historyFrames = _center;
        _position = _center;
    }

    private void RememberFrames(Span<float> frames, int startFrame, int frameCount)
    {
        int end = startFrame + frameCount;
        for (int frame = startFrame; frame < end; frame++)
        {
            int source = frame * TargetChannels;
            int ring = _preRollWrite * TargetChannels;
            _preRoll[ring] = frames[source];
            _preRoll[ring + 1] = frames[source + 1];
            _preRollWrite = (_preRollWrite + 1) % _center;
            if (_preRollCount < _center)
            {
                _preRollCount++;
            }
        }

        if (frameCount > 0)
        {
            int last = (end - 1) * TargetChannels;
            _lastOutputLeft = frames[last];
            _lastOutputRight = frames[last + 1];
        }
    }

    /// <summary>
    /// Converts a block of interleaved source frames and appends the graph-rate
    /// stereo result to <paramref name="destination"/>. Returns frames written.
    /// </summary>
    public int Convert(ReadOnlySpan<float> source, List<float> destination)
    {
        if (source.IsEmpty)
        {
            return 0;
        }

        int srcFrames = source.Length / _srcChannels;
        if (srcFrames == 0)
        {
            return 0;
        }

        int startCount = destination.Count;

        if (!_needsResample)
        {
            int outputCount = startCount + (srcFrames * TargetChannels);
            destination.EnsureCapacity(outputCount);
            CollectionsMarshal.SetCount(destination, outputCount);
            var target = CollectionsMarshal.AsSpan(destination).Slice(startCount);
            if (_srcChannels == 2 && _mixMode == SourceChannelMode.StereoPair && _pairStart == 0)
            {
                source[..(srcFrames * 2)].CopyTo(target);
            }
            else
            {
                for (int f = 0; f < srcFrames; f++)
                {
                    ConvertFrame(source.Slice(f * _srcChannels, _srcChannels), out float left, out float right);
                    target[f * 2] = left;
                    target[f * 2 + 1] = right;
                }
            }

            _modeCrossfade.Apply(target, TargetChannels, 0, srcFrames);
            RememberFrames(target, 0, srcFrames);
            return srcFrames;
        }

        int maxFrames = (int)Math.Ceiling(srcFrames / _ratio) + _taps + 8;
        int originalCount = destination.Count;
        CollectionsMarshal.SetCount(destination, startCount + maxFrames * TargetChannels);
        Span<float> output = CollectionsMarshal.AsSpan(destination);
        int write = startCount;
        int inputFrame = 0;
        try
        {
            while (inputFrame < srcFrames)
            {
                int chunkFrames = Math.Min(MaxInputFrames, srcFrames - inputFrame);
                AppendHistory(source.Slice(inputFrame * _srcChannels, chunkFrames * _srcChannels), chunkFrames);
                while (_position + _center < _historyFrames && write + 1 < output.Length)
                {
                    int baseFrame = (int)Math.Floor(_position) - _center;
                    double fraction = _position - Math.Floor(_position);
                    int phase = (int)(fraction * _phases + 0.5);
                    if (phase >= _phases)
                    {
                        phase = 0;
                        baseFrame++;
                    }

                    int coefficient = phase * _taps;
                    float left = 0f, right = 0f;
                    int sampleIndex = baseFrame * TargetChannels;
                    for (int k = 0; k < _taps; k++)
                    {
                        float h = _coefficients[coefficient + k];
                        left += _history[sampleIndex] * h;
                        right += _history[sampleIndex + 1] * h;
                        sampleIndex += TargetChannels;
                    }

                    output[write++] = left;
                    output[write++] = right;
                    _position += _ratio;
                }

                DropConsumedHistory();
                inputFrame += chunkFrames;
            }
        }
        catch
        {
            CollectionsMarshal.SetCount(destination, originalCount);
            throw;
        }

        int producedFrames = (write - startCount) / TargetChannels;
        if (producedFrames > 0)
        {
            Span<float> produced = output.Slice(startCount, write - startCount);
            _modeCrossfade.Apply(produced, TargetChannels, 0, producedFrames);
            RememberFrames(produced, 0, producedFrames);
        }

        CollectionsMarshal.SetCount(destination, write);
        return producedFrames;
    }

    private void AppendHistory(ReadOnlySpan<float> source, int srcFrames)
    {
        int needed = (_historyFrames + srcFrames) * TargetChannels;
        if (needed > _history.Length)
        {
            int newFrames = Math.Max(_historyFrames + srcFrames,
                Math.Max(16384, _history.Length / TargetChannels * 2));
            Array.Resize(ref _history, newFrames * TargetChannels);
        }

        int write = _historyFrames * TargetChannels;
        for (int f = 0; f < srcFrames; f++)
        {
            ConvertFrame(source.Slice(f * _srcChannels, _srcChannels), out float left, out float right);
            _history[write++] = left;
            _history[write++] = right;
        }

        _historyFrames += srcFrames;
    }

    private void DropConsumedHistory()
    {
        int drop = (int)Math.Floor(_position) - _center;
        if (drop <= 0)
        {
            return;
        }

        drop = Math.Min(drop, _historyFrames);
        int remaining = _historyFrames - drop;
        if (remaining > 0)
        {
            Array.Copy(_history, drop * TargetChannels, _history, 0, remaining * TargetChannels);
        }

        _historyFrames = remaining;
        _position -= drop;
    }

    private void ConvertFrame(ReadOnlySpan<float> frame, out float left, out float right)
    {
        if (_mixMode == SourceChannelMode.StereoPair)
        {
            left = frame[_pairStart];
            right = _pairStart + 1 < frame.Length ? frame[_pairStart + 1] : left;
            return;
        }

        if (_mixMode == SourceChannelMode.Mono)
        {
            left = right = frame[_monoIndex];
            return;
        }

        if (_mixMode != SourceChannelMode.SurroundDownmix)
        {
            left = frame[0];
            right = frame.Length > 1 ? frame[1] : left;
            return;
        }

        left = 0f;
        right = 0f;
        int count = Math.Min(frame.Length, _leftMatrix.Length);
        for (int i = 0; i < count; i++)
        {
            left += frame[i] * _leftMatrix[i];
            right += frame[i] * _rightMatrix[i];
        }

        if (_lfeIndex >= 0 && _lfeIndex < frame.Length)
        {
            float lfe = ProcessLfe(frame[_lfeIndex]);
            left += lfe * _lfeGain;
            right += lfe * _lfeGain;
        }

        // Keep the established -3 dB downmix headroom. A full 5.1/7.1 mix can
        // otherwise reach the clip guard before it reaches the output stage.
        left *= Surround;
        right *= Surround;
    }

    private float ProcessLfe(float sample)
    {
        _lfeLowPass1 += _lfeAlpha * (sample - _lfeLowPass1);
        _lfeLowPass2 += _lfeAlpha * (_lfeLowPass1 - _lfeLowPass2);
        return _lfeLowPass2;
    }

    private static float[] GetCoefficients(double cutoff, int taps, int phases)
    {
        var key = (Cutoff: Math.Round(cutoff, 6), Taps: taps, Phases: phases);
        lock (CoefficientCacheGate)
        {
            if (CoefficientCache.TryGetValue(key, out float[]? cached))
            {
                return cached;
            }
        }

        // Build outside the lock: a capture callback must not block behind a
        // large sinc table for another input. A duplicate build is harmless
        // because the published array is immutable.
        float[] built = BuildCoefficients(key.Cutoff, taps, phases);
        lock (CoefficientCacheGate)
        {
            if (CoefficientCache.TryGetValue(key, out float[]? raced))
            {
                return raced;
            }

            CoefficientCache[key] = built;
            return built;
        }
    }

    private static float[] BuildCoefficients(double cutoff, int taps, int phases)
    {
        var table = new float[phases * taps];
        var window = new double[taps];
        for (int k = 0; k < taps; k++)
        {
            double x = 2.0 * Math.PI * k / (taps - 1);
            // Four-term Blackman-Harris: lower sidelobes than Blackman at
            // the same length, with no additional group delay.
            window[k] = 0.35875 - 0.48829 * Math.Cos(x) +
                        0.14128 * Math.Cos(2.0 * x) - 0.01168 * Math.Cos(3.0 * x);
        }

        int center = taps / 2;
        for (int phase = 0; phase < phases; phase++)
        {
            double fraction = (double)phase / phases;
            double sum = 0.0;
            int offset = phase * taps;
            for (int k = 0; k < taps; k++)
            {
                double x = (k - center - fraction) * cutoff;
                double sinc = Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
                double value = sinc * window[k];
                table[offset + k] = (float)value;
                sum += value;
            }

            if (Math.Abs(sum) < 1e-12)
            {
                continue;
            }

            float inverse = (float)(1.0 / sum);
            for (int k = 0; k < taps; k++)
            {
                table[offset + k] *= inverse;
            }
        }

        return table;
    }
}
