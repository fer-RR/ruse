using System.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>
/// Reads the singer's microphone from a private source subscription and
/// publishes a pitch frame roughly every 20 ms. The worker never runs on the
/// audio render thread.
/// </summary>
public sealed class ScorePitchWorker : IDisposable
{
    private readonly SourceNode.Subscription _subscription;
    private readonly int _blockFrames;
    private readonly NotePitchTracker _tracker;
    private readonly Thread _thread;
    private volatile bool _running = true;

    public ScorePitchWorker(SourceNode.Subscription subscription)
    {
        _subscription = subscription;
        int sampleRate = AudioEngineConfig.SampleRate;
        _blockFrames = Math.Max(2, (int)Math.Round(sampleRate * 0.020));
        _tracker = new NotePitchTracker(highResolution: true, sampleRate);
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "Ruse score pitch",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
    }

    public event Action<ScorePitchFrame>? Frame;

    public void Dispose()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        if (Thread.CurrentThread != _thread && _thread.IsAlive)
        {
            _thread.Join(1000);
        }
    }

    private void Loop()
    {
        var block = new float[_blockFrames * 2];
        while (_running)
        {
            int read = _subscription.Read(block);
            if (read <= 0)
            {
                Thread.Sleep(2);
                continue;
            }

            int frames = read / 2;
            if (frames <= 0)
            {
                continue;
            }

            double energy = 0;
            for (int index = 0; index < frames * 2; index++)
            {
                energy += block[index] * block[index];
            }

            float level = (float)Math.Sqrt(energy / (frames * 2));
            _tracker.Add(block.AsSpan(0, frames * 2), frames);
            bool valid = _tracker.TryGetPitch(out float hz) &&
                         _tracker.Confidence >= 0.35f &&
                         hz >= 45f && hz <= 1200f;
            float midi = 0f;
            float cents = 0f;
            if (valid)
            {
                midi = (float)(69.0 + 12.0 * Math.Log2(hz / 440.0));
                int nearest = (int)Math.Round(midi);
                cents = (float)((midi - nearest) * 100.0);
            }

            try
            {
                Frame?.Invoke(new ScorePitchFrame(
                    valid,
                    midi,
                    cents,
                    valid ? hz : 0f,
                    _tracker.Confidence,
                    level,
                    Stopwatch.GetTimestamp()));
            }
            catch
            {
                // A UI subscriber must not be able to stop the capture worker.
            }
        }
    }
}
