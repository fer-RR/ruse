namespace Ruse.App.Audio;

/// <summary>
/// ITU-R BS.1770 / EBU R128 K-weighting pre-filter and RLB high-pass designed
/// for the active graph sample rate. Coefficients are derived at construction
/// from the standard analogue prototypes so 44.1, 48 and 96 kHz graphs measure
/// the same loudness.
/// </summary>
internal readonly struct BS1770KWeighting
{
    public int SampleRate { get; }

    private readonly double _preB0, _preB1, _preB2, _preA1, _preA2;
    private readonly double _rlbB0, _rlbB1, _rlbB2, _rlbA1, _rlbA2;

    private BS1770KWeighting(
        int sampleRate,
        double preB0, double preB1, double preB2, double preA1, double preA2,
        double rlbB0, double rlbB1, double rlbB2, double rlbA1, double rlbA2)
    {
        SampleRate = sampleRate;
        _preB0 = preB0;
        _preB1 = preB1;
        _preB2 = preB2;
        _preA1 = preA1;
        _preA2 = preA2;
        _rlbB0 = rlbB0;
        _rlbB1 = rlbB1;
        _rlbB2 = rlbB2;
        _rlbA1 = rlbA1;
        _rlbA2 = rlbA2;
    }

    public static BS1770KWeighting Create(int sampleRate)
    {
        int rate = sampleRate > 0 ? sampleRate : 48000;

        // Standard BS.1770 pre-filter (high shelf) and RLB high-pass prototypes.
        const double preFrequency = 1681.974450955533;
        const double preGainDb = 3.999843853973347;
        const double preQ = 0.7071752369554196;
        double k = Math.Tan(Math.PI * preFrequency / rate);
        double vh = Math.Pow(10.0, preGainDb / 20.0);
        double vb = Math.Pow(vh, 0.4996667741545416);
        double preA0 = 1.0 + (k / preQ) + (k * k);
        double preB0 = (vh + (vb * k / preQ) + (k * k)) / preA0;
        double preB1 = 2.0 * ((k * k) - vh) / preA0;
        double preB2 = (vh - (vb * k / preQ) + (k * k)) / preA0;
        double preA1 = 2.0 * ((k * k) - 1.0) / preA0;
        double preA2 = (1.0 - (k / preQ) + (k * k)) / preA0;

        const double rlbFrequency = 38.13547087602444;
        const double rlbQ = 0.5003270373238773;
        double rk = Math.Tan(Math.PI * rlbFrequency / rate);
        double rlbA0 = 1.0 + (rk / rlbQ) + (rk * rk);
        double rlbB0 = 1.0 / rlbA0;
        double rlbB1 = -2.0 / rlbA0;
        double rlbB2 = 1.0 / rlbA0;
        double rlbA1 = 2.0 * ((rk * rk) - 1.0) / rlbA0;
        double rlbA2 = (1.0 - (rk / rlbQ) + (rk * rk)) / rlbA0;

        return new BS1770KWeighting(
            rate,
            preB0, preB1, preB2, preA1, preA2,
            rlbB0, rlbB1, rlbB2, rlbA1, rlbA2);
    }

    /// <summary>
    /// Processes one sample through the pre-filter and RLB high-pass using
    /// transposed direct-form II state (four doubles per channel).
    /// </summary>
    public double Process(
        float input,
        ref double preZ1, ref double preZ2,
        ref double rlbZ1, ref double rlbZ2)
    {
        double x = input;
        double y = (_preB0 * x) + preZ1;
        preZ1 = (_preB1 * x) - (_preA1 * y) + preZ2;
        preZ2 = (_preB2 * x) - (_preA2 * y);

        double z = y;
        double output = (_rlbB0 * z) + rlbZ1;
        rlbZ1 = (_rlbB1 * z) - (_rlbA1 * output) + rlbZ2;
        rlbZ2 = (_rlbB2 * z) - (_rlbA2 * output);
        return output;
    }
}
