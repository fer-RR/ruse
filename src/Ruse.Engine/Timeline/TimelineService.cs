using NAudio.Effects;
using NAudio.Wave;
using Ruse.App.Diagnostics;
using Signalsmith;

namespace Ruse.App.Audio;

/// <summary>
/// Sample-addressed timeline playback for the existing graph. The render thread
/// calls <see cref="RenderBlock"/> once per graph block; track sources publish
/// exactly the frames for that block, so clip starts and seeks are sample
/// accurate relative to the engine clock.
/// </summary>
public sealed partial class TimelineService : IDisposable
{
    public const string ClipPitchAutomationPrefix = "clip:";
    public const float MaxClipPitchSemitones = 24f;

    internal static int MaxClipSamples => AudioEngineConfig.SampleRate * 60 * 10;
    private const int MaxMidiNotesPerClip = 20_000;
    public static int StreamingThresholdFrames
    {
        get => StreamingAudioCache.StreamingThresholdFrames;
        set => StreamingAudioCache.StreamingThresholdFrames = Math.Max(1, value);
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, TrackPlayback> _tracks = new();
    private List<TimelineClip> _clipboard = new();
    private TrackPlayback[] _trackSnapshot = Array.Empty<TrackPlayback>();
    private TimelineProject _project = new();
    private long _playheadSample;
    private int _seekGeneration;
    private long _resetGeneration;
    private long _renderResetGeneration;
    private volatile bool _playing;
    private volatile RenderState _renderState = new(Array.Empty<TrackPlayback>(), -1, -1);

    private sealed record HistorySnapshot(TimelineProject Project, long MetadataBytes);
    private sealed record RenderState(TrackPlayback[] Tracks, long LoopStart, long LoopEnd);

    private readonly List<HistorySnapshot> _undoHistory = new();
    private readonly List<HistorySnapshot> _redoHistory = new();
    private readonly Dictionary<float[], int> _historyArrays = new(ReferenceEqualityComparer.Instance);
    private readonly StreamingAudioStore _streamStore = new();
    private long _historyArrayBytes;
    private long _historyMetadataBytes;
    private int _maxUndoSteps = 50;
    private long _maxUndoBytes = 512L * 1024 * 1024;

    private void PublishRenderState() =>
        _renderState = new(_trackSnapshot, _project.LoopStartSample, _project.LoopEndSample);

    public TimelineProject Project => _project;
    public int SampleRate => AudioEngineConfig.SampleRate;
    public long PlayheadSample { get { lock (_gate) return _playheadSample; } }
    public bool IsPlaying { get { lock (_gate) return _playing; } }

    /// <summary>Lock-free playback state for real-time callers.</summary>
    public bool IsPlayingNow => _playing;

    /// <summary>
    /// Last sample owned by a clip. Each track caches its own end when its
    /// clips change, so the UI timer only walks the track list.
    /// </summary>
    public long ContentEndSample
    {
        get
        {
            var tracks = _renderState.Tracks;
            long end = 0;
            for (int i = 0; i < tracks.Length; i++)
            {
                long trackEnd = tracks[i].ContentEnd;
                if (trackEnd > end)
                {
                    end = trackEnd;
                }
            }

            return end;
        }
    }

    /// <summary>True when a loop range would keep playback running at the end.</summary>
    public bool HasLoop => _renderState.LoopEnd > _renderState.LoopStart;

    public bool HasTracks { get { lock (_gate) return _tracks.Count > 0; } }
    public bool CanUndo { get { lock (_gate) return _undoHistory.Count > 0; } }
    public bool CanRedo { get { lock (_gate) return _redoHistory.Count > 0; } }
    public long HistoryBytes { get { lock (_gate) return _historyMetadataBytes + _historyArrayBytes; } }

    public void SetHistoryLimits(int maxSteps, long maxBytes)
    {
        lock (_gate)
        {
            _maxUndoSteps = Math.Max(1, maxSteps);
            _maxUndoBytes = Math.Max(16L * 1024 * 1024, maxBytes);
            TrimHistory();
        }
    }
    public Action<string, int, int, float>? ApplyAutomation { get; set; }
    public Action<string, float>? ApplyGeneratorGate { get; set; }

    public readonly record struct TimelineMidiEvent(byte Status, byte Data1, byte Data2, int SampleOffset);
    public delegate void TimelineMidiSink(string nodeId, TimelineMidiEvent[] events, int count);

    /// <summary>Receives scheduled MIDI-clip events for the current block.</summary>
    public TimelineMidiSink? SendTimelineMidi { get; set; }
    /// <summary>Sends all-notes-off, for example when a loop wraps or playback stops.</summary>
    public Action? MidiPanic { get; set; }

    /// <summary>Sends all-notes-off for one generator node when its track goes silent.</summary>
    public Action<string>? MidiTrackPanic { get; set; }

    private readonly TimelineMidiEvent[] _midiScratch = new TimelineMidiEvent[512];

    /// <summary>
    /// Optional offline processors used by BounceToWave. The renderer receives
    /// one track at a time, then the summed master block. Instances must be
    /// stateful for the whole bounce so reverb and delay tails are continuous.
    /// </summary>
    public Action<TimelineTrack, float[], int>? TrackProcessor { get; set; }
    public Action<float[], int>? MasterProcessor { get; set; }
    public double BounceTailSeconds { get; set; } = 2.0;
    public Action? HistoryTrimmed { get; set; }

    /// <summary>
    /// Offline renderers set this so a missing streamed block waits for the
    /// prefetch worker instead of rendering silence. Never set on live playback.
    /// </summary>
    public bool OfflineStreamWait { get; set; }

    public long DecodedAudioBudgetBytes { get; set; }

    public void LoadProject(TimelineProject? project, bool loadPeaks = true)
    {
        project ??= new TimelineProject();
        project.Tracks ??= new();
        project.Tracks.RemoveAll(track => track == null);
        foreach (var track in project.Tracks)
        {
            track.Id = string.IsNullOrWhiteSpace(track.Id) ? Guid.NewGuid().ToString("N") : track.Id;
            track.Clips ??= new();
            track.Clips.RemoveAll(clip => clip == null);
            track.Automation ??= new();
            track.Automation.RemoveAll(lane => lane == null);
            foreach (var clip in track.Clips)
            {
                clip.Id = string.IsNullOrWhiteSpace(clip.Id) ? Guid.NewGuid().ToString("N") : clip.Id;
                clip.Peaks ??= Array.Empty<float>();
                clip.MidiNotes ??= new();
                clip.MidiNotes.RemoveAll(note => note == null);
                clip.MidiControllers ??= new();
                clip.MidiControllers.RemoveAll(item => item == null);
                clip.MidiPitchBends ??= new();
                clip.MidiPitchBends.RemoveAll(item => item == null);
                if (clip.IsMidi || clip.MidiNotes.Count > 0 ||
                    clip.MidiControllers.Count > 0 || clip.MidiPitchBends.Count > 0)
                {
                    clip.IsMidi = true;
                    clip.LengthSamples = Math.Clamp(clip.LengthSamples, 1, MaxClipSamples);
                    clip.MidiNotes = SanitizeMidiNotes(clip.MidiNotes, clip.LengthSamples);
                    clip.MidiControllers = SanitizeMidiControllers(
                        clip.MidiControllers, clip.LengthSamples);
                    clip.MidiPitchBends = SanitizeMidiPitchBends(
                        clip.MidiPitchBends, clip.LengthSamples);
                    clip.SourceOffsetSamples = 0;
                }
            }

            foreach (var lane in track.Automation)
            {
                lane.Id = string.IsNullOrWhiteSpace(lane.Id) ? Guid.NewGuid().ToString("N") : lane.Id;
                lane.Points ??= new();
                lane.Points.RemoveAll(point => point == null);
            }
        }

        if (!double.IsFinite(project.Tempo) || project.Tempo < 20.0 || project.Tempo > 300.0)
        {
            project.Tempo = 120.0;
        }

        project.TimeSignatureNumerator = Math.Clamp(project.TimeSignatureNumerator, 1, 16);
        project.TimeSignatureDenominator = project.TimeSignatureDenominator is 1 or 2 or 4 or 8 or 16
            ? project.TimeSignatureDenominator
            : 4;
        project.Markers ??= new();
        project.Markers.RemoveAll(marker => marker == null);
        foreach (var marker in project.Markers)
        {
            marker.Id = string.IsNullOrWhiteSpace(marker.Id) ? Guid.NewGuid().ToString("N") : marker.Id;
            marker.StartSample = Math.Max(0, marker.StartSample);
            marker.EndSample = marker.EndSample > marker.StartSample ? marker.EndSample : -1;
        }

        if (project.LoopStartSample < 0 || project.LoopEndSample <= project.LoopStartSample)
        {
            project.LoopStartSample = -1;
            project.LoopEndSample = -1;
        }

        foreach (var track in project.Tracks)
        {
            foreach (var lane in track.Automation)
            {
                lane.Points = NormalizeAutomationPoints(lane.Points);
            }
        }

        var pitchedClips = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in project.Tracks)
        {
            foreach (var lane in track.Automation)
            {
                if (lane.TargetNodeId.StartsWith(ClipPitchAutomationPrefix, StringComparison.Ordinal))
                {
                    pitchedClips.Add(lane.TargetNodeId[ClipPitchAutomationPrefix.Length..]);
                }
            }
        }

        var loaded = new List<(TimelineTrack Track, float[]?[] Audio)>();
        // A saved project can reference the same file from many clips (loops,
        // duplicated sections, restored duplicates). Decode or cache each file
        // once and share the result instead of multiplying load time and memory
        // by the clip count. Long files stay on disk; short files stay in RAM.
        var audioCache = new Dictionary<string, (float[]? Audio, StreamedClipInfo? Streamed, float[] Peaks)>(
            StringComparer.OrdinalIgnoreCase);
        var peakCache = new Dictionary<float[], float[]>();
        var countedAudio = new HashSet<float[]>();
        long decodedBytes = 0;
        foreach (var track in project.Tracks)
        {
            var audio = new float[]?[track.Clips.Count];
            for (int i = 0; i < track.Clips.Count; i++)
            {
                var clip = track.Clips[i];
                try
                {
                    if (clip.Audio != null)
                    {
                        CountAudio(clip.Audio);
                        audio[i] = clip.Audio;
                        clip.StreamedAudio = null;
                        if (loadPeaks && clip.Peaks.Length == 0)
                        {
                            clip.Peaks = PeaksFor(clip.Audio);
                        }

                        continue;
                    }

                    if (TrustedPath.IsLocalFile(clip.SourcePath) && File.Exists(clip.SourcePath))
                    {
                        bool forceDecode = pitchedClips.Contains(clip.Id) ||
                            Math.Abs(clip.PitchSemitones) > 0.0001f;
                        string cacheKey = (forceDecode ? "d:" : "s:") + clip.SourcePath;
                        if (!audioCache.TryGetValue(cacheKey, out var prepared))
                        {
                            if (forceDecode)
                            {
                                float[] samples = LoadClip(clip.SourcePath);
                                CountAudio(samples);
                                prepared = (samples, null,
                                    loadPeaks ? PeaksFor(samples) : Array.Empty<float>());
                            }
                            else
                            {
                                long remainingBudget = DecodedAudioBudgetBytes > 0
                                    ? Math.Max(0, DecodedAudioBudgetBytes - decodedBytes)
                                    : long.MaxValue;
                                if (!StreamingAudioCache.TryPrepare(
                                        clip.SourcePath, out var samples, out var streamed,
                                        out var peaks, out var prepareError,
                                        maxDecodedBytes: remainingBudget))
                                {
                                    if (prepareError.Contains(
                                            "memory budget", StringComparison.Ordinal))
                                    {
                                        throw new TimelineAudioBudgetException();
                                    }

                                    throw new InvalidOperationException(prepareError);
                                }

                                if (samples != null)
                                {
                                    CountAudio(samples);
                                }

                                prepared = (samples, streamed, peaks);
                            }

                            audioCache[cacheKey] = prepared;
                        }

                        audio[i] = prepared.Audio;
                        clip.StreamedAudio = prepared.Streamed;
                        if (loadPeaks && clip.Peaks.Length == 0 && prepared.Peaks.Length > 0)
                        {
                            clip.Peaks = prepared.Peaks;
                        }
                    }
                    else
                    {
                        audio[i] = null;
                        clip.StreamedAudio = null;
                    }
                }
                catch (TimelineAudioBudgetException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Ruse.App.Diagnostics.AppLog.Warning($"Timeline clip '{clip.Name}' could not be restored: {ex.Message}");
                    audio[i] = null;
                    clip.StreamedAudio = null;
                }
            }

            loaded.Add((track, audio));
        }

        float[] PeaksFor(float[] samples)
        {
            if (!peakCache.TryGetValue(samples, out var peaks))
            {
                peaks = ComputePeaks(samples);
                peakCache[samples] = peaks;
            }

            return peaks;
        }

        void CountAudio(float[] samples)
        {
            if (!countedAudio.Add(samples))
            {
                return;
            }

            long bytes = (long)samples.Length * sizeof(float);
            if (DecodedAudioBudgetBytes > 0 && decodedBytes + bytes > DecodedAudioBudgetBytes)
            {
                throw new TimelineAudioBudgetException();
            }

            decodedBytes += bytes;
        }

        lock (_gate)
        {
            _project = project;
            _tracks.Clear();
            // Project load replaces every streamed clip; release the previous
            // project's block cache, frame registrations and file handles.
            _streamStore.Reset();
            foreach (var (track, audio) in loaded)
            {
                var playback = new TrackPlayback(track);
                for (int i = 0; i < track.Clips.Count; i++)
                {
                    var clip = track.Clips[i];
                    clip.Audio = audio[i];
                    if (clip.Audio != null && clip.LengthSamples <= 0)
                    {
                        clip.LengthSamples = clip.Audio.Length / 2;
                    }
                    else if (clip.StreamedAudio != null && clip.LengthSamples <= 0)
                    {
                        clip.LengthSamples = clip.StreamedAudio.FrameCount;
                    }
                }

                // The constructor cached the content end before the inferred
                // lengths above were applied, so refresh the snapshot now.
                playback.RefreshClips();
                _tracks[track.Id] = playback;
            }

            foreach (var (track, _) in loaded)
            {
                foreach (var clip in track.Clips)
                {
                    if (clip.StreamedAudio is not { } streamed)
                    {
                        continue;
                    }

                    _streamStore.Register(streamed.CachePath, streamed.FrameCount);
                    int block = (int)(Math.Clamp(
                        clip.SourceOffsetSamples, 0, Math.Max(0, streamed.FrameCount - 1)) /
                        StreamingAudioCache.BlockFrames);
                    _streamStore.Prefetch(streamed.CachePath, block, count: 1);
                }
            }

            _trackSnapshot = _tracks.Values.ToArray();
            _playheadSample = 0;
            _playing = false;
            PublishRenderState();
            ClearHistory();
        }
    }

