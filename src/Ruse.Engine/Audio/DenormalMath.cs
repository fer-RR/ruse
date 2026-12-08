namespace Ruse.App.Audio;

/// <summary>
/// Keeps recursive DSP state out of the subnormal range. Flushing at block
/// boundaries is cheap and inaudible, and avoids the large CPU penalty some
/// CPUs charge for denormal arithmetic after long silent tails.
/// </summary>
internal static class DenormalMath
{
    private const double Threshold = 1e-15;

    public static void Flush(float[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            float value = values[i];
            if (!float.IsFinite(value) || MathF.Abs(value) < Threshold)
            {
                values[i] = 0f;
            }
        }
    }

    public static void Flush(double[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            double value = values[i];
            if (!double.IsFinite(value) || Math.Abs(value) < Threshold)
            {
                values[i] = 0.0;
            }
        }
    }

    public static void Flush(double[,] values)
    {
        for (int row = 0; row < values.GetLength(0); row++)
        {
            for (int column = 0; column < values.GetLength(1); column++)
            {
                double value = values[row, column];
                if (!double.IsFinite(value) || Math.Abs(value) < Threshold)
                {
                    values[row, column] = 0.0;
                }
            }
        }
    }

    public static double Flush(double value) =>
        !double.IsFinite(value) || Math.Abs(value) < Threshold ? 0.0 : value;

    public static float Flush(float value) =>
        !float.IsFinite(value) || MathF.Abs(value) < Threshold ? 0f : value;
}
