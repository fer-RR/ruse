namespace Ruse.App.Audio;

public sealed partial class TimelineService
{
    public bool AddMidiClip(
        string trackId, long startSample, long lengthSamples, string? name,
        IReadOnlyList<TimelineMidiNote> notes,
        IReadOnlyList<TimelineMidiControllerEvent>? controllers,
        IReadOnlyList<TimelineMidiPitchBendEvent>? pitchBends,
        out string error)
    {
        error = "";
        if (lengthSamples <= 0)
        {
            error = "The MIDI clip needs a duration.";
            return false;
        }

        if (lengthSamples > MaxClipSamples)
        {
            error = "The MIDI clip is longer than the 10 minute limit.";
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
            var clip = new TimelineClip
            {
                Name = string.IsNullOrWhiteSpace(name) ? "MIDI" : name.Trim(),
                IsMidi = true,
                StartSample = Math.Max(0, startSample),
                LengthSamples = lengthSamples,
            };
            clip.MidiNotes.AddRange(SanitizeMidiNotes(notes, lengthSamples));
            clip.MidiControllers.AddRange(SanitizeMidiControllers(controllers, lengthSamples));
            clip.MidiPitchBends.AddRange(SanitizeMidiPitchBends(pitchBends, lengthSamples));
            playback.Track.Clips.Add(clip);
            playback.RefreshClips();
            playback.RefreshAutomation();
            return true;
        }
    }

    public bool AddMidiClip(
        string trackId, long startSample, long lengthSamples, string? name,
        IReadOnlyList<TimelineMidiNote> notes, out string error) =>
        AddMidiClip(trackId, startSample, lengthSamples, name, notes, null, null, out error);

    public bool SetMidiNotes(
        string trackId, string clipId, IReadOnlyList<TimelineMidiNote> notes, out string error)
    {
        error = "";
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                error = "Timeline track not found.";
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null || !clip.IsMidi)
            {
                error = "MIDI clip not found.";
                return false;
            }