    public TimelineTrack AddTrack(string? name = null)
    {
        lock (_gate)
        {
            var track = new TimelineTrack
            {
                Name = string.IsNullOrWhiteSpace(name) ? $"Track {_tracks.Count + 1}" : name!,
            };
            _project.Tracks.Add(track);
            _tracks[track.Id] = new TrackPlayback(track);
            _trackSnapshot = _tracks.Values.ToArray();
            PublishRenderState();
            ClearRedo();
            return track;
        }
    }

    public TimelineTrack AddGeneratorTrack(string generatorNodeId, string? name = null)
    {
        lock (_gate)
        {
            var track = new TimelineTrack
            {
                Name = string.IsNullOrWhiteSpace(name) ? $"Track {_tracks.Count + 1}" : name!,
                GeneratorNodeId = generatorNodeId,
            };
            _project.Tracks.Add(track);
            _tracks[track.Id] = new TrackPlayback(track);
            _trackSnapshot = _tracks.Values.ToArray();
            PublishRenderState();
            ClearRedo();
            return track;
        }
    }

    public void AttachSource(string trackId, SourceNode source)
    {
        lock (_gate)
        {
            if (_tracks.TryGetValue(trackId, out var playback))
            {
                playback.Source = source;
                playback.Track.SourceNodeId = source.Id;
            }
        }
    }

    /// <summary>
    /// Rebuilds one track's playback snapshot after its clips were replaced
    /// outside the normal clip APIs (for example the offline bounce).
    /// </summary>
    public void RefreshTrack(string trackId)
    {
        lock (_gate)
        {
            if (_tracks.TryGetValue(trackId, out var playback))
            {
                playback.RefreshClips();
                playback.RefreshAutomation();
                PublishRenderState();
            }
        }
    }

    public bool AddGeneratorClip(string trackId, long startSample, long lengthSamples, string? name, out string error)
    {
        error = "";
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                error = "Timeline track not found.";
                return false;
            }

            if (lengthSamples <= 0)
            {
                error = "The generator clip needs a duration.";
                return false;
            }

