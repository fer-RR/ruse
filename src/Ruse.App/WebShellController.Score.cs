using System.IO;
using System.Windows.Threading;
using Ruse.App.Audio;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private static readonly string[] ScoreAudioExtensions =
        [".wav", ".flac", ".mp3", ".ogg", ".oga", ".m4a", ".aiff", ".aif", ".wma"];

    private ScoreReference? _scoreReference;
    private ScoreEngine? _scoreEngine;
    private ScorePitchWorker? _scoreWorker;
    private SourceNode.Subscription? _scoreSubscription;
    private SourceNode? _scoreMicSource;
    private SourceNode? _scoreKaraokeSource;
    private DispatcherTimer? _scoreTimer;
    private CancellationTokenSource? _scorePrepareCancel;
    private string? _scoreNodeId;
    private string _scoreVocalPath = "";
    private bool _scoreMicTemporary;
    private bool _scoreMicStarted;
    private bool _scoreWasPlaying;
    private double _scoreLastPosition;
    private double _scoreLatencyMs = 100;
    private double _scoreTolerance = 1;
    private double _scoreBest;
    private string _scoreMicDeviceId = "";
    private string _scoreMicName = "";
    private int _scoreGeneration;

    private void OpenScore(string id)
    {
        CloseScore();
        _scoreGeneration++;
        int generation = _scoreGeneration;
        _scoreNodeId = id;
        _scoreBest = 0;

        // Pick up a microphone that was plugged in after startup without
        // blocking the UI thread on device enumeration. The refresh posts the
        // catalog, and the panel adopts the new default if it has none.
        RefreshDevicesIfChanged(force: true);

        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.File } source ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            PostScoreError("Load a file player before opening karaoke scoring.");
            return;
        }

        _scoreKaraokeSource = source;
        var existingMic = _nodes.Values
            .Select(entry => entry.Source)
            .FirstOrDefault(candidate => candidate is { Kind: SourceKind.Device });
        var defaultMic = _catalog.Inputs
            .Where(item =>
                !string.IsNullOrWhiteSpace(DeviceIdOf(item)) &&
                !string.Equals(item.Direction, "output", StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Virtual)
            .FirstOrDefault();
        _scoreMicDeviceId = !string.IsNullOrWhiteSpace(existingMic?.DeviceId)
            ? existingMic!.DeviceId
            : DeviceIdOf(defaultMic) ?? "";
        _scoreMicName = existingMic?.Title ?? defaultMic?.Name ?? "";

        string? vocalPath = FindVocalStem(source.FilePath);
        if (vocalPath == null)
        {
            PostScoreError("Scoring needs the vocal stem. Separate stems first.");
            return;
        }

        _scoreVocalPath = vocalPath;
        if (ScoreReferenceStore.TryLoad(vocalPath, out var cached) && cached != null)
        {
            SetScoreReference(cached);
            return;
        }

        _scorePrepareCancel = new CancellationTokenSource();
        var token = _scorePrepareCancel.Token;
        IProgress<double> progress = new Progress<double>(value =>
        {
            if (_scoreNodeId != id || generation != _scoreGeneration)
            {
                return;
            }

            PostScoreState("preparing", progress: Math.Clamp(value, 0, 1));
        });

        PostScoreState("preparing", progress: 0);
        _ = Task.Run(() =>
        {
            try
            {
                ScoreReference reference = ScoreReferenceAnalyzer.Analyze(
                    vocalPath, value => progress.Report(value), token);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                if (reference.Notes.Count < 3)
                {
                    _window.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (generation == _scoreGeneration)
                        {
                            PostScoreError("No melody was found in the vocal stem.");
                        }
                    }));
                    return;
                }

                ScoreReferenceStore.Save(vocalPath, reference);
                _window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation != _scoreGeneration || _scoreNodeId != id)
                    {
                        return;
                    }

                    SetScoreReference(reference);
                }));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation == _scoreGeneration)
                    {
                        PostScoreError("Could not analyse the vocal stem: " + ex.Message);
                    }
                }));
            }
        });
    }

    private void SetScoreReference(ScoreReference reference)
    {
        reference.Notes.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        _scoreReference = reference;
        _scoreBest = ScoreReferenceStore.ReadBest(_scoreVocalPath);
        Post("score-notes", new ScoreNotesDto
        {
            NodeId = _scoreNodeId ?? "",
            Notes = reference.Notes
                .Select(note => new ScoreNoteDto
                {
                    StartMs = note.StartMs,
                    EndMs = note.EndMs,
                    Midi = note.Midi,
                })
                .ToList(),
        });
        PostScoreState("ready", progress: 1);
    }

    private void StartScore(string id, double latencyMs, double toleranceSemitones, string micDeviceId)
    {
        if (_scoreReference == null || _scoreNodeId != id)
        {
            PostScoreError("The vocal reference is still being prepared.");
            return;
        }

        if (_scoreKaraokeSource is not { } source)
        {
            PostScoreError("The karaoke player is no longer available.");
            return;
        }

        if (!_graph.AutoRun)
        {
            PostScoreError("Start routing before scoring.");
            return;
        }

        if (Math.Abs(source.FileSpeed - 1f) > 0.001f || source.FileTapeMode)
        {
            PostScoreError("Set the karaoke player to 1x speed and turn off tape mode before scoring.");
            return;
        }

        if (source.FileLoop)
        {
            PostScoreError("Turn off loop for the karaoke player before scoring.");
            return;
        }

        StopScoreSession(postFinal: false);
        _scoreLatencyMs = Math.Clamp(latencyMs, 0, 400);
        _scoreTolerance = Math.Clamp(toleranceSemitones, 0.1, 6);
        _scoreLastPosition = 0;
        _scoreWasPlaying = false;

        try
        {
            if (!EnsureScoreMicrophone(micDeviceId))
            {
                PostScoreError("No microphone input is available.");
                return;
            }

            _scoreEngine = new ScoreEngine(
                _scoreReference,
                _scoreTolerance,
                _scoreLatencyMs,
                source.FilePitchSemitones);

            if (!source.IsRunning)
            {
                StartFilePlayer(id);
            }
            else if (source.FilePaused)
            {
                ResumeFilePlayer(id);
            }

            StartScoreTimer();
            PostScoreState("running", position: source.FilePositionSeconds,
                duration: source.FileDurationSeconds);
        }
        catch (Exception ex)
        {
            StopScoreSession(postFinal: false);
            PostScoreError("Could not start karaoke scoring: " + ex.Message);
        }
    }

    private bool EnsureScoreMicrophone(string? requestedDeviceId)
    {
        string wanted = (requestedDeviceId ?? "").Trim();
        SourceNode? existing = wanted.Length > 0
            ? _nodes.Values
                .Select(entry => entry.Source)
                .FirstOrDefault(candidate =>
                    candidate is { Kind: SourceKind.Device } &&
                    string.Equals(candidate.DeviceId, wanted, StringComparison.OrdinalIgnoreCase))
            : _nodes.Values
                .Select(entry => entry.Source)
                .FirstOrDefault(candidate => candidate is { Kind: SourceKind.Device });

        CatalogItemDto? input = null;
        if (existing == null)
        {
            input = wanted.Length > 0
                ? _catalog.Inputs.FirstOrDefault(item =>
                    string.Equals(DeviceIdOf(item), wanted, StringComparison.OrdinalIgnoreCase))
                : _catalog.Inputs
                    .Where(item =>
                        !string.IsNullOrWhiteSpace(DeviceIdOf(item)) &&
                        !string.Equals(item.Direction, "output", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(item => item.Virtual)
                    .FirstOrDefault();
            if (input == null)
            {
                return false;
            }
        }

        if (existing != null)
        {
            _scoreMicSource = existing;
            _scoreMicTemporary = false;
            _scoreMicStarted = false;
            _scoreMicDeviceId = string.IsNullOrWhiteSpace(existing.DeviceId)
                ? wanted
                : existing.DeviceId;
            _scoreMicName = existing.Title;
            if (!existing.IsRunning)
            {
                existing.Start();
                _scoreMicStarted = true;
            }
        }
        else
        {
            var temporary = new SourceNode(input!.Name, SourceKind.Device, deviceId: DeviceIdOf(input));
            try
            {
                temporary.Start();
            }
            catch
            {
                temporary.Dispose();
                throw;
            }

            _scoreMicSource = temporary;
            _scoreMicTemporary = true;
            _scoreMicStarted = true;
            _scoreMicDeviceId = DeviceIdOf(input) ?? wanted;
            _scoreMicName = input.Name;
        }

        _scoreSubscription = _scoreMicSource.Subscribe();
        _scoreWorker = new ScorePitchWorker(_scoreSubscription);
        _scoreWorker.Frame += OnScorePitchFrame;
        return true;
    }

    private void OnScorePitchFrame(ScorePitchFrame frame)
    {
        ScoreEngine? engine = _scoreEngine;
        SourceNode? source = _scoreKaraokeSource;
        if (engine == null || source == null ||
            !source.IsRunning || source.FilePaused)
        {
            return;
        }

        engine.AddFrame(frame, source.FilePositionSeconds);
    }

    private void StartScoreTimer()
    {
        StopScoreTimer();
        _scoreTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _scoreTimer.Tick += ScoreTimerTick;
        _scoreTimer.Start();
    }

    private void StopScoreTimer()
    {
        if (_scoreTimer == null)
        {
            return;
        }

        _scoreTimer.Stop();
        _scoreTimer.Tick -= ScoreTimerTick;
        _scoreTimer = null;
    }

    private void ScoreTimerTick(object? sender, EventArgs e)
    {
        if (_scoreEngine is not { } engine || _scoreKaraokeSource is not { } source)
        {
            StopScoreTimer();
            return;
        }

        bool playing = source.IsRunning && !source.FilePaused;
        double position = source.FilePositionSeconds;
        if (playing)
        {
            if (_scoreWasPlaying &&
                (_scoreLastPosition - position > 1.5 || position - _scoreLastPosition > 2.5))
            {
                engine.Reset();
                _scoreLastPosition = position;
            }

            _scoreWasPlaying = true;
            _scoreLastPosition = position;
            PostScoreState("running", engine.Snapshot(), position: position,
                duration: source.FileDurationSeconds);
            return;
        }

        if (_scoreWasPlaying && !source.IsRunning)
        {
            StopScoreSession(postFinal: true);
            return;
        }

        PostScoreState("running", engine.Snapshot(), position: position,
            duration: source.FileDurationSeconds);
    }

    private void StopScore()
    {
        if (_scoreEngine == null)
        {
            PostScoreState("ready");
            return;
        }

        StopScoreSession(postFinal: true);
    }

    private void StopScoreSession(bool postFinal)
    {
        ScoreSnapshot? snapshot = _scoreEngine?.Snapshot();
        StopScoreTimer();
        if (_scoreWorker != null)
        {
            _scoreWorker.Frame -= OnScorePitchFrame;
            _scoreWorker.Dispose();
            _scoreWorker = null;
        }

        _scoreSubscription?.Dispose();
        _scoreSubscription = null;

        if (_scoreMicSource != null)
        {
            if (_scoreMicTemporary)
            {
                _scoreMicSource.Dispose();
            }
            else if (_scoreMicStarted && !_graph.AutoRun)
            {
                _scoreMicSource.Stop();
            }
        }

        _scoreMicSource = null;
        _scoreMicTemporary = false;
        _scoreMicStarted = false;
        _scoreEngine = null;
        _scoreWasPlaying = false;

        if (postFinal && snapshot is { } final && !string.IsNullOrWhiteSpace(_scoreVocalPath))
        {
            _scoreBest = ScoreReferenceStore.SaveBest(_scoreVocalPath, final.Total);
            PostScoreState("finished", final, duration: _scoreKaraokeSource?.FileDurationSeconds ?? 0);
        }
    }

    private void SetScoreLatency(double value)
    {
        _scoreLatencyMs = Math.Clamp(value, 0, 400);
        _scoreEngine?.SetLatency(_scoreLatencyMs);
    }

    private void SetScoreTolerance(double value)
    {
        _scoreTolerance = Math.Clamp(value, 0.1, 6);
        _scoreEngine?.SetTolerance(_scoreTolerance);
    }

    private void CloseScore()
    {
        _scoreGeneration++;
        _scorePrepareCancel?.Cancel();
        _scorePrepareCancel?.Dispose();
        _scorePrepareCancel = null;
        StopScoreSession(postFinal: false);
        _scoreReference = null;
        _scoreNodeId = null;
        _scoreVocalPath = "";
        _scoreKaraokeSource = null;
    }

    private void PostScoreError(string message)
    {
        if (string.IsNullOrWhiteSpace(_scoreNodeId))
        {
            return;
        }

        Post("score-state", new ScoreStateDto
        {
            NodeId = _scoreNodeId,
            Status = "error",
            Error = message,
            LatencyMs = _scoreLatencyMs,
            ToleranceSemitones = _scoreTolerance,
            MicDeviceId = _scoreMicDeviceId,
            MicName = _scoreMicName,
        });
    }

    private void PostScoreState(
        string status,
        ScoreSnapshot? snapshot = null,
        double progress = 1,
        double position = 0,
        double duration = 0,
        string? error = null)
    {
        if (string.IsNullOrWhiteSpace(_scoreNodeId))
        {
            return;
        }

        if (duration <= 0)
        {
            duration = _scoreKaraokeSource?.FileDurationSeconds ?? 0;
        }
        if (duration <= 0 && _scoreReference != null)
        {
            duration = _scoreReference.DurationMs / 1000.0;
        }

        var state = new ScoreStateDto
        {
            NodeId = _scoreNodeId,
            Status = status,
            Progress = Math.Clamp(progress, 0, 1),
            Error = error,
            Best = _scoreBest,
            NotesTotal = _scoreReference?.Notes.Count ?? 0,
            PositionSeconds = Math.Max(0, position),
            DurationSeconds = Math.Max(0, duration),
            LatencyMs = _scoreLatencyMs,
            ToleranceSemitones = _scoreTolerance,
            MicDeviceId = _scoreMicDeviceId,
            MicName = _scoreMicName,
        };

        if (snapshot is { } value)
        {
            state.Total = value.Total;
            state.PitchScore = value.PitchScore;
            state.RhythmScore = value.RhythmScore;
            state.ExpressionScore = value.ExpressionScore;
            state.NotesHit = value.NotesHit;
            state.NotesTotal = value.NotesTotal;
            state.Combo = value.Combo;
            state.PitchValid = value.PitchValid;
            state.PitchMidi = value.PitchMidi;
            state.PitchCents = value.PitchCents;
            state.PitchHz = value.PitchHz;
            state.PitchConfidence = value.PitchConfidence;
            state.CurrentNoteStartMs = value.CurrentNoteStartMs;
            state.CurrentNoteEndMs = value.CurrentNoteEndMs;
            state.CurrentNoteMidi = value.CurrentNoteMidi;
        }

        Post("score-state", state);
    }

    private static string? DeviceIdOf(CatalogItemDto? item) =>
        item == null
            ? null
            : string.IsNullOrWhiteSpace(item.DeviceId) ? item.Id : item.DeviceId;

    private static string? FindVocalStem(string karaokePath)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(karaokePath);
        }
        catch
        {
            return null;
        }

        string directory = Path.GetDirectoryName(fullPath) ?? "";
        string name = Path.GetFileNameWithoutExtension(fullPath);
        if (string.Equals(name, "Vocals", StringComparison.OrdinalIgnoreCase))
        {
            return fullPath;
        }

        string? sibling = FindVocalsIn(directory);
        if (sibling != null)
        {
            return sibling;
        }

        string stemDirectory = Path.Combine(RuseFolders.Stems, name);
        return FindVocalsIn(stemDirectory);
    }

    private static string? FindVocalsIn(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(directory))
            {
                if (string.Equals(Path.GetFileNameWithoutExtension(file), "Vocals",
                        StringComparison.OrdinalIgnoreCase) &&
                    ScoreAudioExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                {
                    return file;
                }
            }
        }
        catch
        {
            // A moved or inaccessible song folder simply means no reference.
        }

        return null;
    }
}
