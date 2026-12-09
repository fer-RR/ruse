namespace Ruse.App.Audio;

public readonly record struct ScoreSnapshot(
    double Total,
    int NotesHit,
    int NotesTotal,
    int Combo,
    int CurrentNote,
    double CurrentNoteStartMs,
    double CurrentNoteEndMs,
    int CurrentNoteMidi,
    bool PitchValid,
    float PitchMidi,
    float PitchCents,
    float PitchHz,
    float PitchConfidence);

/// <summary>
/// Compares live microphone pitch frames against a reference melody. Scoring
/// is octave-agnostic by default and counts both hits and missed frames, so a
/// singer who stops is not rewarded for the rest of the note.
/// </summary>
public sealed class ScoreEngine
{
    private readonly object _sync = new();
    private readonly ScoreReference _reference;
    private readonly int[] _hits;
    private readonly int[] _frames;
    private double _latencyMs;
    private double _toleranceSemitones;
    private double _transposeSemitones;
    private int _currentNote = -1;
    private int _combo;
    private bool _pitchValid;
    private float _pitchMidi;
    private float _pitchCents;
    private float _pitchHz;
    private float _pitchConfidence;

    public ScoreEngine(
        ScoreReference reference,
        double toleranceSemitones,
        double latencyMs,
        double transposeSemitones = 0)
    {
        _reference = reference;
        _reference.Notes.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        _hits = new int[_reference.Notes.Count];
        _frames = new int[_reference.Notes.Count];
        _toleranceSemitones = Math.Clamp(toleranceSemitones, 0.1, 6);
        _latencyMs = Math.Clamp(latencyMs, -500, 1000);
        _transposeSemitones = Math.Clamp(transposeSemitones, -24, 24);
    }

    public void SetLatency(double latencyMs)
    {
        lock (_sync)
        {
            _latencyMs = Math.Clamp(latencyMs, -500, 1000);
        }
    }

    public void SetTolerance(double toleranceSemitones)
    {
        lock (_sync)
        {
            _toleranceSemitones = Math.Clamp(toleranceSemitones, 0.1, 6);
        }
    }

    public void AddFrame(ScorePitchFrame frame, double playbackSeconds)
    {
        if (!double.IsFinite(playbackSeconds) || playbackSeconds < 0)
        {
            return;
        }

        lock (_sync)
        {
            _pitchValid = frame.Valid;
            _pitchMidi = frame.Midi;
            _pitchCents = frame.Cents;
            _pitchHz = frame.Hz;
            _pitchConfidence = frame.Confidence;

            double timeMs = playbackSeconds * 1000.0 - _latencyMs;
            int index = FindNote(timeMs);
            _currentNote = index;
            if (index < 0)
            {
                return;
            }

            _frames[index]++;
            if (!frame.Valid)
            {
                _combo = 0;
                return;
            }

            double referenceMidi = _reference.Notes[index].Midi + _transposeSemitones;
            double difference = frame.Midi - referenceMidi;
            difference = ((difference + 6.0) % 12.0 + 12.0) % 12.0 - 6.0;
            if (Math.Abs(difference) <= _toleranceSemitones)
            {
                _hits[index]++;
                _combo++;
            }
            else
            {
                _combo = 0;
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_hits);
            Array.Clear(_frames);
            _currentNote = -1;
            _combo = 0;
            _pitchValid = false;
            _pitchMidi = 0;
            _pitchCents = 0;
            _pitchHz = 0;
            _pitchConfidence = 0;
        }
    }

    public ScoreSnapshot Snapshot()
    {
        lock (_sync)
        {
            int hits = 0;
            int frames = 0;
            int notesHit = 0;
            for (int index = 0; index < _frames.Length; index++)
            {
                hits += _hits[index];
                frames += _frames[index];
                if (_frames[index] > 0 && _hits[index] * 2 >= _frames[index])
                {
                    notesHit++;
                }
            }

            ScoreNote? note = _currentNote >= 0 && _currentNote < _reference.Notes.Count
                ? _reference.Notes[_currentNote]
                : null;
            return new ScoreSnapshot(
                frames > 0 ? 100.0 * hits / frames : 0,
                notesHit,
                _reference.Notes.Count,
                _combo,
                _currentNote,
                note?.StartMs ?? 0,
                note?.EndMs ?? 0,
                note?.Midi ?? 0,
                _pitchValid,
                _pitchMidi,
                _pitchCents,
                _pitchHz,
                _pitchConfidence);
        }
    }

    private int FindNote(double timeMs)
    {
        int low = 0;
        int high = _reference.Notes.Count - 1;
        int best = -1;
        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            if (_reference.Notes[mid].StartMs <= timeMs)
            {
                best = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (best < 0)
        {
            return -1;
        }

        ScoreNote note = _reference.Notes[best];
        return timeMs <= note.EndMs ? best : -1;
    }
}