            Remember();
            playback.Track.Clips.Add(new TimelineClip
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Generator" : name,
                StartSample = Math.Max(0, startSample),
                LengthSamples = lengthSamples,
            });
            playback.RefreshClips();
            playback.RefreshAutomation();
            return true;
        }
    }

    public bool AddClip(string trackId, string path, out string error, long? startSample = null)
    {
        error = "";
        if (!StreamingAudioCache.TryPrepare(
                path, out float[]? audio, out StreamedClipInfo? streamed,
                out float[] peaks, out string prepareError,
                maxDecodedBytes: DecodedAudioBudgetBytes > 0
                    ? DecodedAudioBudgetBytes
                    : long.MaxValue))
        {
            error = "Could not load the clip: " + prepareError;
            return false;
        }

        if (audio != null)
        {
            return AddClipFromAudio(trackId, path, audio, out error, startSample);
        }

        if (streamed == null)
        {
            error = "The clip contains no audio.";
            return false;
        }

        return AddStreamedClip(trackId, path, streamed, peaks, out error, startSample);
    }

    private bool AddStreamedClip(
        string trackId, string path, StreamedClipInfo streamed, float[] peaks,
        out string error, long? startSample)
    {
        error = "";
        if (streamed.FrameCount <= 0)
        {
            error = "The clip contains no audio.";
            return false;
        }

        if (streamed.FrameCount > MaxClipSamples)
        {
            error = "The clip is longer than the 10 minute MVP limit.";
            return false;
        }

        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                error = "Timeline track not found.";
                return false;
            }

            Remember();
            long start = startSample.HasValue ? Math.Max(0, startSample.Value) : 0;
            if (!startSample.HasValue)
            {
                foreach (var existing in playback.Track.Clips)
                {
                    start = Math.Max(start, existing.StartSample + existing.LengthSamples);
                }
            }

            playback.Track.Clips.Add(new TimelineClip
            {
                Name = Path.GetFileNameWithoutExtension(path),
                SourcePath = path,
                StartSample = start,
                LengthSamples = streamed.FrameCount,
                StreamedAudio = streamed,
                Peaks = peaks,
            });
            playback.RefreshClips();
            playback.RefreshAutomation();
        }

        _streamStore.Register(streamed.CachePath, streamed.FrameCount);
        _streamStore.Prefetch(streamed.CachePath, 0);
        _streamStore.WaitForBlock(streamed.CachePath, 0, 100);
        lock (_gate)
        {
            RetainStreamedCacheLocked();
        }

        return true;
    }

    /// <summary>
    /// Adds a clip whose audio is already decoded. Offline renders use this to
    /// avoid reading the file they just wrote back from disk.
    /// </summary>
    public bool AddClipFromAudio(
        string trackId, string path, float[] audio, out string error, long? startSample = null)
    {
        error = "";
        if (audio.Length == 0)
        {
            error = "The clip contains no audio.";
            return false;
        }

        if (audio.Length / 2 > MaxClipSamples)
        {
            error = "The clip is longer than the 10 minute MVP limit.";
            return false;
        }

        float[] peaks = ComputePeaks(audio);

        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                error = "Timeline track not found.";
                return false;
            }

            if (!FitsDecodedAudioBudget(audio))
            {
                error = "This clip would exceed the safe memory budget for decoded audio. " +
                    "Remove some audio tracks or close other applications first.";
                return false;
            }

            Remember();
            long start = startSample.HasValue ? Math.Max(0, startSample.Value) : 0;
            if (!startSample.HasValue)
            {
                foreach (var existing in playback.Track.Clips)
                {
                    start = Math.Max(start, existing.StartSample + existing.LengthSamples);
                }
            }

            var clip = new TimelineClip
            {
                Name = Path.GetFileNameWithoutExtension(path),
                SourcePath = path,
                StartSample = start,
                LengthSamples = audio.Length / 2,
                Audio = audio,
                Peaks = peaks,
            };
            playback.Track.Clips.Add(clip);
            playback.RefreshClips();
            playback.RefreshAutomation();
        }

        return true;
    }

    private void EnsurePitchAutomationAudio(TrackPlayback playback, string targetNodeId)
    {
        if (!targetNodeId.StartsWith(ClipPitchAutomationPrefix, StringComparison.Ordinal))
        {
            return;
        }

        string clipId = targetNodeId[ClipPitchAutomationPrefix.Length..];
        var clip = playback.Track.Clips.FirstOrDefault(item =>
            string.Equals(item.Id, clipId, StringComparison.Ordinal));
        if (clip != null && clip.StreamedAudio != null && !EnsureClipAudio(clip, out string error))
        {
            throw new InvalidOperationException(error);
        }
    }

    private bool EnsureClipAudio(TimelineClip clip, out string error)
    {
        error = "";
        if (clip.Audio != null)
        {
            return true;
        }

        if (clip.StreamedAudio == null)
        {
            error = "The clip has no source audio.";
            return false;
        }

        try
        {
            float[] samples = LoadClip(clip.SourcePath);
            if (!FitsDecodedAudioBudget(samples))
            {
                error = "The clip is too large to decode within the current memory budget.";
                return false;
            }

            clip.Audio = samples;
            clip.StreamedAudio = null;
            if (clip.Peaks.Length == 0)
            {
                clip.Peaks = ComputePeaks(samples);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "The clip audio could not be loaded: " + ex.Message;
            return false;
        }
    }

    private bool FitsDecodedAudioBudget(float[] audio)
    {
        if (DecodedAudioBudgetBytes <= 0)
        {
            return true;
        }

        var live = new HashSet<float[]>();
        long bytes = 0;
        foreach (var track in _project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (clip.Audio != null && live.Add(clip.Audio))
                {
                    bytes += (long)clip.Audio.Length * sizeof(float);
                }
            }
        }

        if (live.Contains(audio))
        {
            return true;
        }

        return bytes + (long)audio.Length * sizeof(float) <= DecodedAudioBudgetBytes;
    }

    public bool UpdateTrack(string trackId, float gain, bool muted, bool solo, bool remember = true)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            float nextGain = Math.Clamp(gain, 0f, 2f);
            if (playback.Track.Gain == nextGain && playback.Track.Muted == muted && playback.Track.Solo == solo)
            {
                return true;
            }

            if (remember)
            {
                Remember();
            }

            playback.Track.Gain = nextGain;
            playback.Track.Muted = muted;
            playback.Track.Solo = solo;
            return true;
        }
    }

    public bool RenameTrack(string trackId, string name, out string error)
    {
        error = "";
        name = (name ?? "").Trim();
        if (name.Length == 0)
        {
            error = "Track name cannot be empty.";
            return false;
        }

        if (name.Length > 80)
        {
            name = name[..80];
        }

        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                error = "Timeline track not found.";
                return false;
            }

            if (playback.Track.Name == name)
            {
                return true;
            }

            Remember();
            playback.Track.Name = name;
            return true;
        }
    }

    public bool StretchClip(string trackId, string clipId, long lengthSamples, string outputPath, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            error = "No stretch destination was provided.";
            return false;
        }

        float[] sourceAudio;
        int sourceFrames;
        int sourceStart;
        int segmentFrames;
        int fadeIn;
        int fadeOut;
        long originalOffset;
        long originalLength;
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                error = "Timeline track not found.";
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null || clip.LengthSamples <= 0)
            {
                error = "The clip has no source audio.";
                return false;
            }

            if (!EnsureClipAudio(clip, out error))
            {
                return false;
            }

            sourceAudio = clip.Audio!;
            sourceFrames = sourceAudio.Length / 2;
            sourceStart = (int)Math.Clamp(clip.SourceOffsetSamples, 0, Math.Max(0, sourceFrames - 1));
            segmentFrames = (int)Math.Min(clip.LengthSamples, sourceFrames - sourceStart);
            fadeIn = clip.FadeInSamples;
            fadeOut = clip.FadeOutSamples;
            originalOffset = clip.SourceOffsetSamples;
            originalLength = clip.LengthSamples;
        }

        if (segmentFrames <= 0)
        {
            error = "The clip has no source audio.";
            return false;
        }

        double factor = lengthSamples / (double)segmentFrames;
        if (factor < 0.5 || factor > 2.0)
        {
            error = "Timeline stretch is limited to 0.5x to 2x.";
            return false;
        }

        if (lengthSamples == segmentFrames)
        {
            return true;
        }

        try
        {
            int target = (int)lengthSamples;
            float[] processed;
            try
            {
                processed = StretchWithSignalsmith(
                    sourceAudio, sourceStart, segmentFrames, target, factor);
            }
            catch (Exception ex)
            {
                AppLog.Warning("Signalsmith timeline stretch failed; using phase vocoder: " + ex.Message);
                processed = StretchWithPhaseVocoder(
                    sourceAudio, sourceStart, segmentFrames, target, factor);
            }

            for (int i = 0; i < processed.Length; i++)
            {
                if (!float.IsFinite(processed[i]))
                {
                    processed[i] = 0f;
                }
            }

            using (var writer = new WaveFileWriter(outputPath, new WaveFormat(SampleRate, 24, 2)))
            {
                writer.WriteSamples(processed, 0, processed.Length);
            }

            lock (_gate)
            {
                if (!_tracks.TryGetValue(trackId, out var playback))
                {
                    DeletePath(outputPath);
                    error = "Timeline track not found.";
                    return false;
                }

                var clip = playback.Track.Clips.FirstOrDefault(item =>
                    string.Equals(item.Id, clipId, StringComparison.Ordinal));
                if (clip == null || !ReferenceEquals(clip.Audio, sourceAudio) ||
                    clip.SourceOffsetSamples != originalOffset || clip.LengthSamples != originalLength)
                {
                    DeletePath(outputPath);
                    error = "The clip changed while stretching.";
                    return false;
                }

                Remember();
                clip.Audio = processed;
                clip.SourcePath = outputPath;
                clip.SourceOffsetSamples = 0;
                clip.LengthSamples = target;
                clip.FadeInSamples = (int)Math.Min(target, Math.Round(fadeIn * factor));
                clip.FadeOutSamples = (int)Math.Min(target, Math.Round(fadeOut * factor));
                clip.Peaks = ComputePeaks(processed);
                playback.RefreshClips();
            }

            return true;
        }
        catch (Exception ex)
        {
            DeletePath(outputPath);
            error = "Could not stretch the clip: " + ex.Message;
            return false;
        }
    }

    private float[] StretchWithSignalsmith(
        float[] sourceAudio,
        int sourceStart,
        int segmentFrames,
        int targetFrames,
        double factor)
    {
        if (targetFrames <= 0 || segmentFrames <= 0 || factor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetFrames));
        }

        var stretch = new Stretch();
        try
        {
            stretch.PresetDefault(2, SampleRate, splitComputation: false);
            stretch.Configure(2, 2048, 512, splitComputation: false);
            stretch.SetTransposeSemitones(0f, 8000f / SampleRate);
            stretch.SetFormantSemitones(0f, compensatePitch: true);
            stretch.Reset();

            int latency = (int)Math.Round(stretch.InputLatency() * factor + stretch.OutputLatency());
            int inputFrames = segmentFrames + (int)Math.Ceiling(latency / factor) + 8;
            int outputFrames = targetFrames + latency + 8;
            if (inputFrames <= 0 || outputFrames <= 0)
            {
                throw new InvalidOperationException("The stretch produced an invalid block size.");
            }

            var input = new float[inputFrames * 2];
            int availableFrames = Math.Min(segmentFrames, sourceAudio.Length / 2 - sourceStart);
            if (availableFrames > 0)
            {
                Array.Copy(sourceAudio, sourceStart * 2, input, 0, availableFrames * 2);
            }

            var output = new float[outputFrames * 2];
            stretch.Process(input, inputFrames, output, outputFrames);

            var processed = new float[targetFrames * 2];
            Array.Copy(output, latency * 2, processed, 0, targetFrames * 2);
            return processed;
        }
        finally
        {
            stretch.Dispose();
        }
    }

    private float[] StretchWithPhaseVocoder(
        float[] sourceAudio,
        int sourceStart,
        int segmentFrames,
        int targetFrames,
        double factor)
    {
        var pitch = new PitchShiftEffect
        {
            FftSize = 2048,
            Oversampling = 4,
            Mix = 1f,
            PitchSemitones = (float)(12.0 * Math.Log2(factor)),
        };
        pitch.Configure(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        int latency = Math.Max(0, pitch.LatencySamples);
        var resampled = new float[(targetFrames + latency) * 2];
        for (int frame = 0; frame < targetFrames; frame++)
        {
            double sourcePosition = frame / factor;
            int index = Math.Min(segmentFrames - 1, (int)sourcePosition);
            int next = Math.Min(segmentFrames - 1, index + 1);
            float t = (float)(sourcePosition - index);
            int from = (sourceStart + index) * 2;
            int to = (sourceStart + next) * 2;
            resampled[frame * 2] = sourceAudio[from] * (1f - t) + sourceAudio[to] * t;
            resampled[(frame * 2) + 1] = sourceAudio[from + 1] * (1f - t) + sourceAudio[to + 1] * t;
        }

        var processed = new float[targetFrames * 2];
        pitch.Process(resampled.AsSpan());
        Array.Copy(resampled, latency * 2, processed, 0,
            Math.Min(processed.Length, Math.Max(0, resampled.Length - latency * 2)));
        return processed;
    }

    public bool NormalizeClip(string trackId, string clipId, out float gain, out string error)
    {
        gain = 1f;
        error = "";
        float[] audio;
        long sourceOffset;
        long lengthSamples;
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                error = "Timeline track not found.";
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null || clip.LengthSamples <= 0)
            {
                error = "The clip has no source audio.";
                return false;
            }

            if (!EnsureClipAudio(clip, out error))
            {
                return false;
            }

            audio = clip.Audio!;
            sourceOffset = clip.SourceOffsetSamples;
            lengthSamples = clip.LengthSamples;
        }

        int audioFrames = audio.Length / 2;
        int start = (int)Math.Clamp(sourceOffset, 0, Math.Max(0, audioFrames - 1));
        int frames = (int)Math.Min(lengthSamples, audioFrames - start);
        float peak = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            int index = (start + frame) * 2;
            peak = Math.Max(peak, Math.Max(Math.Abs(audio[index]), Math.Abs(audio[index + 1])));
        }

        if (peak < 1e-6f)
        {
            error = "The clip is silent.";
            return false;
        }

        float nextGain = Math.Clamp(0.987f / peak, 0.0001f, 4f);
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                error = "Timeline track not found.";
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null ||
                !ReferenceEquals(clip.Audio, audio) ||
                clip.SourceOffsetSamples != sourceOffset ||
                clip.LengthSamples != lengthSamples)
            {
                error = "The clip changed while normalizing.";
                return false;
            }

            Remember();
            clip.Gain = nextGain;
            gain = nextGain;
            return true;
        }
    }

    public bool ReverseClip(string trackId, string clipId, string outputPath, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            error = "No reverse destination was provided.";
            return false;
        }

        float[] sourceAudio;
        int sourceStart;
        int sourceFrames;
        int originalLength;
        bool loop;
        int fadeIn;
        int fadeOut;
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                error = "Timeline track not found.";
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null || clip.LengthSamples <= 0)
            {
                error = "The clip has no source audio.";
                return false;
            }

            if (!EnsureClipAudio(clip, out error))
            {
                return false;
            }

            sourceAudio = clip.Audio!;
            sourceStart = (int)Math.Clamp(clip.SourceOffsetSamples, 0, Math.Max(0, (sourceAudio.Length / 2) - 1));
            sourceFrames = Math.Min((int)Math.Min(int.MaxValue, clip.LengthSamples), (sourceAudio.Length / 2) - sourceStart);
            originalLength = (int)Math.Min(int.MaxValue, clip.LengthSamples);
            loop = clip.Loop;
            fadeIn = clip.FadeInSamples;
            fadeOut = clip.FadeOutSamples;
        }

        if (sourceFrames <= 0)
        {
            error = "The clip has no source audio.";
            return false;
        }

        var reversed = new float[sourceFrames * 2];
        for (int frame = 0; frame < sourceFrames; frame++)
        {
            int from = (sourceStart + sourceFrames - 1 - frame) * 2;
            reversed[frame * 2] = sourceAudio[from];
            reversed[frame * 2 + 1] = sourceAudio[from + 1];
        }

        try
        {
            using (var writer = new WaveFileWriter(outputPath, new WaveFormat(SampleRate, 24, 2)))
            {
                writer.WriteSamples(reversed, 0, reversed.Length);
            }

            lock (_gate)
            {
                if (!_tracks.TryGetValue(trackId, out var playback))
                {
                    DeletePath(outputPath);
                    error = "Timeline track not found.";
                    return false;
                }

                var clip = playback.Track.Clips.FirstOrDefault(item =>
                    string.Equals(item.Id, clipId, StringComparison.Ordinal));
                if (clip == null || !ReferenceEquals(clip.Audio, sourceAudio))
                {
                    DeletePath(outputPath);
                    error = "The clip changed while reversing.";
                    return false;
                }

                Remember();
                clip.Audio = reversed;
                clip.SourcePath = outputPath;
                clip.SourceOffsetSamples = 0;
                clip.LengthSamples = loop ? originalLength : sourceFrames;
                clip.FadeInSamples = Math.Min((int)clip.LengthSamples, fadeOut);
                clip.FadeOutSamples = Math.Min((int)clip.LengthSamples, fadeIn);
                clip.Peaks = ComputePeaks(reversed);
                playback.RefreshClips();
            }

            return true;
        }
        catch (Exception ex)
        {
            DeletePath(outputPath);
            error = "Could not reverse the clip: " + ex.Message;
            return false;
        }
    }

    public bool ConsolidateClips(
        IReadOnlyList<(string TrackId, string ClipId)> selections,
        string outputPath,
        out long startSample,
        out long lengthSamples,
        out float[] audio,
        out string error)
    {
        startSample = 0;
        lengthSamples = 0;
        audio = Array.Empty<float>();
        error = "";
        if (selections.Count == 0)
        {
            error = "Select at least one clip to consolidate.";
            return false;
        }

        var selected = new List<(TimelineClip Clip, float Gain)>();
        lock (_gate)
        {
            var snapshot = CloneProject(_project);
            var tracks = snapshot.Tracks.ToDictionary(track => track.Id, StringComparer.Ordinal);
            foreach (var selection in selections)
            {
                if (!tracks.TryGetValue(selection.TrackId, out var track))
                {
                    continue;
                }

                var clip = track.Clips.FirstOrDefault(item =>
                    string.Equals(item.Id, selection.ClipId, StringComparison.Ordinal));
                if (clip != null && (clip.Audio != null || clip.StreamedAudio != null))
                {
                    selected.Add((clip, track.Gain));
                }
            }

            if (selected.Count == 0)
            {
                error = "The selected clips have no audio to consolidate.";
                return false;
            }

            startSample = selected.Min(item => item.Clip.StartSample);
            lengthSamples = selected.Max(item => item.Clip.StartSample + item.Clip.LengthSamples) - startSample;
        }

        if (lengthSamples > MaxClipSamples)
        {
            error = "The selected clips are longer than the 10 minute clip limit.";
            return false;
        }

        return RenderConsolidated(selected, startSample, lengthSamples, outputPath, out audio, out error);
    }

    public bool ConsolidateRange(
        long startSample, long endSample, string outputPath, out float[] audio, out string error)
    {
        audio = Array.Empty<float>();
        error = "";
        if (startSample < 0 || endSample <= startSample)
        {
            error = "Select a valid time range to consolidate.";
            return false;
        }

        List<(TimelineTrack Track, bool Audible)> tracks;
        bool anySolo;
        lock (_gate)
        {
            var snapshot = CloneProject(_project);
            long projectEnd = 0;
            foreach (var track in snapshot.Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    projectEnd = Math.Max(projectEnd, clip.StartSample + clip.LengthSamples);
                }
            }

            if (startSample >= projectEnd)
            {
                error = "The selected range is outside the timeline.";
                return false;
            }

            endSample = Math.Min(endSample, projectEnd);
            if (endSample <= startSample)
            {
                error = "The selected range has no audio.";
                return false;
            }

            if (endSample - startSample > MaxClipSamples)
            {
                error = "The selected range is longer than the 10 minute clip limit.";
                return false;
            }

            anySolo = snapshot.Tracks.Any(track => track.Solo);
            tracks = snapshot.Tracks
                .Select(track => (track, !track.Muted && (!anySolo || track.Solo)))
                .ToList();
        }

        try
        {
            const int blockFrames = 2048;
            var block = new float[blockFrames * 2];
            var trackBlock = new float[blockFrames * 2];
            var playback = new Dictionary<string, ClipPlayback>(StringComparer.Ordinal);
            var rendered = new float[(int)(endSample - startSample) * 2];
            int writeOffset = 0;
            using var writer = new WaveFileWriter(outputPath, new WaveFormat(SampleRate, 24, 2));
            long position = startSample;
            while (position < endSample)
            {
                int frames = (int)Math.Min(blockFrames, endSample - position);
                Array.Clear(block, 0, frames * 2);
                foreach (var (track, audible) in tracks)
                {
                    if (!audible)
                    {
                        continue;
                    }

                    Array.Clear(trackBlock, 0, frames * 2);
                    MixTrack(track, playback, position, frames, trackBlock, waitForStream: true);
                    for (int i = 0; i < frames * 2; i++)
                    {
                        block[i] += trackBlock[i];
                    }
                }

                Array.Copy(block, 0, rendered, writeOffset, frames * 2);
                writeOffset += frames * 2;
                writer.WriteSamples(block, 0, frames * 2);
                position += frames;
            }

            audio = rendered;
            return true;
        }
        catch (Exception ex)
        {
            DeletePath(outputPath);
            audio = Array.Empty<float>();
            error = "Could not consolidate the range: " + ex.Message;
            return false;
        }
    }

    private bool RenderConsolidated(
        IReadOnlyList<(TimelineClip Clip, float Gain)> clips,
        long startSample,
        long lengthSamples,
        string outputPath,
        out float[] audio,
        out string error)
    {
        audio = Array.Empty<float>();
        error = "";
        if (lengthSamples <= 0 || lengthSamples > MaxClipSamples)
        {
            error = "The consolidated selection is longer than the 10 minute clip limit.";
            return false;
        }

        try
        {
            const int blockFrames = 2048;
            var block = new float[blockFrames * 2];
            var playback = new Dictionary<string, ClipPlayback>(StringComparer.Ordinal);
            var rendered = new float[(int)lengthSamples * 2];
            int writeOffset = 0;
            using var writer = new WaveFileWriter(outputPath,
                new WaveFormat(AudioEngineConfig.SampleRate, 24, 2));
            long position = startSample;
            long end = startSample + lengthSamples;
            while (position < end)
            {
                int frames = (int)Math.Min(blockFrames, end - position);
                Array.Clear(block, 0, frames * 2);
                foreach (var (clip, gain) in clips)
                {
                    if (!playback.TryGetValue(clip.Id, out var state))
                    {
                        state = new ClipPlayback();
                        playback[clip.Id] = state;
                    }

                    MixClipInto(clip, state, gain, position, frames, block, 0, waitForStream: true);
                }

                Array.Copy(block, 0, rendered, writeOffset, frames * 2);
                writeOffset += frames * 2;
                writer.WriteSamples(block, 0, frames * 2);
                position += frames;
            }

            audio = rendered;
            return true;
        }
        catch (Exception ex)
        {
            DeletePath(outputPath);
            audio = Array.Empty<float>();
            error = "Could not consolidate the clips: " + ex.Message;
            return false;
        }
    }
    private static void DeletePath(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
    public bool SetTrackGain(string trackId, float gain)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            float nextGain = Math.Clamp(gain, 0f, 2f);
            if (playback.Track.Gain == nextGain)
            {
                return true;
            }

            Remember();
            playback.Track.Gain = nextGain;
            PublishRenderState();
            return true;
        }
    }

    public bool SetTrackSolo(string trackId, bool solo)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            if (playback.Track.Solo == solo)
            {
                return true;
            }

            Remember();
            playback.Track.Solo = solo;
            PublishRenderState();
            return true;
        }
    }

    public bool SetTrackMuted(string trackId, bool muted)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            if (playback.Track.Muted == muted)
            {
                return true;
            }

            Remember();
            playback.Track.Muted = muted;
            PublishRenderState();
            return true;
        }
    }

    public bool UpdateClip(string trackId, string clipId,
        long? startSample, long? lengthSamples, long? sourceOffsetSamples,
        float? gain, int? fadeInSamples, int? fadeOutSamples, float? pitchSemitones = null)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null)
            {
                return false;
            }

            if (pitchSemitones.HasValue && Math.Abs(pitchSemitones.Value) > 0.0001f &&
                clip.StreamedAudio != null &&
                !EnsureClipAudio(clip, out _))
            {
                return false;
            }

            Remember();
            long oldStart = clip.StartSample;
            if (startSample.HasValue) clip.StartSample = Math.Max(0, startSample.Value);
            if (sourceOffsetSamples.HasValue)
            {
                int frames = clip.FrameCount;
                long maxOffset = frames <= 0 ? long.MaxValue : Math.Max(0, frames - 1);
                clip.SourceOffsetSamples = Math.Clamp(sourceOffsetSamples.Value, 0, maxOffset);
            }

            if (lengthSamples.HasValue)
            {
                int frames = clip.FrameCount;
                int available = frames <= 0
                    ? int.MaxValue
                    : Math.Max(1, (int)Math.Min(int.MaxValue, frames - clip.SourceOffsetSamples));
                clip.LengthSamples = clip.Loop
                    ? Math.Max(1, lengthSamples.Value)
                    : Math.Clamp(lengthSamples.Value, 1, available);
            }

            if (clip.IsMidi)
            {
                clip.LengthSamples = Math.Min(clip.LengthSamples, MaxClipSamples);
            }

            if (gain.HasValue) clip.Gain = Math.Clamp(gain.Value, 0f, 4f);
            if (pitchSemitones.HasValue)
            {
                clip.PitchSemitones = Math.Clamp(pitchSemitones.Value,
                    -MaxClipPitchSemitones, MaxClipPitchSemitones);
            }

            if (fadeInSamples.HasValue) clip.FadeInSamples = Math.Max(0, fadeInSamples.Value);
            if (fadeOutSamples.HasValue) clip.FadeOutSamples = Math.Max(0, fadeOutSamples.Value);
            clip.FadeInSamples = (int)Math.Min(clip.FadeInSamples, clip.LengthSamples);
            clip.FadeOutSamples = (int)Math.Min(clip.FadeOutSamples, clip.LengthSamples);
            if (clip.IsMidi)
            {
                long startDelta = clip.StartSample - oldStart;
                if (startDelta == 0)
                {
                    clip.MidiNotes = SanitizeMidiNotes(clip.MidiNotes, clip.LengthSamples);
                    clip.MidiControllers = SanitizeMidiControllers(
                        clip.MidiControllers, clip.LengthSamples);
                    clip.MidiPitchBends = SanitizeMidiPitchBends(
                        clip.MidiPitchBends, clip.LengthSamples);
                }
                else
                {
                    clip.MidiNotes = TrimMidiNotes(
                        clip.MidiNotes, startDelta, clip.LengthSamples);
                    clip.MidiControllers = TrimMidiControllers(
                        clip.MidiControllers ?? new List<TimelineMidiControllerEvent>(),
                        startDelta, clip.LengthSamples);
                    clip.MidiPitchBends = TrimMidiPitchBends(
                        clip.MidiPitchBends ?? new List<TimelineMidiPitchBendEvent>(),
                        startDelta, clip.LengthSamples);
                }

                clip.SourceOffsetSamples = 0;
            }

            playback.RefreshClips();
            return true;
        }
    }

    private static List<TimelineMidiNote> TrimMidiNotes(
        IReadOnlyList<TimelineMidiNote> notes, long startDelta, long clipLength)
    {
        var result = new List<TimelineMidiNote>(notes.Count);
        foreach (var note in notes)
        {
            long newStart = note.StartSample - startDelta;
            long newEnd = note.StartSample + note.LengthSamples - startDelta;
            if (newEnd <= 0)
            {
                continue;
            }

            newStart = Math.Max(0, newStart);
            newEnd = Math.Min(newEnd, clipLength);
            if (newEnd <= newStart)
            {
                continue;
            }

            result.Add(new TimelineMidiNote
            {
                StartSample = newStart,
                LengthSamples = newEnd - newStart,
                Channel = Math.Clamp(note.Channel, 0, 15),
                Note = Math.Clamp(note.Note, 0, 127),
                Velocity = Math.Clamp(note.Velocity, 1, 127),
            });
        }

        return result.OrderBy(note => note.StartSample).ToList();
    }

    public TimelineAutomationLane AddAutomationLane(string trackId, string nodeId, int processorIndex, int parameterIndex, float value)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                throw new InvalidOperationException("Timeline track not found.");
            }

            var existing = playback.Track.Automation.FirstOrDefault(item =>
                string.Equals(item.TargetNodeId, nodeId, StringComparison.Ordinal) &&
                item.ProcessorIndex == processorIndex &&
                item.ParameterIndex == parameterIndex);
            if (existing != null)
            {
                return existing;
            }

            EnsurePitchAutomationAudio(playback, nodeId);
            Remember();
            var lane = new TimelineAutomationLane
            {
                TargetNodeId = nodeId,
                ProcessorIndex = processorIndex,
                ParameterIndex = parameterIndex,
                Points =
                {
                    new TimelineAutomationPoint { Sample = 0, Value = value },
                },
            };
            playback.Track.Automation.Add(lane);
            playback.RefreshAutomation();
            return lane;
        }
    }

    public bool SetAutomationPoints(string trackId, string laneId, IEnumerable<TimelineAutomationPoint> points)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            var lane = playback.Track.Automation.FirstOrDefault(item =>
                string.Equals(item.Id, laneId, StringComparison.Ordinal));
            if (lane == null)
            {
                return false;
            }

            EnsurePitchAutomationAudio(playback, lane.TargetNodeId);
            Remember();
            lane.Points = NormalizeAutomationPoints(points);
            return true;
        }
    }

    public bool RemoveAutomationLane(string trackId, string laneId)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback) ||
                !playback.Track.Automation.Any(lane => string.Equals(lane.Id, laneId, StringComparison.Ordinal)))
            {
                return false;
            }

            Remember();
            playback.Track.Automation.RemoveAll(lane =>
                string.Equals(lane.Id, laneId, StringComparison.Ordinal));
            playback.RefreshAutomation();
            return true;
        }
    }

    public bool RemoveTrack(string trackId)
    {
        lock (_gate)
        {
            if (!_tracks.ContainsKey(trackId))
            {
                return false;
            }

            Remember();
            _tracks.Remove(trackId);
            _project.Tracks.RemoveAll(track => string.Equals(track.Id, trackId, StringComparison.Ordinal));
            _trackSnapshot = _tracks.Values.ToArray();
            PublishRenderState();
            RetainStreamedCacheLocked();
            return true;
        }
    }

    public bool SplitClip(string trackId, string clipId, long sample)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null)
            {
                return false;
            }

            long leftLength = sample - clip.StartSample;
            if (leftLength <= 0 || leftLength >= clip.LengthSamples)
            {
                return false;
            }

            Remember();
            long rightLength = clip.LengthSamples - leftLength;
            bool midi = clip.IsMidi;
            var leftNotes = new List<TimelineMidiNote>();
            var rightNotes = new List<TimelineMidiNote>();
            var leftControllers = new List<TimelineMidiControllerEvent>();
            var rightControllers = new List<TimelineMidiControllerEvent>();
            var leftPitchBends = new List<TimelineMidiPitchBendEvent>();
            var rightPitchBends = new List<TimelineMidiPitchBendEvent>();
            if (midi)
            {
                foreach (var note in clip.MidiNotes)
                {
                    long noteEnd = note.StartSample + note.LengthSamples;
                    if (note.StartSample < leftLength)
                    {
                        long end = Math.Min(noteEnd, leftLength);
                        if (end > note.StartSample)
                        {
                            leftNotes.Add(new TimelineMidiNote
                            {
                                StartSample = note.StartSample,
                                LengthSamples = end - note.StartSample,
                                Channel = note.Channel,
                                Note = note.Note,
                                Velocity = note.Velocity,
                            });
                        }
                    }

                    if (noteEnd > leftLength)
                    {
                        long start = Math.Max(note.StartSample, leftLength) - leftLength;
                        long end = noteEnd - leftLength;
                        if (end > start)
                        {
                            rightNotes.Add(new TimelineMidiNote
                            {
                                StartSample = start,
                                LengthSamples = end - start,
                                Channel = note.Channel,
                                Note = note.Note,
                                Velocity = note.Velocity,
                            });
                        }
                    }
                }

                foreach (var controller in clip.MidiControllers ?? new List<TimelineMidiControllerEvent>())
                {
                    if (controller.StartSample < leftLength)
                    {
                        leftControllers.Add(CloneController(controller, controller.StartSample));
                    }
                    else
                    {
                        rightControllers.Add(CloneController(
                            controller, controller.StartSample - leftLength));
                    }
                }

                foreach (var bend in clip.MidiPitchBends ?? new List<TimelineMidiPitchBendEvent>())
                {
                    if (bend.StartSample < leftLength)
                    {
                        leftPitchBends.Add(ClonePitchBend(bend, bend.StartSample));
                    }
                    else
                    {
                        rightPitchBends.Add(ClonePitchBend(
                            bend, bend.StartSample - leftLength));
                    }
                }
            }

            var right = new TimelineClip
            {
                Name = clip.Name,
                SourcePath = clip.SourcePath,
                StartSample = sample,
                LengthSamples = rightLength,
                SourceOffsetSamples = midi ? 0 : clip.SourceOffsetSamples + leftLength,
                Gain = clip.Gain,
                PitchSemitones = clip.PitchSemitones,
                Loop = clip.Loop,
                FadeInSamples = 0,
                FadeOutSamples = (int)Math.Min(clip.FadeOutSamples, rightLength),
                IsMidi = midi,
                StreamedAudio = clip.StreamedAudio,
                MidiNotes = rightNotes,
                MidiControllers = rightControllers,
                MidiPitchBends = rightPitchBends,
                Peaks = clip.Peaks,
                Audio = clip.Audio,
            };

            clip.LengthSamples = leftLength;
            clip.FadeInSamples = (int)Math.Min(clip.FadeInSamples, leftLength);
            clip.FadeOutSamples = 0;
            if (midi)
            {
                clip.MidiNotes = leftNotes;
                clip.MidiControllers = leftControllers;
                clip.MidiPitchBends = leftPitchBends;
                clip.SourceOffsetSamples = 0;
            }

            playback.Track.Clips.Add(right);
            playback.RefreshClips();
            playback.RefreshAutomation();
            return true;
        }
    }

    public bool DuplicateClip(string trackId, string clipId)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null)
            {
                return false;
            }

            Remember();
            playback.Track.Clips.Add(new TimelineClip
            {
                Name = clip.Name,
                SourcePath = clip.SourcePath,
                StartSample = clip.StartSample + clip.LengthSamples,
                LengthSamples = clip.LengthSamples,
                SourceOffsetSamples = clip.SourceOffsetSamples,
                Gain = clip.Gain,
                PitchSemitones = clip.PitchSemitones,
                Loop = clip.Loop,
                FadeInSamples = clip.FadeInSamples,
                FadeOutSamples = clip.FadeOutSamples,
                IsMidi = clip.IsMidi,
                StreamedAudio = clip.StreamedAudio,
                MidiNotes = CloneMidiNotes(clip.MidiNotes),
                MidiControllers = CloneMidiControllers(
                    clip.MidiControllers ?? new List<TimelineMidiControllerEvent>()),
                MidiPitchBends = CloneMidiPitchBends(
                    clip.MidiPitchBends ?? new List<TimelineMidiPitchBendEvent>()),
                Peaks = clip.Peaks,
                Audio = clip.Audio,
            });
            playback.RefreshClips();
            playback.RefreshAutomation();
            return true;
        }
    }

    public bool CrossfadeClip(string trackId, string clipId)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null)
            {
                return false;
            }

            var other = playback.Track.Clips
                .Where(item => !string.Equals(item.Id, clip.Id, StringComparison.Ordinal))
                .Where(item => item.StartSample < clip.StartSample + clip.LengthSamples &&
                               item.StartSample + item.LengthSamples > clip.StartSample)
                .OrderBy(item => Math.Abs(item.StartSample - clip.StartSample))
                .FirstOrDefault();
            if (other == null)
            {
                return false;
            }

            long overlapStart = Math.Max(clip.StartSample, other.StartSample);
            long overlapEnd = Math.Min(clip.StartSample + clip.LengthSamples,
                other.StartSample + other.LengthSamples);
            long overlap = overlapEnd - overlapStart;
            if (overlap <= 0)
            {
                return false;
            }

            Remember();
            var left = clip.StartSample <= other.StartSample ? clip : other;
            var right = ReferenceEquals(left, clip) ? other : clip;
            left.FadeOutSamples = (int)Math.Min(overlap, left.LengthSamples);
            right.FadeInSamples = (int)Math.Min(overlap, right.LengthSamples);
            playback.RefreshClips();
            playback.RefreshAutomation();
            return true;
        }
    }

    public bool SetClipLoop(string trackId, string clipId, bool loop)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null) return false;
            Remember();
            clip.Loop = loop;
            return true;
        }
    }

    public bool RemoveClip(string trackId, string clipId)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback) ||
                !playback.Track.Clips.Any(clip => string.Equals(clip.Id, clipId, StringComparison.Ordinal)))
            {
                return false;
            }

            Remember();
            playback.Track.Clips.RemoveAll(clip => string.Equals(clip.Id, clipId, StringComparison.Ordinal));
            playback.RefreshClips();
            playback.RefreshAutomation();
            RetainStreamedCacheLocked();
            return true;
        }
    }


    public bool MoveClip(string trackId, string clipId, long startSample)
    {
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null)
            {
                return false;
            }

            long nextStart = Math.Max(0, startSample);
            if (clip.StartSample == nextStart)
            {
                return true;
            }

            Remember();
            clip.StartSample = nextStart;
            playback.RefreshClips();
            PublishRenderState();
            return true;
        }
    }

    /// <summary>Moves a clip to another timeline track without changing its audio.</summary>
    public bool MoveClipToTrack(string fromTrackId, string toTrackId, string clipId, long startSample)
    {
        lock (_gate)
        {
            if (string.Equals(fromTrackId, toTrackId, StringComparison.Ordinal))
            {
                return MoveClip(fromTrackId, clipId, startSample);
            }

            if (!_tracks.TryGetValue(fromTrackId, out var from) ||
                !_tracks.TryGetValue(toTrackId, out var to))
            {
                return false;
            }

            var clip = from.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null)
            {
                return false;
            }

            bool fromGenerator = !string.IsNullOrWhiteSpace(from.Track.GeneratorNodeId);
            bool toGenerator = !string.IsNullOrWhiteSpace(to.Track.GeneratorNodeId);
            if (fromGenerator != toGenerator ||
                (fromGenerator && !string.Equals(from.Track.GeneratorNodeId,
                    to.Track.GeneratorNodeId, StringComparison.Ordinal)))
            {
                return false;
            }

            Remember();
            from.Track.Clips.Remove(clip);
            clip.StartSample = Math.Max(0, startSample);
            to.Track.Clips.Add(clip);
            from.RefreshClips();
            from.RefreshAutomation();
            to.RefreshClips();
            to.RefreshAutomation();
            PublishRenderState();
            return true;
        }
    }

    public int RenameSourcePath(string oldPath, string newPath)
    {
        lock (_gate)
        {
            int changed = 0;
            foreach (var track in _project.Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    if (string.Equals(clip.SourcePath, oldPath, StringComparison.OrdinalIgnoreCase))
                    {
                        clip.SourcePath = newPath;
                        changed++;
                    }
                }
            }

            return changed;
        }
    }

    public long TotalLengthSamples()
    {
        lock (_gate)
        {
            long end = 0;
            foreach (var track in _project.Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    end = Math.Max(end, clip.StartSample + clip.LengthSamples);
                }
            }

            return end;
        }
    }

    /// <summary>
    /// Full paths referenced by the live project and both undo stacks. Offline
    /// renders use this to keep files that a history step can still restore.
    /// </summary>
    public HashSet<string> ReferencedSourcePaths(bool includeHistory = true)
    {
        lock (_gate)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddReferencedSourcePaths(_project, paths);
            if (!includeHistory)
            {
                return paths;
            }

            foreach (var snapshot in _undoHistory)
            {
                AddReferencedSourcePaths(snapshot.Project, paths);
            }

            foreach (var snapshot in _redoHistory)
            {
                AddReferencedSourcePaths(snapshot.Project, paths);
            }

            return paths;
        }
    }

    private static void AddReferencedSourcePaths(TimelineProject project, HashSet<string> paths)
    {
        foreach (var track in project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (string.IsNullOrWhiteSpace(clip.SourcePath))
                {
                    continue;
                }

                try
                {
                    paths.Add(Path.GetFullPath(clip.SourcePath));
                }
                catch
                {
                    paths.Add(clip.SourcePath);
                }
            }
        }
    }

    public bool BounceToWave(string path, out string error)
    {
        error = "";
        TimelineProject snapshot;
        long length;
        lock (_gate)
        {
            snapshot = CloneProject(_project);
            length = 0;
            foreach (var track in snapshot.Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    length = Math.Max(length, clip.StartSample + clip.LengthSamples);
                }
            }
        }

        if (length <= 0)
        {
            error = "The timeline has no audio to bounce.";
            return false;
        }

        if (TrackProcessor != null || MasterProcessor != null)
        {
            length += (long)Math.Round(Math.Max(0.0, BounceTailSeconds) * SampleRate);
        }

        try
        {
            const int blockFrames = 2048;
            var block = new float[blockFrames * 2];
            var trackBlock = new float[blockFrames * 2];
            var clipPlayback = new Dictionary<string, ClipPlayback>(StringComparer.Ordinal);
            bool anySolo = snapshot.Tracks.Any(track => track.Solo);
            using var writer = new WaveFileWriter(path, new WaveFormat(SampleRate, 24, 2));
            long position = 0;
            while (position < length)
            {
                int frames = (int)Math.Min(blockFrames, length - position);
                Array.Clear(block, 0, frames * 2);
                foreach (var track in snapshot.Tracks)
                {
                    if (track.Muted || (anySolo && !track.Solo))
                    {
                        continue;
                    }

                    Array.Clear(trackBlock, 0, frames * 2);
                    MixTrack(track, clipPlayback, position, frames, trackBlock, waitForStream: true);
                    TrackProcessor?.Invoke(track, trackBlock, frames);
                    for (int i = 0; i < frames * 2; i++)
                    {
                        block[i] += trackBlock[i];
                    }
                }

                MasterProcessor?.Invoke(block, frames);
                writer.WriteSamples(block, 0, frames * 2);
                position += frames;
            }
        }
        catch (Exception ex)
        {
            error = "Could not bounce the timeline: " + ex.Message;
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }

            return false;
        }

        return true;
    }

    public bool Undo()
    {
        lock (_gate)
        {
            if (_undoHistory.Count == 0)
            {
                return false;
            }

            var snapshot = _undoHistory[^1];
            _undoHistory.RemoveAt(_undoHistory.Count - 1);
            _redoHistory.Add(CreateSnapshot(_project));
            _historyMetadataBytes -= snapshot.MetadataBytes;
            ReleaseProjectArrays(snapshot.Project);
            RestoreState(snapshot.Project);
            TrimHistory();
            return true;
        }
    }

    public bool Redo()
    {
        lock (_gate)
        {
            if (_redoHistory.Count == 0)
            {
                return false;
            }

            var snapshot = _redoHistory[^1];
            _redoHistory.RemoveAt(_redoHistory.Count - 1);
            _undoHistory.Add(CreateSnapshot(_project));
            _historyMetadataBytes -= snapshot.MetadataBytes;
            ReleaseProjectArrays(snapshot.Project);
            RestoreState(snapshot.Project);
            TrimHistory();
            return true;
        }
    }

    private void Remember()
    {
        _undoHistory.Add(CreateSnapshot(_project));
        ClearRedo();
        TrimHistory();
    }

    private void ClearRedo()
    {
        foreach (var snapshot in _redoHistory)
        {
            _historyMetadataBytes -= snapshot.MetadataBytes;
            ReleaseProjectArrays(snapshot.Project);
        }

        _redoHistory.Clear();
    }

    private void ClearHistory()
    {
        _undoHistory.Clear();
        _redoHistory.Clear();
        _historyArrays.Clear();
        _historyArrayBytes = 0;
        _historyMetadataBytes = 0;
        RetainStreamedCacheLocked();
    }

    /// <summary>
    /// Releases streamed cache state that is no longer referenced by the live
    /// project or an undo/redo step. Caller must hold <see cref="_gate"/>.
    /// </summary>
    private void RetainStreamedCacheLocked()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddStreamedPaths(_project, paths);
        foreach (var snapshot in _undoHistory) AddStreamedPaths(snapshot.Project, paths);
        foreach (var snapshot in _redoHistory) AddStreamedPaths(snapshot.Project, paths);
        _streamStore.RetainOnly(paths);
        StreamingAudioCache.TrimToLimit(paths);
    }

    private static void AddStreamedPaths(TimelineProject? project, HashSet<string> paths)
    {
        if (project?.Tracks == null)
        {
            return;
        }

        foreach (var track in project.Tracks)
        {
            if (track?.Clips == null) continue;
            foreach (var clip in track.Clips)
            {
                if (clip?.StreamedAudio is { } streamed)
                {
                    paths.Add(streamed.CachePath);
                }
            }
        }
    }

    private HistorySnapshot CreateSnapshot(TimelineProject project)
    {
        var clone = CloneProject(project);
        long metadata = EstimateProjectBytes(clone);
        RegisterProjectArrays(clone);
        _historyMetadataBytes += metadata;
        return new HistorySnapshot(clone, metadata);
    }

    private void TrimHistory()
    {
        bool removed = false;
        while (_undoHistory.Count > _maxUndoSteps)
        {
            RemoveOldest(_undoHistory);
            removed = true;
        }

        while (_redoHistory.Count > _maxUndoSteps)
        {
            RemoveOldest(_redoHistory);
            removed = true;
        }

        while (_historyMetadataBytes + HistoryExtraArrayBytes() > _maxUndoBytes &&
               (_undoHistory.Count > 0 || _redoHistory.Count > 0))
        {
            if (_undoHistory.Count > 0) RemoveOldest(_undoHistory);
            else RemoveOldest(_redoHistory);
            removed = true;
        }

        if (removed)
        {
            RetainStreamedCacheLocked();
            try
            {
                HistoryTrimmed?.Invoke();
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Audio and peak arrays shared with the live project are already in RAM, so
    /// they must not count against the history budget. Only arrays kept alive
    /// solely by an undo/redo step are extra history memory. Counting live
    /// arrays would otherwise disable undo entirely for long multitrack
    /// projects whose decoded audio is larger than the history cap.
    /// </summary>
    private long HistoryExtraArrayBytes()
    {
        if (_historyArrayBytes <= 0)
        {
            return 0;
        }

        var live = new HashSet<float[]>();
        foreach (var track in _project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (clip.Peaks != null && _historyArrays.ContainsKey(clip.Peaks))
                {
                    live.Add(clip.Peaks);
                }

                if (clip.Audio != null && _historyArrays.ContainsKey(clip.Audio))
                {
                    live.Add(clip.Audio);
                }
            }
        }

        long liveBytes = 0;
        foreach (var array in live)
        {
            liveBytes += (long)array.Length * sizeof(float);
        }

        return Math.Max(0, _historyArrayBytes - liveBytes);
    }

    private void RemoveOldest(List<HistorySnapshot> history)
    {
        var snapshot = history[0];
        history.RemoveAt(0);
        _historyMetadataBytes -= snapshot.MetadataBytes;
        ReleaseProjectArrays(snapshot.Project);
    }

    private void RegisterProjectArrays(TimelineProject project)
    {
        foreach (var track in project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                RegisterArray(clip.Peaks);
                if (clip.Audio != null) RegisterArray(clip.Audio);
            }
        }
    }

    private void ReleaseProjectArrays(TimelineProject project)
    {
        foreach (var track in project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                ReleaseArray(clip.Peaks);
                if (clip.Audio != null) ReleaseArray(clip.Audio);
            }
        }
    }

    private void RegisterArray(float[] array)
    {
        if (_historyArrays.TryGetValue(array, out int count))
        {
            _historyArrays[array] = count + 1;
            return;
        }

        _historyArrays[array] = 1;
        _historyArrayBytes += (long)array.Length * sizeof(float);
    }

    private void ReleaseArray(float[] array)
    {
        if (!_historyArrays.TryGetValue(array, out int count))
        {
            return;
        }

        if (count > 1)
        {
            _historyArrays[array] = count - 1;
            return;
        }

        _historyArrays.Remove(array);
        _historyArrayBytes -= (long)array.Length * sizeof(float);
    }

    private static long EstimateProjectBytes(TimelineProject project)
    {
        long bytes = 512 + ((long)project.Markers.Count * 96);
        foreach (var track in project.Tracks)
        {
            bytes += 256 + ((long)track.Automation.Count * 128);
            foreach (var lane in track.Automation)
            {
                bytes += (long)lane.Points.Count * 24;
            }

            bytes += (long)track.Clips.Count * 320;
            foreach (var clip in track.Clips)
            {
                bytes += (long)clip.MidiNotes.Count * 48;
                bytes += (long)(clip.MidiControllers?.Count ?? 0) * 32;
                bytes += (long)(clip.MidiPitchBends?.Count ?? 0) * 32;
            }
        }

        return bytes;
    }

    private void RestoreState(TimelineProject project)
    {
        var sources = _tracks.Values.ToDictionary(item => item.Track.Id, item => item.Source);
        _project = project;
        _tracks.Clear();
        foreach (var track in project.Tracks)
        {
            var playback = new TrackPlayback(track)
            {
                Source = sources.GetValueOrDefault(track.Id),
            };
            _tracks[track.Id] = playback;
        }

        _trackSnapshot = _tracks.Values.ToArray();
        PublishRenderState();
    }

    private static TimelineProject CloneProject(TimelineProject source, bool includePeaks = true) => new()
    {
        Version = source.Version,
        SampleRate = source.SampleRate,
        Tempo = source.Tempo,
        TimeSignatureNumerator = source.TimeSignatureNumerator,
        TimeSignatureDenominator = source.TimeSignatureDenominator,
        LoopStartSample = source.LoopStartSample,
        LoopEndSample = source.LoopEndSample,
        Markers = source.Markers.Select(marker => new TimelineMarker
        {
            Id = marker.Id,
            Name = marker.Name,
            StartSample = marker.StartSample,
            EndSample = marker.EndSample,
            Color = marker.Color,
        }).ToList(),
        Tracks = source.Tracks.Select(track => new TimelineTrack
        {
            Id = track.Id,
            Name = track.Name,
            SourceNodeId = track.SourceNodeId,
            GeneratorNodeId = track.GeneratorNodeId,
            Gain = track.Gain,
            Muted = track.Muted,
            Solo = track.Solo,
            Clips = track.Clips.Select(clip => new TimelineClip
            {
                Id = clip.Id,
                Name = clip.Name,
                SourcePath = clip.SourcePath,
                StartSample = clip.StartSample,
                LengthSamples = clip.LengthSamples,
                SourceOffsetSamples = clip.SourceOffsetSamples,
                Gain = clip.Gain,
                PitchSemitones = clip.PitchSemitones,
                FadeInSamples = clip.FadeInSamples,
                FadeOutSamples = clip.FadeOutSamples,
                Loop = clip.Loop,
                IsMidi = clip.IsMidi,
                StreamedAudio = clip.StreamedAudio,
                MidiNotes = CloneMidiNotes(clip.MidiNotes),
                MidiControllers = CloneMidiControllers(
                    clip.MidiControllers ?? new List<TimelineMidiControllerEvent>()),
                MidiPitchBends = CloneMidiPitchBends(
                    clip.MidiPitchBends ?? new List<TimelineMidiPitchBendEvent>()),
                Peaks = includePeaks ? clip.Peaks : Array.Empty<float>(),
                Audio = clip.Audio,
            }).ToList(),
            Automation = track.Automation.Select(lane => new TimelineAutomationLane
            {
                Id = lane.Id,
                TargetNodeId = lane.TargetNodeId,
                ProcessorIndex = lane.ProcessorIndex,
                ParameterIndex = lane.ParameterIndex,
                Points = lane.Points.Select(point => new TimelineAutomationPoint
                {
                    Sample = point.Sample,
                    Value = point.Value,
                    Curve = point.Curve,
                }).ToList(),
            }).ToList(),
        }).ToList(),
    };

    public TimelineProject SnapshotProject(bool includePeaks = true)
    {
        lock (_gate)
        {
            return CloneProject(_project, includePeaks);
        }
    }

    /// <summary>
    /// Moves an empty timeline's markers, loop and automation to a new graph
    /// rate. Projects with clips are left untouched: their sample positions only
    /// stay musical if the graph keeps the project rate.
    /// </summary>
    public bool RescaleForSampleRate(int oldRate, int newRate)
    {
        lock (_gate)
        {
            if (!TimelineProjectScaling.TryRescale(_project, oldRate, newRate))
            {
                return false;
            }

            double scale = (double)newRate / oldRate;
            _playheadSample = Math.Max(
                0,
                (long)Math.Round(_playheadSample * scale, MidpointRounding.AwayFromZero));
            ClearHistory();
            PublishRenderState();
            return true;
        }
    }

    public bool SetTempo(double tempo, bool remember = true)
    {
        lock (_gate)
        {
            if (!double.IsFinite(tempo))
            {
                return false;
            }

            double next = Math.Clamp(tempo, 20.0, 300.0);
            if (Math.Abs(_project.Tempo - next) < 0.001)
            {
                return true;
            }

            if (remember)
            {
                Remember();
            }

            _project.Tempo = next;
            return true;
        }
    }

    public bool SetTimeSignature(int numerator, int denominator)
    {
        lock (_gate)
        {
            int nextNumerator = Math.Clamp(numerator, 1, 16);
            int nextDenominator = denominator is 1 or 2 or 4 or 8 or 16 ? denominator : 4;
            if (_project.TimeSignatureNumerator == nextNumerator &&
                _project.TimeSignatureDenominator == nextDenominator)
            {
                return true;
            }

            Remember();
            _project.TimeSignatureNumerator = nextNumerator;
            _project.TimeSignatureDenominator = nextDenominator;
            return true;
        }
    }

    public TimelineMarker AddMarker(long startSample, long? endSample, string? name)
    {
        lock (_gate)
        {
            Remember();
            long start = Math.Max(0, startSample);
            long end = endSample.HasValue && endSample.Value > start ? endSample.Value : -1;
            var marker = new TimelineMarker
            {
                Name = string.IsNullOrWhiteSpace(name)
                    ? (end > start ? $"Region {_project.Markers.Count + 1}" : $"Marker {_project.Markers.Count + 1}")
                    : name.Trim(),
                StartSample = start,
                EndSample = end,
            };
            _project.Markers.Add(marker);
            return marker;
        }
    }

    public bool UpdateMarker(string id, long? startSample, long? endSample, string? name)
    {
        lock (_gate)
        {
            var marker = _project.Markers.FirstOrDefault(item =>
                string.Equals(item.Id, id, StringComparison.Ordinal));
            if (marker == null)
            {
                return false;
            }

            Remember();
            if (startSample.HasValue)
            {
                marker.StartSample = Math.Max(0, startSample.Value);
            }

            if (endSample.HasValue)
            {
                marker.EndSample = endSample.Value > marker.StartSample ? endSample.Value : -1;
            }
            else if (marker.EndSample > 0 && marker.EndSample <= marker.StartSample)
            {
                marker.EndSample = -1;
            }

            if (!string.IsNullOrWhiteSpace(name))
            {
                marker.Name = name.Trim();
            }

            return true;
        }
    }

    public bool RemoveMarker(string id)
    {
        lock (_gate)
        {
            if (!_project.Markers.Any(item => string.Equals(item.Id, id, StringComparison.Ordinal)))
            {
                return false;
            }

            Remember();
            _project.Markers.RemoveAll(item =>
                string.Equals(item.Id, id, StringComparison.Ordinal));
            return true;
        }
    }

    public bool SnapshotClips(IReadOnlyList<(string TrackId, string ClipId)> items)
    {
        lock (_gate)
        {
            var clips = new List<TimelineClip>();
            foreach (var item in items)
            {
                if (!_tracks.TryGetValue(item.TrackId, out var playback))
                {
                    continue;
                }

                var source = playback.Track.Clips.FirstOrDefault(clip =>
                    string.Equals(clip.Id, item.ClipId, StringComparison.Ordinal));
                if (source != null)
                {
                    clips.Add(source);
                }
            }

            if (clips.Count == 0)
            {
                return false;
            }

            long anchor = clips.Min(clip => clip.StartSample);
            _clipboard = clips.Select(source => new TimelineClip
            {
                Name = source.Name,
                SourcePath = source.SourcePath,
                StartSample = source.StartSample - anchor,
                LengthSamples = source.LengthSamples,
                SourceOffsetSamples = source.SourceOffsetSamples,
                Gain = source.Gain,
                PitchSemitones = source.PitchSemitones,
                FadeInSamples = source.FadeInSamples,
                FadeOutSamples = source.FadeOutSamples,
                Loop = source.Loop,
                IsMidi = source.IsMidi,
                StreamedAudio = source.StreamedAudio,
                MidiNotes = CloneMidiNotes(source.MidiNotes),
                MidiControllers = CloneMidiControllers(
                    source.MidiControllers ?? new List<TimelineMidiControllerEvent>()),
                MidiPitchBends = CloneMidiPitchBends(
                    source.MidiPitchBends ?? new List<TimelineMidiPitchBendEvent>()),
                Peaks = source.Peaks,
                Audio = source.Audio,
            }).ToList();

            return true;
        }
    }

    public bool PasteClipboard(IReadOnlyList<(string TrackId, long StartSample)> placements)
    {
        lock (_gate)
        {
            if (_clipboard.Count == 0 || placements.Count == 0)
            {
                return false;
            }

            var pending = new List<(TimelineTrack Track, TimelineClip Clip)>();
            int count = Math.Min(_clipboard.Count, placements.Count);
            for (int index = 0; index < count; index++)
            {
                if (!_tracks.TryGetValue(placements[index].TrackId, out var playback))
                {
                    continue;
                }

                var source = _clipboard[index];
                pending.Add((playback.Track, new TimelineClip
                {
                    Name = source.Name,
                    SourcePath = source.SourcePath,
                    StartSample = Math.Max(0, placements[index].StartSample),
                    LengthSamples = source.LengthSamples,
                    SourceOffsetSamples = source.SourceOffsetSamples,
                    Gain = source.Gain,
                    PitchSemitones = source.PitchSemitones,
                    FadeInSamples = source.FadeInSamples,
                    FadeOutSamples = source.FadeOutSamples,
                    Loop = source.Loop,
                    IsMidi = source.IsMidi,
                    StreamedAudio = source.StreamedAudio,
                    MidiNotes = CloneMidiNotes(source.MidiNotes),
                    MidiControllers = CloneMidiControllers(
                        source.MidiControllers ?? new List<TimelineMidiControllerEvent>()),
                    MidiPitchBends = CloneMidiPitchBends(
                        source.MidiPitchBends ?? new List<TimelineMidiPitchBendEvent>()),
                    Peaks = source.Peaks,
                    Audio = source.Audio,
                }));
            }

            if (pending.Count == 0)
            {
                return false;
            }

            Remember();
            foreach (var item in pending)
            {
                item.Track.Clips.Add(item.Clip);
            }

            foreach (var track in pending.Select(item => item.Track).Distinct())
            {
                if (_tracks.TryGetValue(track.Id, out var playback))
                {
                    playback.RefreshClips();
                    playback.RefreshAutomation();
                }
            }

            return true;
        }
    }
    public bool CopyClips(IReadOnlyList<(string TrackId, string ClipId, long StartSample)> copies)
    {
        lock (_gate)
        {
            var pending = new List<(TimelineTrack Track, TimelineClip Clip)>();
            foreach (var copy in copies)
            {
                if (!_tracks.TryGetValue(copy.TrackId, out var playback))
                {
                    continue;
                }

                var source = playback.Track.Clips.FirstOrDefault(item =>
                    string.Equals(item.Id, copy.ClipId, StringComparison.Ordinal));
                if (source == null)
                {
                    continue;
                }

                pending.Add((playback.Track, new TimelineClip
                {
                    Name = source.Name,
                    SourcePath = source.SourcePath,
                    StartSample = Math.Max(0, copy.StartSample),
                    LengthSamples = source.LengthSamples,
                    SourceOffsetSamples = source.SourceOffsetSamples,
                    Gain = source.Gain,
                    PitchSemitones = source.PitchSemitones,
                    FadeInSamples = source.FadeInSamples,
                    FadeOutSamples = source.FadeOutSamples,
                    Loop = source.Loop,
                    IsMidi = source.IsMidi,
                    StreamedAudio = source.StreamedAudio,
                    MidiNotes = CloneMidiNotes(source.MidiNotes),
                    MidiControllers = CloneMidiControllers(
                        source.MidiControllers ?? new List<TimelineMidiControllerEvent>()),
                    MidiPitchBends = CloneMidiPitchBends(
                        source.MidiPitchBends ?? new List<TimelineMidiPitchBendEvent>()),
                    Peaks = source.Peaks,
                    Audio = source.Audio,
                }));
            }

            if (pending.Count == 0)
            {
                return false;
            }

            Remember();
            foreach (var item in pending)
            {
                item.Track.Clips.Add(item.Clip);
            }

            foreach (var track in pending.Select(item => item.Track).Distinct())
            {
                _tracks[track.Id].RefreshClips();
                _tracks[track.Id].RefreshAutomation();
            }

            return true;
        }
    }

    public void Play()
    {
        lock (_gate)
        {
            _playing = true;
            PrefetchAt(_playheadSample);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _playing = false;
            Interlocked.Increment(ref _resetGeneration);
        }
    }

    public void Seek(long sample)
    {
        lock (_gate)
        {
            _seekGeneration++;
            _playheadSample = Math.Max(0, sample);
            if (_project.LoopEndSample > _project.LoopStartSample &&
                _playheadSample >= _project.LoopEndSample)
            {
                _playheadSample = _project.LoopStartSample;
            }

            // The render thread owns clip playback state; ask it to reset
            // instead of mutating that state from this thread.
            Interlocked.Increment(ref _resetGeneration);
            PrefetchAt(_playheadSample);
        }
    }

    private void PrefetchAt(long sample)
    {
        long windowEnd = sample + AudioEngineConfig.SampleRate * 2L;
        PrefetchWindow(sample, windowEnd);
        if (_project.LoopEndSample > _project.LoopStartSample &&
            windowEnd > _project.LoopEndSample)
        {
            long overflow = Math.Min(
                windowEnd - _project.LoopEndSample,
                _project.LoopEndSample - _project.LoopStartSample);
            PrefetchWindow(_project.LoopStartSample, _project.LoopStartSample + overflow);
        }
    }

    private void PrefetchWindow(long start, long end)
    {
        foreach (var track in _project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (clip.StreamedAudio is not { } streamed)
                {
                    continue;
                }

                long clipStart = clip.StartSample;
                long clipEnd = clipStart + clip.LengthSamples;
                if (clipEnd <= start || clipStart >= end)
                {
                    continue;
                }

                long position = Math.Max(start, clipStart);
                long source = clip.SourceOffsetSamples + (position - clipStart);
                if (clip.Loop && source >= streamed.FrameCount)
                {
                    long loopStart = Math.Clamp(
                        clip.SourceOffsetSamples, 0, Math.Max(0, streamed.FrameCount - 1));
                    long loopLength = Math.Max(1, streamed.FrameCount - loopStart);
                    source = loopStart + ((source - loopStart) % loopLength);
                }

                int block = (int)(Math.Clamp(
                    source, 0, Math.Max(0, streamed.FrameCount - 1)) /
                    StreamingAudioCache.BlockFrames);
                _streamStore.Prefetch(streamed.CachePath, block);
            }
        }
    }

    /// <summary>Lets the UI keep upcoming streamed blocks warm while playing.</summary>
    public void PrefetchAhead(long sample)
    {
        lock (_gate)
        {
            PrefetchAt(sample);
        }
    }

    public bool WaitForStreamingReady(long position, int timeoutMs)
    {
        var requests = new List<(string Path, int Block)>();
        lock (_gate)
        {
            foreach (var track in _project.Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    if (clip.StreamedAudio is not { } streamed)
                    {
                        continue;
                    }

                    if (position < clip.StartSample ||
                        position >= clip.StartSample + clip.LengthSamples)
                    {
                        continue;
                    }

                    long source = clip.SourceOffsetSamples +
                        (position - clip.StartSample);
                    if (clip.Loop && source >= streamed.FrameCount)
                    {
                        long loopStart = Math.Clamp(
                            clip.SourceOffsetSamples, 0, Math.Max(0, streamed.FrameCount - 1));
                        long loopLength = Math.Max(1, streamed.FrameCount - loopStart);
                        source = loopStart + ((source - loopStart) % loopLength);
                    }

                    int block = (int)(Math.Clamp(
                        source, 0, Math.Max(0, streamed.FrameCount - 1)) /
                        StreamingAudioCache.BlockFrames);
                    requests.Add((streamed.CachePath, block));
                }
            }
        }

        long started = Environment.TickCount64;
        bool ready = true;
        foreach (var (path, block) in requests)
        {
            int remaining = Math.Max(0, timeoutMs - (int)(Environment.TickCount64 - started));
            if (!_streamStore.WaitForBlock(path, block, remaining))
            {
                ready = false;
            }
        }

        return ready;
    }

    public void SetLoop(long? startSample, long? endSample)
    {
        lock (_gate)
        {
            long start = startSample ?? -1;
            long end = endSample ?? -1;
            bool valid = start >= 0 && end > start;
            _project.LoopStartSample = valid ? start : -1;
            _project.LoopEndSample = valid ? end : -1;
            PublishRenderState();
        }
    }

    /// <summary>Called by the graph renderer once per block, before sources are read.</summary>
    public void RenderBlock(int frames)
    {
        if (frames <= 0)
        {
            return;
        }

        int seekGeneration = Volatile.Read(ref _seekGeneration);
        long resetGeneration = Volatile.Read(ref _resetGeneration);

        TrackPlayback[] tracks;
        long position;
        bool playing;
        long loopStart;
        long loopEnd;
        var state = _renderState;
        tracks = state.Tracks;
        position = Volatile.Read(ref _playheadSample);
        playing = _playing;
        loopStart = state.LoopStart;
        loopEnd = state.LoopEnd;

        if (resetGeneration != _renderResetGeneration)
        {
            _renderResetGeneration = resetGeneration;
            for (int i = 0; i < tracks.Length; i++)
            {
                tracks[i].ResetClipPlayback();
                tracks[i].MidiGateOpen = false;
            }
        }

        long next = playing ? AdvancePosition(position, frames, loopStart, loopEnd) : position;
        bool anySolo = false;
        for (int i = 0; i < tracks.Length; i++)
        {
            if (tracks[i].Track.Solo)
            {
                anySolo = true;
                break;
            }
        }

        // A loop jump can strand held notes, so release them before replaying.
        if (playing && loopEnd > loopStart && next < position)
        {
            MidiPanic?.Invoke();
        }

        foreach (var track in tracks)
        {
            if (!playing && track.RenderSilent)
            {
                track.Source?.PublishTimelineSilence(frames);
                if (track.Track.GeneratorNodeId is { } silentGeneratorId)
                {
                    ApplyGeneratorGate?.Invoke(silentGeneratorId, 0f);
                }

                continue;
            }

            if (playing)
            {
                track.RenderSilent = false;
            }

            EnsureBlock(track, frames);
            Array.Clear(track.Block);
            bool audible = !track.Track.Muted && (!anySolo || track.Track.Solo);
            float targetGain = playing && audible ? track.Track.Gain : 0f;
            bool midiGateOpen = playing && audible && targetGain > 0.0001f;
            if (!midiGateOpen && track.MidiGateOpen &&
                track.Track.GeneratorNodeId is { } silentNodeId)
            {
                MidiTrackPanic?.Invoke(silentNodeId);
            }

            track.MidiGateOpen = midiGateOpen;
            if (playing && (targetGain > 0.0001f || track.CurrentGain > 0.0001f))
            {
                long cursor = position;
                if (loopEnd > loopStart && cursor >= loopEnd)
                {
                    cursor = loopStart;
                }

                int offset = 0;
                while (offset < frames)
                {
                    int chunk = frames - offset;
                    if (loopEnd > loopStart)
                    {
                        long boundary = cursor < loopStart ? loopStart : loopEnd;
                        if (boundary > cursor)
                        {
                            chunk = Math.Min(chunk, (int)Math.Min(int.MaxValue, boundary - cursor));
                        }
                    }

                    FillTrack(track, cursor, chunk, offset, targetGain, OfflineStreamWait);
                    // The MIDI gate panics when the fader reaches zero. Keep
                    // scheduling gated too: the smoothed CurrentGain can stay
                    // above zero for a few blocks and would otherwise restart
                    // notes that no later block releases.
                    if (midiGateOpen && track.Track.GeneratorNodeId != null)
                    {
                        ScheduleMidi(track, cursor, chunk, offset);
                    }

                    cursor += chunk;
                    offset += chunk;
                    if (loopEnd > loopStart && cursor >= loopEnd)
                    {
                        cursor = loopStart;
                        if (track.Track.GeneratorNodeId is { } loopGeneratorId)
                        {
                            MidiTrackPanic?.Invoke(loopGeneratorId);
                        }
                    }
                }

            }

            track.Source?.PublishTimelineBlock(track.Block.AsSpan(0, frames * 2));
            if (track.Track.GeneratorNodeId is { } generatorNodeId)
            {
                bool generatorActive = playing && audible && targetGain > 0.0001f &&
                    TrackHasClipAt(track, position, frames, loopStart, loopEnd);
                ApplyGeneratorGate?.Invoke(generatorNodeId, generatorActive ? track.Track.Gain : 0f);
            }

            track.RenderSilent = !playing;
        }

        if (playing)
        {
            foreach (var track in tracks)
            {
                if (track.Track.Muted || (anySolo && !track.Track.Solo))
                {
                    continue;
                }

                foreach (var binding in track.Automation)
                {
                    var lane = binding.Lane;
                    if (lane.Points.Count == 0)
                    {
                        continue;
                    }

                    float value = EvaluateAutomation(lane.Points, position);
                    if (binding.ClipPitch is { } clip)
                    {
                        clip.PitchAutomationSemitones = Math.Clamp(value,
                            -MaxClipPitchSemitones, MaxClipPitchSemitones);
                        continue;
                    }

                    try
                    {
                        ApplyAutomation?.Invoke(lane.TargetNodeId, lane.ProcessorIndex,
                            lane.ParameterIndex, value);
                    }
                    catch
                    {
                    }
                }
            }
        }

        if (!playing)
        {
            return;
        }

        if (Volatile.Read(ref _seekGeneration) == seekGeneration)
        {
            Interlocked.Exchange(ref _playheadSample, next);
        }
    }

    private static List<TimelineAutomationPoint> NormalizeAutomationPoints(
        IEnumerable<TimelineAutomationPoint> points)
    {
        return points
            .Where(point => float.IsFinite(point.Value))
            .GroupBy(point => Math.Max(0, point.Sample))
            .OrderBy(group => group.Key)
            .Select(group =>
            {
                var point = group.Last();
                return new TimelineAutomationPoint
                {
                    Sample = Math.Max(0, point.Sample),
                    Value = point.Value,
                    Curve = point.Curve,
                };
            })
            .ToList();
    }

    private static float EvaluateAutomation(IReadOnlyList<TimelineAutomationPoint> points, long sample)
    {
        if (points.Count == 0)
        {
            return 0f;
        }

        if (sample <= points[0].Sample)
        {
            return points[0].Value;
        }

        for (int i = 1; i < points.Count; i++)
        {
            var next = points[i];
            if (sample > next.Sample)
            {
                continue;
            }

            var previous = points[i - 1];
            long span = Math.Max(1, next.Sample - previous.Sample);
            float t = Math.Clamp((sample - previous.Sample) / (float)span, 0f, 1f);
            if (previous.Curve == TimelineAutomationCurve.Step)
            {
                return previous.Value;
            }

            if (previous.Curve == TimelineAutomationCurve.Exponential)
            {
                t = t * t;
            }

            return previous.Value + (next.Value - previous.Value) * t;
        }

        return points[^1].Value;
    }

    private static long AdvancePosition(long position, int frames, long loopStart, long loopEnd)
    {
        long cursor = position;
        if (loopEnd > loopStart && cursor >= loopEnd)
        {
            cursor = loopStart;
        }

        int offset = 0;
        while (offset < frames)
        {
            int chunk = frames - offset;
            if (loopEnd > loopStart)
            {
                long boundary = cursor < loopStart ? loopStart : loopEnd;
                if (boundary > cursor)
                {
                    chunk = Math.Min(chunk, (int)Math.Min(int.MaxValue, boundary - cursor));
                }
            }

            cursor += chunk;
            offset += chunk;
            if (loopEnd > loopStart && cursor >= loopEnd)
            {
                cursor = loopStart;
            }
        }

        return cursor;
    }

    private static void EnsureBlock(TrackPlayback track, int frames)
    {
        int needed = frames * 2;
        if (track.Block.Length < needed)
        {
            track.Block = new float[Math.Max(needed, AudioEngineConfig.MaxBlockFrames * 2)];
        }
    }

    private void FillTrack(TrackPlayback playback, long position, int frames,
        int blockOffset, float targetGain, bool waitForStream = false)
    {
        var snapshot = playback.ClipSnapshot;
        for (int i = 0; i < snapshot.Clips.Length; i++)
        {
            MixClipInto(snapshot.Clips[i], snapshot.Playback[i], 1f,
                position, frames, playback.Block, blockOffset, waitForStream);
        }

        int start = blockOffset * 2;
        int end = Math.Min(playback.Block.Length, (blockOffset + frames) * 2);
        float gain = playback.CurrentGain;
        for (int i = start; i < end; i++)
        {
            gain += (targetGain - gain) * ParameterSmoothing.FastAlpha;
            playback.Block[i] *= gain;
        }

        playback.CurrentGain = targetGain == 0f && MathF.Abs(gain) < 1e-15f
            ? 0f
            : gain;
    }
    internal static float[] ComputePeaks(float[] audio)
    {
        const int count = 512;
        var peaks = new float[count];
        int frames = audio.Length / 2;
        if (frames <= 0)
        {
            return peaks;
        }

        for (int i = 0; i < count; i++)
        {
            int start = (int)((long)i * frames / count);
            int end = (int)((long)(i + 1) * frames / count);
            float peak = 0;
            for (int frame = start; frame < end; frame++)
            {
                peak = Math.Max(peak, Math.Max(Math.Abs(audio[frame * 2]), Math.Abs(audio[(frame * 2) + 1])));
            }

            peaks[i] = peak;
        }

        return peaks;
    }

    internal static float[] LoadClip(string path)
    {
        if (!TrustedPath.IsLocalFile(path))
        {
            throw new InvalidOperationException("The clip path must be a local file.");
        }

        using var reader = new AudioFileDecoder(path);
        ISampleProvider sampleProvider = reader;
        var converter = new FormatConverter(reader.WaveFormat.Channels, reader.WaveFormat.SampleRate);
        var converted = new List<float>();
        var source = new float[8192 * Math.Max(1, reader.WaveFormat.Channels)];
        int read;
        while ((read = sampleProvider.Read(source.AsSpan())) > 0)
        {
            if (converted.Count >= MaxClipSamples * 2)
            {
                throw new InvalidOperationException("The clip is longer than the 10 minute MVP limit.");
            }

            converter.Convert(source.AsSpan(0, read), converted);
        }

        if (converted.Count > MaxClipSamples * 2)
        {
            converted.RemoveRange(MaxClipSamples * 2, converted.Count - MaxClipSamples * 2);
        }

        return converted.ToArray();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _playing = false;
            _tracks.Clear();
        }

        _streamStore.Dispose();
    }

    private sealed class TimelineAudioBudgetException : InvalidOperationException
    {
        public TimelineAudioBudgetException()
            : base("The project needs more decoded audio memory than is safe to use right now. " +
                   "Close other applications or load a smaller project.")
        {
        }
    }

    private sealed class TrackPlayback
    {
        private ClipSnapshot _clipSnapshot = ClipSnapshot.Empty;
        private AutomationBinding[] _automation = Array.Empty<AutomationBinding>();
        private long _contentEnd;

        public TrackPlayback(TimelineTrack track)
        {
            Track = track;
            CurrentGain = track.Gain;
            RefreshClips();
            RefreshAutomation();
        }

        public TimelineTrack Track { get; }
        public SourceNode? Source { get; set; }
        public bool MidiGateOpen { get; set; }
        public bool RenderSilent { get; set; }
        public float[] Block { get; set; } =
            new float[AudioEngineConfig.MaxBlockFrames * 2];
        public float CurrentGain { get; set; } = 1f;
        public ClipSnapshot ClipSnapshot => _clipSnapshot;
        public TimelineClip[] Clips => _clipSnapshot.Clips;
        public long ContentEnd => Interlocked.Read(ref _contentEnd);
        public AutomationBinding[] Automation => _automation;

        public void RefreshClips()
        {
            var previous = _clipSnapshot;
            var existing = new Dictionary<string, ClipPlayback>(StringComparer.Ordinal);
            for (int i = 0; i < previous.Clips.Length && i < previous.Playback.Length; i++)
            {
                existing[previous.Clips[i].Id] = previous.Playback[i];
            }

            var clips = Track.Clips.ToArray();
            var playback = new ClipPlayback[clips.Length];
            var midiEvents = new TimelineMidiEvent[clips.Length][];
            long contentEnd = 0;
            for (int i = 0; i < clips.Length; i++)
            {
                playback[i] = existing.TryGetValue(clips[i].Id, out var state)
                    ? state
                    : new ClipPlayback();
                midiEvents[i] = BuildMidiEvents(clips[i]);
                long clipEnd = clips[i].StartSample + clips[i].LengthSamples;
                if (clipEnd > contentEnd)
                {
                    contentEnd = clipEnd;
                }
            }

            Interlocked.Exchange(ref _contentEnd, contentEnd);
            _clipSnapshot = new ClipSnapshot(clips, playback, midiEvents);
        }

        private static TimelineMidiEvent[] BuildMidiEvents(TimelineClip clip)
        {
            var controllers = clip.MidiControllers ?? new List<TimelineMidiControllerEvent>();
            var pitchBends = clip.MidiPitchBends ?? new List<TimelineMidiPitchBendEvent>();
            if (!clip.IsMidi ||
                (clip.MidiNotes.Count == 0 && controllers.Count == 0 && pitchBends.Count == 0))
            {
                return Array.Empty<TimelineMidiEvent>();
            }

            var events = new TimelineMidiEvent[
                (clip.MidiNotes.Count * 2) + controllers.Count + pitchBends.Count];
            int count = 0;
            foreach (var note in clip.MidiNotes)
            {
                if (note.LengthSamples <= 0)
                {
                    continue;
                }

                byte channel = (byte)Math.Clamp(note.Channel, 0, 15);
                byte noteNumber = (byte)Math.Clamp(note.Note, 0, 127);
                int start = (int)Math.Clamp(note.StartSample, 0, int.MaxValue);
                int end = (int)Math.Clamp(
                    note.StartSample + note.LengthSamples, 0, int.MaxValue);
                events[count++] = new TimelineMidiEvent(
                    (byte)(0x90 | channel), noteNumber,
                    (byte)Math.Clamp(note.Velocity, 1, 127), start);
                events[count++] = new TimelineMidiEvent(
                    (byte)(0x80 | channel), noteNumber, 0, end);
            }

            foreach (var controller in controllers)
            {
                events[count++] = new TimelineMidiEvent(
                    (byte)(0xB0 | (byte)Math.Clamp(controller.Channel, 0, 15)),
                    (byte)Math.Clamp(controller.Controller, 0, 127),
                    (byte)Math.Clamp(controller.Value, 0, 127),
                    (int)Math.Clamp(controller.StartSample, 0, int.MaxValue));
            }

            foreach (var bend in pitchBends)
            {
                int value = Math.Clamp(bend.Value, 0, 16383);
                events[count++] = new TimelineMidiEvent(
                    (byte)(0xE0 | (byte)Math.Clamp(bend.Channel, 0, 15)),
                    (byte)(value & 0x7F),
                    (byte)((value >> 7) & 0x7F),
                    (int)Math.Clamp(bend.StartSample, 0, int.MaxValue));
            }

            if (count != events.Length)
            {
                Array.Resize(ref events, count);
            }

            Array.Sort(events, static (left, right) =>
            {
                int byOffset = left.SampleOffset.CompareTo(right.SampleOffset);
                if (byOffset != 0)
                {
                    return byOffset;
                }

                // At the same sample, release the old note before starting a
                // new one, then controllers, then pitch bend.
                return MidiSortRank(left.Status).CompareTo(MidiSortRank(right.Status));
            });
            return events;
        }

        private static int MidiSortRank(byte status) =>
            (status & 0xF0) switch
            {
                0x80 => 0,
                0x90 => 1,
                0xB0 => 2,
                0xE0 => 3,
                _ => 4,
            };

        public void ResetClipPlayback()
        {
            foreach (var state in _clipSnapshot.Playback)
            {
                state.Reset();
            }
        }

        public void RefreshAutomation()
        {
            var clips = new Dictionary<string, TimelineClip>(StringComparer.Ordinal);
            foreach (var clip in _clipSnapshot.Clips)
            {
                clips[clip.Id] = clip;
            }

            var automated = new HashSet<string>(StringComparer.Ordinal);
            var bindings = new AutomationBinding[Track.Automation.Count];
            for (int i = 0; i < Track.Automation.Count; i++)
            {
                var lane = Track.Automation[i];
                TimelineClip? clip = null;
                if (lane.TargetNodeId.StartsWith(ClipPitchAutomationPrefix, StringComparison.Ordinal))
                {
                    string clipId = lane.TargetNodeId[ClipPitchAutomationPrefix.Length..];
                    clips.TryGetValue(clipId, out clip);
                    if (clip != null)
                    {
                        automated.Add(clipId);
                    }
                }

                bindings[i] = new AutomationBinding(lane, clip);
            }

            foreach (var clip in _clipSnapshot.Clips)
            {
                if (!automated.Contains(clip.Id))
                {
                    clip.PitchAutomationSemitones = null;
                }
            }

            _automation = bindings;
        }
    }

    private sealed record AutomationBinding(TimelineAutomationLane Lane, TimelineClip? ClipPitch);

    private sealed record ClipSnapshot(
        TimelineClip[] Clips, ClipPlayback[] Playback, TimelineMidiEvent[][] MidiEvents)
    {
        public static readonly ClipSnapshot Empty =
            new(Array.Empty<TimelineClip>(), Array.Empty<ClipPlayback>(),
                Array.Empty<TimelineMidiEvent[]>());
    }

}