            Remember();
            clip.MidiNotes = SanitizeMidiNotes(notes, clip.LengthSamples);
            playback.RefreshClips();
            return true;
        }
    }

    public bool SetMidiEvents(
        string trackId, string clipId,
        IReadOnlyList<TimelineMidiNote> notes,
        IReadOnlyList<TimelineMidiControllerEvent>? controllers,
        IReadOnlyList<TimelineMidiPitchBendEvent>? pitchBends,
        out string error)
    {
        error = "";
        lock (_gate)
        {
            if (!_tracks.TryGetValue(trackId, out var playback))
            {
                error = "Timeline track not found.";
                return false;
            }

            var clip = playback.Track.Clips.FirstOrDefault(item =>
                string.Equals(item.Id, clipId, StringComparison.Ordinal));
            if (clip == null || !clip.IsMidi)
            {
                error = "MIDI clip not found.";
                return false;
            }

            Remember();
            clip.MidiNotes = SanitizeMidiNotes(notes, clip.LengthSamples);
            clip.MidiControllers = SanitizeMidiControllers(controllers, clip.LengthSamples);
            clip.MidiPitchBends = SanitizeMidiPitchBends(pitchBends, clip.LengthSamples);
            playback.RefreshClips();
            return true;
        }
    }

    private static List<TimelineMidiNote> SanitizeMidiNotes(
        IReadOnlyList<TimelineMidiNote> notes, long clipLength)
    {
        if (notes.Count == 0 || clipLength <= 0)
        {
            return new List<TimelineMidiNote>();
        }

        return notes
            .Where(note => note is not null &&
                           note.StartSample >= 0 && note.StartSample < clipLength &&
                           note.LengthSamples > 0)
            .Take(MaxMidiNotesPerClip)
            .Select(note => new TimelineMidiNote
            {
                StartSample = note.StartSample,
                LengthSamples = Math.Min(note.LengthSamples, clipLength - note.StartSample),
                Channel = Math.Clamp(note.Channel, 0, 15),
                Note = Math.Clamp(note.Note, 0, 127),
                Velocity = Math.Clamp(note.Velocity, 1, 127),
            })
            .Where(note => note.LengthSamples > 0)
            .OrderBy(note => note.StartSample)
            .ToList();
    }

    private static List<TimelineMidiControllerEvent> SanitizeMidiControllers(
        IReadOnlyList<TimelineMidiControllerEvent>? events, long clipLength)
    {
        if (events == null || events.Count == 0 || clipLength <= 0)
        {
            return new List<TimelineMidiControllerEvent>();
        }

        return events
            .Where(item => item is not null &&
                           item.StartSample >= 0 && item.StartSample < clipLength)
            .Take(MaxMidiNotesPerClip)
            .Select(item => new TimelineMidiControllerEvent
            {
                StartSample = item.StartSample,
                Channel = Math.Clamp(item.Channel, 0, 15),
                Controller = Math.Clamp(item.Controller, 0, 127),
                Value = Math.Clamp(item.Value, 0, 127),
            })
            .OrderBy(item => item.StartSample)
            .ToList();
    }

    private static List<TimelineMidiPitchBendEvent> SanitizeMidiPitchBends(
        IReadOnlyList<TimelineMidiPitchBendEvent>? events, long clipLength)
    {
        if (events == null || events.Count == 0 || clipLength <= 0)
        {
            return new List<TimelineMidiPitchBendEvent>();
        }

        return events
            .Where(item => item is not null &&
                           item.StartSample >= 0 && item.StartSample < clipLength)
            .Take(MaxMidiNotesPerClip)
            .Select(item => new TimelineMidiPitchBendEvent
            {
                StartSample = item.StartSample,
                Channel = Math.Clamp(item.Channel, 0, 15),
                Value = Math.Clamp(item.Value, 0, 16383),
            })
            .OrderBy(item => item.StartSample)
            .ToList();
    }

    private static List<TimelineMidiNote> CloneMidiNotes(IReadOnlyList<TimelineMidiNote> notes) =>
        notes.Select(note => new TimelineMidiNote
        {
            StartSample = note.StartSample,
            LengthSamples = note.LengthSamples,
            Channel = note.Channel,
            Note = note.Note,
            Velocity = note.Velocity,
        }).ToList();

    private static List<TimelineMidiControllerEvent> CloneMidiControllers(
        IReadOnlyList<TimelineMidiControllerEvent> events) =>
        events.Select(item => new TimelineMidiControllerEvent
        {
            StartSample = item.StartSample,
            Channel = item.Channel,
            Controller = item.Controller,
            Value = item.Value,
        }).ToList();

    private static List<TimelineMidiPitchBendEvent> CloneMidiPitchBends(
        IReadOnlyList<TimelineMidiPitchBendEvent> events) =>
        events.Select(item => new TimelineMidiPitchBendEvent
        {
            StartSample = item.StartSample,
            Channel = item.Channel,
            Value = item.Value,
        }).ToList();

    private static List<TimelineMidiControllerEvent> TrimMidiControllers(
        IReadOnlyList<TimelineMidiControllerEvent> events, long startDelta, long clipLength)
    {
        var result = new List<TimelineMidiControllerEvent>(events.Count);
        foreach (var item in events)
        {
            long start = item.StartSample - startDelta;
            if (start < 0 || start >= clipLength)
            {
                continue;
            }

            result.Add(new TimelineMidiControllerEvent
            {
                StartSample = start,
                Channel = Math.Clamp(item.Channel, 0, 15),
                Controller = Math.Clamp(item.Controller, 0, 127),
                Value = Math.Clamp(item.Value, 0, 127),
            });
        }

        return result.OrderBy(item => item.StartSample).ToList();
    }

    private static List<TimelineMidiPitchBendEvent> TrimMidiPitchBends(
        IReadOnlyList<TimelineMidiPitchBendEvent> events, long startDelta, long clipLength)
    {
        var result = new List<TimelineMidiPitchBendEvent>(events.Count);
        foreach (var item in events)
        {
            long start = item.StartSample - startDelta;
            if (start < 0 || start >= clipLength)
            {
                continue;
            }

            result.Add(new TimelineMidiPitchBendEvent
            {
                StartSample = start,
                Channel = Math.Clamp(item.Channel, 0, 15),
                Value = Math.Clamp(item.Value, 0, 16383),
            });
        }

        return result.OrderBy(item => item.StartSample).ToList();
    }

    private static TimelineMidiControllerEvent CloneController(
        TimelineMidiControllerEvent item, long startSample) => new()
    {
        StartSample = startSample,
        Channel = Math.Clamp(item.Channel, 0, 15),
        Controller = Math.Clamp(item.Controller, 0, 127),
        Value = Math.Clamp(item.Value, 0, 127),
    };

    private static TimelineMidiPitchBendEvent ClonePitchBend(
        TimelineMidiPitchBendEvent item, long startSample) => new()
    {
        StartSample = startSample,
        Channel = Math.Clamp(item.Channel, 0, 15),
        Value = Math.Clamp(item.Value, 0, 16383),
    };

    private void ScheduleMidi(
        TrackPlayback track, long position, int frames, int blockOffset)
    {
        if (SendTimelineMidi == null || track.Track.GeneratorNodeId is not { } nodeId)
        {
            return;
        }

        var snapshot = track.ClipSnapshot;
        var clips = snapshot.Clips;
        var midiEvents = snapshot.MidiEvents;
        long end = position + frames;
        int count = 0;
        for (int clipIndex = 0; clipIndex < clips.Length; clipIndex++)
        {
            var events = midiEvents[clipIndex];
            if (events.Length == 0)
            {
                continue;
            }

            var clip = clips[clipIndex];
            long clipStart = clip.StartSample;
            long rangeEnd = end - clipStart;
            if (rangeEnd <= 0 || position - clipStart >= clip.LengthSamples)
            {
                continue;
            }

            int index = MidiEventLowerBound(events, (int)Math.Max(0, position - clipStart));
            for (; index < events.Length; index++)
            {
                var message = events[index];
                long absolute = clipStart + message.SampleOffset;
                if (absolute >= end || count >= _midiScratch.Length)
                {
                    break;
                }

                if (absolute < position)
                {
                    continue;
                }

                _midiScratch[count++] = new TimelineMidiEvent(
                    message.Status, message.Data1, message.Data2,
                    (int)(absolute - position) + blockOffset);
            }
        }

        if (count == 0)
        {
            return;
        }

        for (int i = 1; i < count; i++)
        {
            var item = _midiScratch[i];
            int j = i - 1;
            while (j >= 0 && _midiScratch[j].SampleOffset > item.SampleOffset)
            {
                _midiScratch[j + 1] = _midiScratch[j];
                j--;
            }

            _midiScratch[j + 1] = item;
        }

        SendTimelineMidi(nodeId, _midiScratch, count);
    }

    private static int MidiEventLowerBound(TimelineMidiEvent[] events, int offset)
    {
        int low = 0;
        int high = events.Length;
        while (low < high)
        {
            int middle = (low + high) >> 1;
            if (events[middle].SampleOffset < offset)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>
    /// True when a generator track has any clip in this block, including the
    /// wrapped part when the loop ends inside the block.
    /// </summary>
    private static bool TrackHasClipAt(
        TrackPlayback track, long position, int frames, long loopStart, long loopEnd)
    {
        long end = position + frames;
        if (TrackHasClipInRange(track, position, end))
        {
            return true;
        }

        if (loopEnd > loopStart && end > loopEnd)
        {
            long overflow = end - loopEnd;
            return TrackHasClipInRange(
                track, loopStart, loopStart + Math.Min(overflow, loopEnd - loopStart));
        }

        return false;
    }

    private static bool TrackHasClipInRange(TrackPlayback track, long start, long end)
    {
        if (end <= start)
        {
            return false;
        }

        var clips = track.Clips;
        for (int i = 0; i < clips.Length; i++)
        {
            var clip = clips[i];
            if (clip.StartSample < end && clip.StartSample + clip.LengthSamples > start)
            {
                return true;
            }
        }

        return false;
    }

}
