using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private NodeEntry AddFilePlayer(
        double x = 80,
        double y = 120,
        string? path = null,
        string? connectTo = null,
        bool detectNote = true,
        bool recordHistory = true)
    {
        var source = new SourceNode("File player", SourceKind.File);
        var entry = RegisterSource(source, x, y);
        // Match the CSS size used for file player nodes so graph placement and
        // frame templates use the real footprint instead of a 204 px guess.
        entry.Width = 340;
        entry.Height = 343;
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                source.SetFile(path, loop: false);
                source.SetFileNote(60, 60, 0);
                entry.Title = Path.GetFileNameWithoutExtension(path);
                source.Title = entry.Title;
                if (detectNote)
                {
                    _ = DetectFileRootNoteAfterLoad(entry.Id, path);
                }

                SetStatus($"File loaded: {Path.GetFileName(path)}. Press Start to play.");
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Could not load dropped file '{path}': {ex.Message}");
                SetStatus($"Could not load '{Path.GetFileName(path)}'.", isError: true);
            }
        }

        if (recordHistory)
        {
            PushAddNode(entry);
        }

        if (!string.IsNullOrWhiteSpace(connectTo) && _nodes.TryGetValue(connectTo, out var target) && target.Output != null)
        {
            ConnectNodes(entry.Id, target.Id);
        }
        StartRoutingForNewSource(entry);
        PublishGraph();
        PublishTelemetry(force: true);
        if (string.IsNullOrWhiteSpace(path))
        {
            SetStatus("Added a file player. Choose a file to load audio.");
        }

        return entry;
    }

    private void ChooseFilePlayerFile(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose an audio file",
            Filter = "Audio files|*.wav;*.mp3;*.flac;*.aiff;*.aif;*.m4a;*.wma;*.ogg|All files|*.*",
            CheckFileExists = true,
            FileName = source.FilePath ?? "",
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Samples),
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        string? previousPath = source.FilePath;
        string path = dialog.FileName;
        source.SetFile(path, source.FileLoop);
        source.SetFileNote(60, 60, 0);
        bool stemBusyHere = string.Equals(_stemNodeId, entry.Id, StringComparison.Ordinal);
        if (stemBusyHere && !_stemIsDownload)
        {
            _stemCancel?.Cancel();
        }

        if (RemoveQueuedStemJob(entry.Id))
        {
            PublishStem(entry.Id, new StemProgress("idle", 0));
        }

        if (!stemBusyHere)
        {
            entry.StemPhase = "idle";
            entry.StemProgress = 0;
            entry.StemError = null;
        }
        ReleaseFrozenProxyPath(previousPath);
        entry.Title = Path.GetFileNameWithoutExtension(path);
        source.Title = entry.Title;
        PublishGraph();
        PublishTelemetry(force: true);
        _ = DetectFileRootNoteAfterLoad(entry.Id, path);
        SetStatus($"File loaded: {Path.GetFileName(path)}. Press Start to play.");
    }

    private void SetFilePlayerLoop(string id, bool loop)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.SetFileLoop(loop);
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetFilePlayerSpeed(string id, float speed)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }
        source.SetFileSpeed(speed);
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetFilePlayerNote(string id, int root, int target, float cents)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.SetFileNote(root, target, cents);
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetFilePlayerTapeMode(string id, bool enabled)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.SetFileTapeMode(enabled);
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private async void DetectFileRootNote(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            return;
        }

        string path = source.FilePath;
        int midi = await Task.Run(() => SampleNoteDetector.DetectRootMidi(path, out _));
        if (!_nodes.TryGetValue(id, out entry) || entry.Source is not { Kind: SourceKind.File } current ||
            !string.Equals(current.FilePath, path, StringComparison.Ordinal))
        {
            return;
        }

        if (midi <= 0)
        {
            SetStatus($"{entry.Title}: could not detect a stable note.", isError: true);
            return;
        }

        current.SetFileNote(midi, midi, 0);
        PublishGraph();
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: root note {MidiNoteName(midi)}.");
    }

    private static string MidiNoteName(int midi)
    {
        string[] names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        int note = Math.Clamp(midi, 0, 127);
        return names[note % 12] + (note / 12 - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task DetectFileRootNoteAfterLoad(string id, string path)
    {
        int midi = await Task.Run(() => SampleNoteDetector.DetectRootMidi(path, out _));
        if (midi <= 0 ||
            !_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.File } source ||
            !string.Equals(source.FilePath, path, StringComparison.Ordinal) ||
            source.FileRootNote != 60 ||
            source.FileTargetNote != 60 ||
            Math.Abs(source.FilePitchCents) > 0.01f)
        {
            return;
        }

        source.SetFileNote(midi, midi, 0);
        PublishGraph();
        PublishTelemetry(force: true);
    }
    
    private void SetSynth(BridgeMessage message)
    {
        string id = String(message, "id");
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.Synth } source)
        {
            return;
        }

        var waveform = Enum.TryParse<ToneWaveform>(
            String(message, "waveform", source.Synth.Waveform.ToString()), ignoreCase: true, out var parsed)
            ? parsed
            : source.Synth.Waveform;
        var settings = new SynthSettings(
            (float)Number(message, "frequency", source.Synth.Frequency),
            waveform,
            (float)Number(message, "level", source.Synth.LevelDb),
            (float)Number(message, "harmonics", source.Synth.Harmonics),
            (float)Number(message, "detune", source.Synth.DetuneCents),
            (float)Number(message, "noise", source.Synth.Noise),
            (float)Number(message, "cutoff", source.Synth.CutoffHz),
            (float)Number(message, "resonance", source.Synth.Resonance),
            (float)Number(message, "movement", source.Synth.Movement),
            (float)Number(message, "lfoRate", source.Synth.LfoRateHz),
            (float)Number(message, "width", source.Synth.StereoWidth));
        var previous = source.Synth;
        source.SetSynth(settings);
        PushAction("Change sound generator",
            undo: () => ApplySynth(id, previous, true),
            redo: () => ApplySynth(id, settings, true),
            coalesceKey: $"synth:{id}");
        if (Bool(message, "commit", true))
        {
            PublishGraph();
            PublishTelemetry(force: true);
        }
    }

    private void ApplySynth(string id, SynthSettings settings, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.Synth } source)
        {
            return;
        }

        source.SetSynth(settings);
        if (publish)
        {
            PublishGraph();
            PublishTelemetry(force: true);
        }
    }

    private void SetNodeMetronome(string id, float bpm, int beatsPerBar)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { IsMetronome: true } source)
        {
            return;
        }

        source.SetMetronome(bpm, beatsPerBar);
        PublishGraph();
    }

    private void SetTone(string id, float frequency, string waveform, float levelDb)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.Tone } source)
        {
            return;
        }

        ToneWaveform wave = Enum.TryParse<ToneWaveform>(waveform, ignoreCase: true, out var parsed)
            ? parsed
            : source.ToneWave;
        float oldFrequency = source.ToneFrequency;
        ToneWaveform oldWave = source.ToneWave;
        float oldLevel = source.ToneLevelDb;
        source.SetTone(frequency, wave, levelDb);
        PublishGraph();
        PushAction("Change test tone",
            undo: () => ApplyTone(id, oldFrequency, oldWave, oldLevel, publish: true),
            redo: () => ApplyTone(id, frequency, wave, levelDb, publish: true),
            coalesceKey: $"tone:{id}");
    }

    private void ApplyTone(string id, float frequency, ToneWaveform waveform, float levelDb, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.Tone } source)
        {
            return;
        }

        source.SetTone(frequency, waveform, levelDb);
        if (publish) PublishGraph();
    }

    private void ChooseImpulseResponse(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            entry.Modifier.Processors.OfType<IImpulseResponseProcessor>().FirstOrDefault() is not { } processor)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose an impulse response",
            Filter = "Impulse responses|*.wav;*.aif;*.aiff;*.flac;*.mp3|All files|*.*",
            CheckFileExists = true,
            FileName = processor.ImpulseResponsePath ?? "",
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Samples),
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        try
        {
            processor.LoadImpulseResponse(dialog.FileName);
            SetStatus($"Impulse response loaded: {processor.ImpulseResponseName}.");
        }
            catch (Exception ex)
            {
                ShowError($"Could not load the impulse response: {ex.Message}", ex);
            }

        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ClearImpulseResponse(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            entry.Modifier.Processors.OfType<IImpulseResponseProcessor>().FirstOrDefault() is not { } processor)
        {
            return;
        }

        processor.ClearImpulseResponse();
        SetStatus("Using the built-in room impulse response.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ChooseNoiseProfile(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            entry.Modifier.Processors.OfType<INoiseProfileProcessor>().FirstOrDefault() is not { } processor)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a noise floor recording",
            Filter = "Audio files|*.wav;*.aif;*.aiff;*.flac;*.mp3|All files|*.*",
            CheckFileExists = true,
            FileName = processor.NoiseProfilePath ?? "",
            InitialDirectory = RuseFolders.Ensure(RuseFolders.Samples),
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        try
        {
            processor.LoadNoiseProfile(dialog.FileName);
            _graph.RefreshModifiers();
            SetStatus($"Noise floor loaded: {processor.NoiseProfileName}.");
        }
        catch (Exception ex)
        {
            ShowError("Could not load the noise floor: " + ex.Message, ex);
        }

        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ClearNoiseProfile(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            entry.Modifier.Processors.OfType<INoiseProfileProcessor>().FirstOrDefault() is not { } processor)
        {
            return;
        }

        processor.ClearNoiseProfile();
        _graph.RefreshModifiers();
        SetStatus("Noise floor cleared.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetFilePlayerOutput(string id, string outputId)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        var existing = _links
            .Where(link => link.Kind == "direct" && link.From == entry.Id)
            .ToList();
        foreach (var link in existing)
        {
            _links.Remove(link);
            if (_nodes.TryGetValue(link.To, out var outputEntry) && outputEntry.Output != null)
            {
                _graph.Disconnect(source, outputEntry.Output);
            }
        }

        if (existing.Count > 0)
        {
            InvalidateLinkIndex();
        }

        source.SelectedOutputId = string.IsNullOrWhiteSpace(outputId) ? null : outputId;
        if (!string.IsNullOrWhiteSpace(outputId) &&
            _nodes.TryGetValue(outputId, out var target) && target.Output != null)
        {
            ConnectEntries(entry, target, publish: false);
        }

        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void RestartFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        if (!_graph.AutoRun)
        {
            SetStatus("Start routing before restarting the file player.");
            return;
        }

        source.RestartFile();
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: restarting from the beginning.");
    }

    private void StartFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        if (!source.HasFile)
        {
            SetStatus("Choose an audio file first.", isError: true);
            return;
        }

        if (!_graph.AutoRun)
        {
            SetStatus("Start routing before playing the file.", isError: true);
            return;
        }

        try
        {
            source.StartAt(_graph.NextFileStartTimestamp());
            PublishGraph();
            PublishTelemetry(force: true);
            SetStatus($"{entry.Title}: playing.");
        }
        catch (Exception ex)
        {
            ShowError($"Could not play '{entry.Title}': {ex.Message}", ex);
        }
    }

    private void StopFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.Stop();
        PublishGraph();
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: stopped.");
    }

    private void PauseFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.PauseFile();
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: paused.");
    }

    private void ResumeFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.ResumeFile();
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: playing.");
    }

    private async void AnalyzeFilePlayer(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Source is not { Kind: SourceKind.File } source ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            return;
        }

        string path = source.FilePath;
        SetStatus($"{entry.Title}: analyzing {Path.GetFileName(path)}...");
        try
        {
            var analysis = await Task.Run(() => AudioFileAnalysis.Analyze(path, CancellationToken.None));
            Post("file-analysis", new { id, analysis });
            SetStatus($"{entry.Title}: analysis ready.");
        }
        catch (Exception ex)
        {
            Post("file-analysis", new { id, error = ex.Message });
            SetStatus($"{entry.Title}: could not analyze the file: {ex.Message}", isError: true);
        }
    }

    private void SeekFilePlayer(string id, double seconds)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.File } source)
        {
            return;
        }

        source.SeekFile(seconds);
        PublishTelemetry(force: true);
        SetStatus($"{entry.Title}: jumped to {TimeSpan.FromSeconds(Math.Max(0, seconds)):mm\\:ss}.");
    }

    private void SetSourceChannels(
        string id,
        string mode,
        int pair,
        int monoChannel,
        bool includeLfe)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { } source)
        {
            return;
        }

        if (!Enum.TryParse<SourceChannelMode>(mode, ignoreCase: true, out var parsed))
        {
            parsed = SourceChannelMode.Auto;
        }

        source.SetChannelMode(parsed, pair, monoChannel, includeLfe);
        PublishGraph();
    }
}
