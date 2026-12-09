using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Ruse.App.Audio;

/// <summary>
/// Builds a karaoke reference melody from a separated vocal stem. It runs
/// off the audio thread, skips silence, smooths the pitch contour and groups
/// stable semitones into notes. The result is cached by the caller.
/// </summary>
public static class ScoreReferenceAnalyzer
{
    private const int SampleRate = 48000;
    private const int BlockFrames = 960; // 20 ms; matches the pitch tracker hop.
    private const double FrameMs = BlockFrames * 1000.0 / SampleRate;
    private const float MinConfidence = 0.35f;
    private const float MinRms = 0.002f;
    private const double MinNoteMs = 70;
    private const double MaxGapMs = 140;

    public static ScoreReference Analyze(
        string path,
        Action<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var decoder = new AudioFileDecoder(path);
        ISampleProvider provider = decoder;
        if (provider.WaveFormat.SampleRate != SampleRate)
        {
            provider = new WdlResamplingSampleProvider(provider, SampleRate);
        }

        int channels = Math.Max(1, provider.WaveFormat.Channels);
        var input = new float[BlockFrames * channels];
        var mono = new float[BlockFrames];
        var stereo = new float[BlockFrames * 2];
        var frames = new List<Frame>(Math.Max(1, (int)(decoder.TotalSeconds * 50)));
        var tracker = new NotePitchTracker(highResolution: true);

        double totalSeconds = Math.Max(0, decoder.TotalSeconds);
        long totalFrames = Math.Max(1, (long)Math.Round(totalSeconds * SampleRate));
        long processedFrames = 0;
        long nextProgress = SampleRate / 2;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = provider.Read(input.AsSpan(0, input.Length));
            if (read <= 0)
            {
                break;
            }

            int count = read / channels;
            if (count <= 0)
            {
                break;
            }

            double energy = 0;
            for (int index = 0; index < count; index++)
            {
                int baseIndex = index * channels;
                float sum = 0;
                for (int channel = 0; channel < channels; channel++)
                {
                    sum += input[baseIndex + channel];
                }

                float sample = sum / channels;
                mono[index] = sample;
                stereo[index * 2] = sample;
                stereo[index * 2 + 1] = sample;
                energy += sample * sample;
            }

            for (int index = count; index < BlockFrames; index++)
            {
                stereo[index * 2] = 0;
                stereo[index * 2 + 1] = 0;
            }

            double rms = Math.Sqrt(energy / count);
            tracker.Add(stereo.AsSpan(0, count * 2), count);
            bool voiced = tracker.TryGetPitch(out float hz) &&
                          tracker.Confidence >= MinConfidence &&
                          hz >= 60f && hz <= 1100f &&
                          rms >= MinRms;
            processedFrames += count;
            double timeMs = processedFrames * 1000.0 / SampleRate;
            float midi = voiced ? (float)(69.0 + 12.0 * Math.Log2(hz / 440.0)) : 0f;
            frames.Add(new Frame(timeMs, midi, tracker.Confidence, voiced));

            if (processedFrames >= nextProgress)
            {
                nextProgress += SampleRate / 2;
                progress?.Invoke(Math.Clamp(processedFrames / (double)totalFrames, 0, 1));
            }
        }

        progress?.Invoke(1);
        cancellationToken.ThrowIfCancellationRequested();

