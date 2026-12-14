namespace Ruse.App.Audio;

/// <summary>
/// Short crossfade used when a route switches between direct playback and a
/// drift resampler. The previous mode's last sample is the start point, so the
/// switch cannot introduce a hard step at the block boundary.
/// </summary>
internal sealed class ModeCrossfade
{
    private int _remaining;
    private int _total;
    private float _left;
    private float _right;

    public bool Active => _remaining > 0;
    public int Remaining => _remaining;

    public void Begin(float left, float right, int frames = 0)
    {
        int length = frames > 0 ? frames : AudioEngineConfig.CrossfadeFrames;
        if (length <= 0)
        {
            Reset();
            return;
        }

        _left = float.IsFinite(left) ? left : 0f;
        _right = float.IsFinite(right) ? right : _left;
        _total = length;
        _remaining = length;
    }

    public void Reset()
    {
        _remaining = 0;
        _total = 0;
        _left = 0f;
        _right = 0f;
    }

    public void Apply(Span<float> samples, int channels, int startFrame, int frameCount)
    {
        if (_remaining <= 0 || frameCount <= 0 || channels <= 0)
        {
            return;
        }

        int fade = Math.Min(frameCount, _remaining);
        for (int frame = 0; frame < fade; frame++)
        {
            float t = 1f - ((_remaining - frame) / (float)_total);
            int index = (startFrame + frame) * channels;
            if (index < 0 || index >= samples.Length)
            {
                break;
            }

            samples[index] = _left + ((samples[index] - _left) * t);
            if (channels > 1 && index + 1 < samples.Length)
            {
                samples[index + 1] = _right + ((samples[index + 1] - _right) * t);
            }
        }

        _remaining -= fade;
    }
}