        return new ScoreReference
        {
            Source = "vocal-stem",
            DurationMs = totalSeconds * 1000.0,
            Notes = Segment(frames),
        };
    }

    private static List<ScoreNote> Segment(List<Frame> frames)
    {
        var notes = new List<ScoreNote>();
        if (frames.Count == 0)
        {
            return notes;
        }

        var smoothed = new float[frames.Count];
        var voiced = new bool[frames.Count];
        for (int index = 0; index < frames.Count; index++)
        {
            voiced[index] = frames[index].Voiced;
        }

        var values = new List<float>(5);
        for (int index = 0; index < frames.Count; index++)
        {
            if (!voiced[index])
            {
                continue;
            }

            values.Clear();
            int from = Math.Max(0, index - 2);
            int to = Math.Min(frames.Count - 1, index + 2);
            for (int candidate = from; candidate <= to; candidate++)
            {
                if (voiced[candidate])
                {
                    values.Add(frames[candidate].Midi);
                }
            }

            values.Sort();
            smoothed[index] = values[values.Count / 2];
        }

        double? noteStart = null;
        double noteEnd = 0;
        double midiSum = 0;
        int noteFrames = 0;
        double confidenceSum = 0;
        int currentMidi = 0;
        for (int index = 0; index < frames.Count; index++)
        {
            if (!voiced[index])
            {
                if (noteStart is { } && frames[index].TimeMs - noteEnd > MaxGapMs)
                {
                    CloseNote(notes, noteStart.Value, noteEnd, midiSum, noteFrames, confidenceSum);
                    noteStart = null;
                }

                continue;
            }

            int midi = (int)Math.Round(smoothed[index]);
            if (noteStart is null)
            {
                noteStart = frames[index].TimeMs;
                noteEnd = frames[index].TimeMs + FrameMs;
                midiSum = smoothed[index];
                noteFrames = 1;
                confidenceSum = frames[index].Confidence;
                currentMidi = midi;
                continue;
            }

            bool sameNote = midi == currentMidi &&
                            frames[index].TimeMs - noteEnd <= MaxGapMs;
            if (!sameNote)
            {
                CloseNote(notes, noteStart.Value, noteEnd, midiSum, noteFrames, confidenceSum);
                noteStart = frames[index].TimeMs;
                midiSum = smoothed[index];
                noteFrames = 1;
                confidenceSum = frames[index].Confidence;
                currentMidi = midi;
            }
            else
            {
                midiSum += smoothed[index];
                noteFrames++;
                confidenceSum += frames[index].Confidence;
            }

            noteEnd = frames[index].TimeMs + FrameMs;
        }

        if (noteStart is { } open)
        {
            CloseNote(notes, open, noteEnd, midiSum, noteFrames, confidenceSum);
        }

        return MergeAdjacent(notes);
    }

    private static void CloseNote(
        List<ScoreNote> notes,
        double startMs,
        double endMs,
        double midiSum,
        int frames,
        double confidenceSum)
    {
        if (frames < 3 || endMs - startMs < MinNoteMs)
        {
            return;
        }

        int midi = (int)Math.Round(midiSum / frames);
        if (midi < 36 || midi > 84)
        {
            // Very low/high detections are almost always octave or harmonic
            // errors for a lead vocal.
            return;
        }

        notes.Add(new ScoreNote
        {
            StartMs = startMs,
            EndMs = endMs,
            Midi = midi,
            Confidence = (float)(confidenceSum / frames),
        });
    }

    private static List<ScoreNote> MergeAdjacent(List<ScoreNote> notes)
    {
        if (notes.Count < 2)
        {
            return notes;
        }

        var merged = new List<ScoreNote>(notes.Count);
        ScoreNote current = notes[0];
        for (int index = 1; index < notes.Count; index++)
        {
            ScoreNote next = notes[index];
            if (next.Midi == current.Midi && next.StartMs - current.EndMs <= 60)
            {
                double total = current.EndMs - current.StartMs + next.EndMs - next.StartMs;
                if (total > 0)
                {
                    current.Confidence = (float)(
                        (current.Confidence * (current.EndMs - current.StartMs) +
                         next.Confidence * (next.EndMs - next.StartMs)) / total);
                }

                current.EndMs = next.EndMs;
                continue;
            }

            merged.Add(current);
            current = next;
        }

        merged.Add(current);
        return merged;
    }

    private readonly record struct Frame(
        double TimeMs,
        float Midi,
        float Confidence,
        bool Voiced);
}
