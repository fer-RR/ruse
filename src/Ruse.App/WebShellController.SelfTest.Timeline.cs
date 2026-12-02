using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using NAudio.Midi;
using NAudio.Wave;
using Ruse.App.Audio;


namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void RunTimelineSelfTests(SelfTestContext run)
    {
        string timelineWave = Path.Combine(Path.GetTempPath(), "ruse-timeline-selftest.wav");
        var timeline = new TimelineService();
        try
        {
            using (var writer = new WaveFileWriter(timelineWave, new WaveFormat(48000, 16, 2)))
            {
                var samples = new float[12000 * 2];
                for (int frame = 0; frame < 12000; frame++)
                {
                    float value = 0.25f * MathF.Sin(2f * MathF.PI * 440f * frame / 48000f);
                    samples[frame * 2] = value;
                    samples[frame * 2 + 1] = value;
                }
    
                writer.WriteSamples(samples, 0, samples.Length);
            }
    
            var timelineTrack = timeline.AddTrack("Self test");
            run.Check("timeline add track", timeline.Project.Tracks.Count == 1);
            run.Check("timeline rename track",
                timeline.RenameTrack(timelineTrack.Id, "Renamed track", out _) &&
                timeline.Project.Tracks[0].Name == "Renamed track");
            timeline.Undo();
            run.Check("timeline rename undo", timeline.Project.Tracks[0].Name == "Self test");
            timeline.Redo();
            run.Check("timeline add clip", timeline.AddClip(timelineTrack.Id, timelineWave, out _));
            var timelineClip = timeline.Project.Tracks[0].Clips[0];
            var timelineSource = new SourceNode("Timeline self test", SourceKind.Timeline);
            var timelineSubscription = timelineSource.Subscribe();
            timeline.AttachSource(timelineTrack.Id, timelineSource);
            timelineSource.Start();
            timeline.Play();
            timeline.RenderBlock(480);
            var timelineBlock = new float[480 * 2];
            int timelineRead = timelineSubscription.Read(timelineBlock);
            run.Check("timeline clip renders", timelineRead > 0 &&
                timelineBlock.Any(sample => Math.Abs(sample) > 0.001f));
            timeline.Stop();
            timelineSubscription.Dispose();
            timelineSource.Dispose();
            run.Check("timeline clip length", timelineClip.LengthSamples == 12000);
            run.Check("timeline clip fades", timeline.UpdateClip(timelineTrack.Id, timelineClip.Id,
                null, 6000, null, null, 1000, 1200));
            timelineClip = timeline.Project.Tracks[0].Clips[0];
            run.Check("timeline fade limits",
                timelineClip.FadeInSamples == 1000 && timelineClip.FadeOutSamples == 1200 &&
                timelineClip.LengthSamples == 6000);
            run.Check("timeline content end", timeline.ContentEndSample == 6000);
    
            {
                var moveTimeline = new TimelineService();
                var moveA = moveTimeline.AddTrack("Move source");
                var moveB = moveTimeline.AddTrack("Move target");
                bool added = moveTimeline.AddClip(moveA.Id, timelineWave, out _);
                var movedClip = moveTimeline.Project.Tracks[0].Clips[0];
                bool crossed = moveTimeline.MoveClipToTrack(
                    moveA.Id, moveB.Id, movedClip.Id, 0);
                var sourceA = new SourceNode("Move A", SourceKind.Timeline);
                var sourceB = new SourceNode("Move B", SourceKind.Timeline);
                using var subA = sourceA.Subscribe();
                using var subB = sourceB.Subscribe();
                moveTimeline.AttachSource(moveA.Id, sourceA);
                moveTimeline.AttachSource(moveB.Id, sourceB);
                sourceA.Start();
                sourceB.Start();
                moveTimeline.Play();
                moveTimeline.RenderBlock(480);
                var blockA = new float[480 * 2];
                var blockB = new float[480 * 2];
                subA.Read(blockA);
                int readB = subB.Read(blockB);
                run.Check("timeline cross-track move playback",
                    added && crossed && readB > 0 &&
                    blockB.Any(sample => Math.Abs(sample) > 0.001f) &&
                    !blockA.Any(sample => Math.Abs(sample) > 0.001f));
                moveTimeline.Dispose();
                sourceA.Dispose();
                sourceB.Dispose();
            }

            {
                var isolatedTimeline = new TimelineService();
                var isolatedTrack = isolatedTimeline.AddTrack("Offline isolation");
                bool isolatedAdd = isolatedTimeline.AddClip(isolatedTrack.Id, timelineWave, out _);
                var isolatedClip = isolatedTimeline.Project.Tracks[0].Clips[0];
                var offlineSnapshot = isolatedTimeline.SnapshotProject(includePeaks: false);
                isolatedTimeline.MoveClip(isolatedTrack.Id, isolatedClip.Id, 4800);
                isolatedTimeline.SetTrackGain(isolatedTrack.Id, 0.25f);
                var offlineTimeline = new TimelineService();
                offlineTimeline.LoadProject(offlineSnapshot);
                run.Check("timeline offline snapshot isolation", isolatedAdd &&
                    offlineTimeline.Project.Tracks[0].Clips[0].StartSample == 0 &&
                    Math.Abs(offlineTimeline.Project.Tracks[0].Gain - 1f) < 0.001f);
                offlineTimeline.Dispose();
                isolatedTimeline.Dispose();
            }

            {
                var sharedProject = new TimelineProject();
                for (int trackIndex = 0; trackIndex < 2; trackIndex++)
                {
                    var track = new TimelineTrack
                    {
                        Id = $"shared-{trackIndex}",
                        Name = $"Shared {trackIndex}",
                    };
                    track.Clips.Add(new TimelineClip
                    {
                        Id = $"shared-clip-{trackIndex}",
                        Name = "Shared clip",
                        SourcePath = timelineWave,
                        StartSample = 0,
                        LengthSamples = 12000,
                    });
                    sharedProject.Tracks.Add(track);
                }

                var sharedTimeline = new TimelineService();
                sharedTimeline.LoadProject(sharedProject);
                var sharedClips = sharedTimeline.Project.Tracks
                    .Select(item => item.Clips[0]).ToArray();
                bool sharedAudio = ReferenceEquals(sharedClips[0].Audio, sharedClips[1].Audio);
                bool sharedPeaks = ReferenceEquals(sharedClips[0].Peaks, sharedClips[1].Peaks);
                sharedTimeline.Dispose();
                run.Check("timeline load shares clip audio", sharedAudio && sharedPeaks);
            }

            {
                var largeHistoryProject = new TimelineProject();
                var largeHistoryTrack = new TimelineTrack
                {
                    Id = "large-history",
                    Name = "Large history",
                };
                largeHistoryTrack.Clips.Add(new TimelineClip
                {
                    Id = "large-history-clip",
                    Name = "Large history clip",
                    StartSample = 0,
                    LengthSamples = 48000,
                    // 18 MB of live peak data: larger than the history cap
                    // below, but it is already in RAM and must not evict undo.
                    Peaks = new float[4_500_000],
                });
                largeHistoryProject.Tracks.Add(largeHistoryTrack);
                var largeHistoryTimeline = new TimelineService();
                largeHistoryTimeline.LoadProject(largeHistoryProject);
                largeHistoryTimeline.SetHistoryLimits(4, 16L * 1024 * 1024);
                largeHistoryTimeline.SetTrackGain(largeHistoryTrack.Id, 0.5f);
                bool liveHistoryKept = largeHistoryTimeline.CanUndo;
                bool undoRestoresGain = largeHistoryTimeline.Undo() &&
                    Math.Abs(largeHistoryTimeline.Project.Tracks[0].Gain - 1f) < 0.001f;
                largeHistoryTimeline.Dispose();
                run.Check("timeline history ignores live audio",
                    liveHistoryKept && undoRestoresGain);
            }

            {
                var inlineProject = new TimelineProject();
                var inlineTrack = new TimelineTrack
                {
                    Id = "inline-audio",
                    Name = "Inline audio",
                };
                var inlineAudio = new float[24000 * 2];
                inlineTrack.Clips.Add(new TimelineClip
                {
                    Id = "inline-audio-clip",
                    Name = "Inline audio clip",
                    StartSample = 0,
                    LengthSamples = 24000,
                    Audio = inlineAudio,
                });
                inlineProject.Tracks.Add(inlineTrack);
                var inlineTimeline = new TimelineService();
                inlineTimeline.LoadProject(inlineProject, loadPeaks: false);
                bool reusedInline = ReferenceEquals(
                    inlineTimeline.Project.Tracks[0].Clips[0].Audio, inlineAudio);

                var budgetTimeline = new TimelineService { DecodedAudioBudgetBytes = 1 };
                var budgetProject = new TimelineProject();
                var budgetTrack = new TimelineTrack
                {
                    Id = "budget-audio",
                    Name = "Budget audio",
                };
                budgetTrack.Clips.Add(new TimelineClip
                {
                    Id = "budget-audio-clip",
                    Name = "Budget audio clip",
                    SourcePath = timelineWave,
                    StartSample = 0,
                    LengthSamples = 12000,
                });
                budgetProject.Tracks.Add(budgetTrack);
                bool budgetBlocked = false;
                try
                {
                    budgetTimeline.LoadProject(budgetProject);
                }
                catch (InvalidOperationException ex) when (
                    ex.Message.Contains("decoded audio memory", StringComparison.Ordinal))
                {
                    budgetBlocked = true;
                }

                inlineTimeline.Dispose();
                budgetTimeline.Dispose();
                run.Check("timeline load reuses in-memory audio and enforces the memory budget",
                    reusedInline && budgetBlocked);
            }

            {
                var gainHistoryTimeline = new TimelineService();
                var gainHistoryTrack = gainHistoryTimeline.AddTrack("Gain history");
                bool quietGain = gainHistoryTimeline.UpdateTrack(
                    gainHistoryTrack.Id, 0.5f, false, false, remember: false);
                bool noHistory = !gainHistoryTimeline.CanUndo;
                bool loudGain = gainHistoryTimeline.UpdateTrack(
                    gainHistoryTrack.Id, 0.7f, false, false, remember: true);
                bool hasHistory = gainHistoryTimeline.CanUndo;
                bool undone = gainHistoryTimeline.Undo();
                bool gainRestored = Math.Abs(
                    gainHistoryTimeline.Project.Tracks[0].Gain - 0.5f) < 0.001f;
                gainHistoryTimeline.Dispose();
                run.Check("timeline gain history coalescing",
                    quietGain && noHistory && loudGain && hasHistory && undone && gainRestored);
            }

            {
                int previousThreshold = TimelineService.StreamingThresholdFrames;
                var streamTimeline = new TimelineService();
                var streamSource = new SourceNode("Stream test", SourceKind.Timeline);
                var streamSubscription = streamSource.Subscribe();
                string? cachePath = null;
                try
                {
                    TimelineService.StreamingThresholdFrames = 100;
                    var streamTrack = streamTimeline.AddTrack("Stream test");
                    bool streamAdded = streamTimeline.AddClip(streamTrack.Id, timelineWave, out _);
                    var streamClip = streamTimeline.Project.Tracks[0].Clips[0];
                    cachePath = streamClip.StreamedAudio?.CachePath;
                    bool streamed = streamClip.Audio == null &&
                        streamClip.StreamedAudio != null &&
                        streamClip.Peaks.Length > 0;
                    bool ready = streamTimeline.WaitForStreamingReady(0, 2000);
                    streamTimeline.AttachSource(streamTrack.Id, streamSource);
                    streamSource.Start();
                    streamTimeline.Play();
                    streamTimeline.RenderBlock(480);
                    var streamBlock = new float[480 * 2];
                    int streamRead = streamSubscription.Read(streamBlock);
                    bool audible = streamRead > 0 &&
                        streamBlock.Any(sample => Math.Abs(sample) > 0.001f);
                    string streamBounce = Path.Combine(
                        Path.GetTempPath(), "ruse-stream-selftest-bounce.wav");
                    bool bounced = streamTimeline.BounceToWave(streamBounce, out _) &&
                        File.Exists(streamBounce) &&
                        new FileInfo(streamBounce).Length > 44;
                    try { File.Delete(streamBounce); } catch { }
                    streamTimeline.Stop();
                    run.Check("timeline streams long audio",
                        streamAdded && streamed && ready && audible && bounced);
                }
                finally
                {
                    TimelineService.StreamingThresholdFrames = previousThreshold;
                    streamSubscription.Dispose();
                    streamSource.Dispose();
                    streamTimeline.Dispose();
                    if (cachePath != null)
                    {
                        try { File.Delete(cachePath); } catch { }
                    }
                }
            }
    
            {
                var splitTimeline = new TimelineService();
                var splitTrack = splitTimeline.AddTrack("Split test");
                bool addSplit = splitTimeline.AddClip(splitTrack.Id, timelineWave, out _);
                var splitClip = splitTimeline.Project.Tracks[0].Clips[0];
                bool splitOk = splitTimeline.SplitClip(splitTrack.Id, splitClip.Id, 6000);
                var splitClips = splitTimeline.Project.Tracks[0].Clips;
                bool duplicateOk = splitTimeline.DuplicateClip(splitTrack.Id, splitClips[0].Id);
                run.Check("timeline split and duplicate", addSplit && splitOk && duplicateOk &&
                    splitClips.Count == 3 && splitClips[0].LengthSamples == 6000 &&
                    splitClips[1].SourceOffsetSamples == 6000 && splitClips[1].LengthSamples == 6000);
                bool crossfadeOk = splitTimeline.CrossfadeClip(splitTrack.Id, splitClips[2].Id);
                run.Check("timeline crossfade", crossfadeOk && splitClips[2].FadeOutSamples == 6000 &&
                    splitClips[1].FadeInSamples == 6000);
    
                var loopTimeline = new TimelineService();
                var loopTrack = loopTimeline.AddTrack("Loop test");
                bool loopAdd = loopTimeline.AddClip(loopTrack.Id, timelineWave, out _);
                var loopClip = loopTimeline.Project.Tracks[0].Clips[0];
                bool loopSet = loopTimeline.SetClipLoop(loopTrack.Id, loopClip.Id, true);
                bool loopLength = loopTimeline.UpdateClip(loopTrack.Id, loopClip.Id, null, 24000, null, null, null, null);
                run.Check("timeline generator loop length", loopAdd && loopSet && loopLength &&
                    loopClip.Loop && loopClip.LengthSamples == 24000);
                loopTimeline.Dispose();
    
                var gateTimeline = new TimelineService();
                var gateTrack = gateTimeline.AddGeneratorTrack("generator-test", "Generator");
                bool gateAdded = gateTimeline.AddGeneratorClip(gateTrack.Id, 0, 4800, "Generator", out _);
                float gateGain = -1;
                gateTimeline.ApplyGeneratorGate = (_, gain) => gateGain = gain;
                gateTimeline.Play();
                gateTimeline.RenderBlock(480);
                run.Check("timeline generator gate", gateAdded && gateGain > 0f);
                gateTimeline.Dispose();
    
                EnsureTimeline();
                var gateResetModifier = new ModifierNode("Gate reset");
                gateResetModifier.Add(new GainProcessor());
                var gateResetEntry = RegisterModifier(gateResetModifier, 0, 0);
                var gateResetTrack = _timeline!.AddGeneratorTrack(gateResetEntry.Id, "Gate reset");
                gateResetModifier.TimelineGate = 0f;
                RemoveTimelineTrack(gateResetTrack.Id);
                bool gateRestored = Math.Abs(gateResetModifier.TimelineGate - 1f) < 1e-6f;
                RemoveEntryInternal(gateResetEntry.Id);
                run.Check("removing last generator track restores gate", gateRestored);
    
                var midiTimeline = new TimelineService();
                var midiTrack = midiTimeline.AddGeneratorTrack("midi-node", "Instrument");
                var midiNotes = new List<TimelineMidiNote>
                {
                    new() { StartSample = 0, LengthSamples = 8000, Channel = 0, Note = 60, Velocity = 100 },
                    new() { StartSample = 12000, LengthSamples = 6000, Channel = 2, Note = 64, Velocity = 90 },
                };
                var midiControllers = new List<TimelineMidiControllerEvent>
                {
                    new() { StartSample = 0, Channel = 0, Controller = 1, Value = 64 },
                    new() { StartSample = 500, Channel = 40, Controller = 200, Value = 300 },
                    new() { StartSample = 7000, Channel = 0, Controller = 11, Value = 100 },
                    new() { StartSample = -5, Channel = 0, Controller = 1, Value = 1 },
                };
                var midiBends = new List<TimelineMidiPitchBendEvent>
                {
                    new() { StartSample = 100, Channel = 0, Value = 8192 },
                    new() { StartSample = 600, Channel = 40, Value = 99999 },
                    new() { StartSample = 8000, Channel = 0, Value = 12000 },
                };
                bool midiAdded = midiTimeline.AddMidiClip(
                    midiTrack.Id, 0, 48000, "Test MIDI", midiNotes,
                    midiControllers, midiBends, out _);
                var midiClip = midiTimeline.Project.Tracks[0].Clips[0];
                bool midiShape = midiClip.IsMidi && midiClip.MidiNotes.Count == 2 &&
                    midiClip.MidiControllers.Count == 3 && midiClip.MidiPitchBends.Count == 3 &&
                    midiClip.MidiControllers[1].Channel == 15 &&
                    midiClip.MidiControllers[1].Controller == 127 &&
                    midiClip.MidiControllers[1].Value == 127 &&
                    midiClip.MidiPitchBends[1].Value == 16383 &&
                    midiClip.Audio == null;
                string midiJson = JsonSerializer.Serialize(midiTimeline.SnapshotProject(false), _json);
                var midiProjectRestored = JsonSerializer.Deserialize<TimelineProject>(midiJson, _json);
                bool midiJsonOk = midiProjectRestored?.Tracks[0].Clips[0].IsMidi == true &&
                    midiProjectRestored!.Tracks[0].Clips[0].MidiNotes.Count == 2 &&
                    midiProjectRestored.Tracks[0].Clips[0].MidiNotes[1].Note == 64 &&
                    midiProjectRestored.Tracks[0].Clips[0].MidiControllers.Count == 3 &&
                    midiProjectRestored.Tracks[0].Clips[0].MidiPitchBends.Count == 3;
                bool midiSanitized = midiTimeline.SetMidiNotes(
                    midiTrack.Id, midiClip.Id,
                    new List<TimelineMidiNote>
                    {
                        new() { StartSample = -5, LengthSamples = 100, Note = 60, Velocity = 100 },
                        new() { StartSample = 1000, LengthSamples = 999999, Channel = 40, Note = 200, Velocity = 300 },
                    }, out _);
                var sanitizedNotes = midiTimeline.Project.Tracks[0].Clips[0].MidiNotes;
                bool midiClean = midiSanitized && sanitizedNotes.Count == 1 &&
                    sanitizedNotes[0].Note == 127 && sanitizedNotes[0].Velocity == 127 &&
                    sanitizedNotes[0].Channel == 15 && sanitizedNotes[0].LengthSamples == 47000;
                run.Check("MIDI clip persistence", midiAdded && midiShape && midiJsonOk && midiClean);
    
                bool midiSplit = midiTimeline.SplitClip(midiTrack.Id, midiClip.Id, 6000);
                var midiClips = midiTimeline.Project.Tracks[0].Clips;
                bool midiSplitOk = midiSplit && midiClips.Count == 2 &&
                    midiClips[0].MidiNotes.Count == 1 &&
                    midiClips[0].MidiNotes[0].LengthSamples == 5000 &&
                    midiClips[0].MidiControllers.Count == 2 &&
                    midiClips[0].MidiPitchBends.Count == 2 &&
                    midiClips[1].MidiNotes.Count == 1 &&
                    midiClips[1].MidiNotes[0].StartSample == 0 &&
                    midiClips[1].MidiNotes[0].LengthSamples == 42000 &&
                    midiClips[1].MidiControllers.Count == 1 &&
                    midiClips[1].MidiPitchBends.Count == 1;
                bool midiDuplicate = midiTimeline.DuplicateClip(midiTrack.Id, midiClips[0].Id);
                var midiDupClip = midiTimeline.Project.Tracks[0].Clips.Last();
                bool midiDupOk = midiDuplicate && midiDupClip.IsMidi &&
                    midiDupClip.MidiNotes.Count == 1 &&
                    midiDupClip.MidiNotes[0].LengthSamples == 5000 &&
                    midiDupClip.MidiControllers.Count == 2 &&
                    midiDupClip.MidiPitchBends.Count == 2;
                run.Check("MIDI clip split and duplicate", midiSplitOk && midiDupOk);
    
                bool midiTrim = midiTimeline.UpdateClip(
                    midiTrack.Id, midiClips[0].Id, 1000, 5000, 1000, null, null, null);
                var midiTrimmed = midiTimeline.Project.Tracks[0].Clips.First(
                    item => item.Id == midiClips[0].Id);
                bool midiTrimOk = midiTrim && midiTrimmed.MidiNotes.Count == 1 &&
                    midiTrimmed.MidiNotes[0].StartSample == 0 &&
                    midiTrimmed.MidiNotes[0].LengthSamples == 5000 &&
                    midiTrimmed.MidiControllers.Count == 0 &&
                    midiTrimmed.MidiPitchBends.Count == 0;
    
                bool midiCopy = midiTimeline.SnapshotClips(
                    new[] { (TrackId: midiTrack.Id, ClipId: midiClips[1].Id) });
                bool midiPaste = midiTimeline.PasteClipboard(
                    new[] { (TrackId: midiTrack.Id, StartSample: 120000L) });
                var midiPasted = midiTimeline.Project.Tracks[0].Clips.FirstOrDefault(
                    item => item.StartSample == 120000 && item.IsMidi);
                bool midiCopyOk = midiCopy && midiPaste && midiPasted != null &&
                    midiPasted.MidiNotes.Count == 1 &&
                    midiPasted.MidiControllers.Count == 1 &&
                    midiPasted.MidiPitchBends.Count == 1;
                run.Check("MIDI clip trim and copy", midiTrimOk && midiCopyOk);
    
                var midiSchedule = new TimelineService();
                var scheduleTrack = midiSchedule.AddGeneratorTrack("schedule-node", "Instrument");
                midiSchedule.AddMidiClip(
                    scheduleTrack.Id, 0, 48000, "Scheduled",
                    new List<TimelineMidiNote>
                    {
                        new() { StartSample = 0, LengthSamples = 160, Channel = 0, Note = 60, Velocity = 100 },
                    },
                    new List<TimelineMidiControllerEvent>
                    {
                        new() { StartSample = 0, Channel = 0, Controller = 1, Value = 64 },
                    },
                    new List<TimelineMidiPitchBendEvent>
                    {
                        new() { StartSample = 100, Channel = 0, Value = 8192 },
                    }, out _);
                var scheduled = new List<TimelineService.TimelineMidiEvent>();
                string scheduledNode = "";
                midiSchedule.SendTimelineMidi = (nodeId, events, count) =>
                {
                    scheduledNode = nodeId;
                    for (int i = 0; i < count; i++) scheduled.Add(events[i]);
                };
                midiSchedule.Play();
                midiSchedule.RenderBlock(480);
                bool scheduleOk = scheduledNode == "schedule-node" &&
                    scheduled.Any(item => item.Status == 0x90 && item.Data1 == 60 && item.SampleOffset == 0) &&
                    scheduled.Any(item => item.Status == 0x80 && item.Data1 == 60 && item.SampleOffset == 160) &&
                    scheduled.Any(item => item.Status == 0xB0 && item.Data1 == 1 &&
                        item.Data2 == 64 && item.SampleOffset == 0) &&
                    scheduled.Any(item => item.Status == 0xE0 && item.Data1 == 0 &&
                        item.Data2 == 64 && item.SampleOffset == 100);
                scheduled.Clear();
                midiSchedule.SetTrackMuted(scheduleTrack.Id, true);
                midiSchedule.Seek(0);
                midiSchedule.RenderBlock(480);
                bool scheduleMuted = scheduled.Count == 0;
                int midiTrackPanics = 0;
                midiSchedule.MidiTrackPanic += _ => midiTrackPanics++;
                midiSchedule.SetTrackMuted(scheduleTrack.Id, false);
                midiSchedule.SetLoop(0, 480);
                midiSchedule.Seek(0);
                midiSchedule.RenderBlock(480);
                run.Check("MIDI clip scheduling", scheduleOk && scheduleMuted && midiTrackPanics > 0);
    
                int trackPanics = 0;
                midiSchedule.MidiTrackPanic += _ => trackPanics++;
                midiSchedule.SetLoop(null, null);
                midiSchedule.Seek(0);
                midiSchedule.RenderBlock(480);
                midiSchedule.SetTrackGain(scheduleTrack.Id, 0f);
                midiSchedule.RenderBlock(480);
                scheduled.Clear();
                midiSchedule.Seek(0);
                midiSchedule.RenderBlock(480);
                bool faderSchedulingMuted = scheduled.Count == 0;
                run.Check("MIDI track panic on fader zero", trackPanics > 0 && faderSchedulingMuted);
                midiSchedule.SetTrackGain(scheduleTrack.Id, 1f);
    
                var previewGateNode = new ModifierNode("Preview gate");
                previewGateNode.Add(new GainProcessor());
                var previewGateEntry = RegisterModifier(previewGateNode, 0, 0);
                _previewNodeId = previewGateEntry.Id;
                _previewGate = 0.6f;
                Volatile.Write(ref _previewUntilTicks, Environment.TickCount64 + 1000);
                ApplyGeneratorGate(previewGateEntry.Id, 0f);
                bool previewGateOk = Math.Abs(previewGateNode.TimelineGate - 0.6f) < 1e-6f;
                Volatile.Write(ref _previewUntilTicks, 0);
                _previewNodeId = null;
                RemoveEntryInternal(previewGateEntry.Id);
                run.Check("MIDI preview gate", previewGateOk);
                midiSchedule.Dispose();
                midiTimeline.Dispose();
    
    
                splitTimeline.Dispose();
            }
    
    
            timeline.SetLoop(1000, 5000);
            timeline.Seek(6000);
            run.Check("timeline loop seek", timeline.PlayheadSample == 1000);
            run.Check("timeline loop flag", timeline.HasLoop);
            timeline.SetLoop(5000, 1000);
            run.Check("timeline invalid loop clears",
                timeline.Project.LoopStartSample < 0 && timeline.Project.LoopEndSample < 0 &&
                !timeline.HasLoop);
    
            var automationValues = new List<float>();
            timeline.ApplyAutomation = (_, _, _, value) => automationValues.Add(value);
            var lane = timeline.AddAutomationLane(timelineTrack.Id, "selftest-node", 0, 0, 0f);
            timeline.SetAutomationPoints(timelineTrack.Id, lane.Id, new[]
            {
                new TimelineAutomationPoint { Sample = 0, Value = 0f },
                new TimelineAutomationPoint { Sample = 4800, Value = 1f },
            });
            timeline.Seek(0);
            timeline.Play();
            for (int i = 0; i < 10; i++) timeline.RenderBlock(480);
            timeline.Stop();
            run.Check("timeline automation", automationValues.Count == 10 &&
                automationValues.First() == 0f && automationValues.Last() > 0.8f);
    
            timeline.MoveClip(timelineTrack.Id, timelineClip.Id, 2400);
            run.Check("timeline move clip", timeline.Project.Tracks[0].Clips[0].StartSample == 2400);
            run.Check("timeline content end follows clips", timeline.ContentEndSample == 8400);
            run.Check("timeline undo", timeline.Undo() &&
                timeline.Project.Tracks[0].Clips[0].StartSample == 0);
            run.Check("timeline redo", timeline.Redo() &&
                timeline.Project.Tracks[0].Clips[0].StartSample == 2400);
    
            string bouncePath = Path.Combine(Path.GetTempPath(), "ruse-timeline-selftest-bounce.wav");
            run.Check("timeline bounce", timeline.BounceToWave(bouncePath, out _) &&
                File.Exists(bouncePath) && new FileInfo(bouncePath).Length > 44);
            try { File.Delete(bouncePath); } catch { }
    
            {
                var graphBounce = new AudioGraph { AutoRun = false };
                var graphTimeline = new TimelineService();
                graphTimeline.LoadProject(timeline.SnapshotProject(includePeaks: false));
                var graphSource = new SourceNode("Timeline graph self test", SourceKind.Timeline);
                graphTimeline.AttachSource(timelineTrack.Id, graphSource);
                graphSource.Start();
                graphBounce.Timeline = graphTimeline;
                graphBounce.AddSource(graphSource);
                var graphOutput = OutputNode.CreateForTest(static (_, _) => { });
                graphOutput.EnableGraphEngine();
                graphBounce.AddOutputNode(graphOutput);
                graphBounce.Connect(graphSource, graphOutput, 1f);
                graphTimeline.Seek(0);
                graphTimeline.Play();
                var graphBlock = new float[AudioEngineConfig.BlockFrames * 2];
                double graphPeak = 0;
                for (int i = 0; i < 40; i++)
                {
                    graphBounce.RenderOfflineBlock();
                    int read = graphOutput.ReadOfflineBlock(graphBlock);
                    for (int sample = 0; sample < read; sample++)
                    {
                        graphPeak = Math.Max(graphPeak, Math.Abs(graphBlock[sample]));
                    }
                }
    
                run.Check("timeline graph bounce", graphPeak > 0.05);
                graphBounce.Dispose();
                graphTimeline.Dispose();
            }
    
            {
                var multiTimeline = new TimelineService();
                var trackA = multiTimeline.AddTrack("A");
                var trackB = multiTimeline.AddTrack("B");
                bool clipsOk = multiTimeline.AddClip(trackA.Id, timelineWave, out _) &&
                               multiTimeline.AddClip(trackB.Id, timelineWave, out _);
                var sourceA = new SourceNode("Multi A", SourceKind.Timeline);
                var sourceB = new SourceNode("Multi B", SourceKind.Timeline);
                multiTimeline.AttachSource(trackA.Id, sourceA);
                multiTimeline.AttachSource(trackB.Id, sourceB);
                sourceA.Start();
                sourceB.Start();
    
                var multiGraph = new AudioGraph { AutoRun = false };
                multiGraph.Timeline = multiTimeline;
                multiGraph.AddSource(sourceA);
                multiGraph.AddSource(sourceB);
    
                var outA = OutputNode.CreateForTest(static (_, _) => { });
                var outB = OutputNode.CreateForTest(static (_, _) => { });
                outA.EnableGraphEngine();
                outB.EnableGraphEngine();
                multiGraph.AddOutputNode(outA);
                multiGraph.AddOutputNode(outB);
    
                var gain = new GainProcessor();
                gain.Parameters.First(p => p.Name == "Gain").Set(0.5f);
                var gainNode = new ModifierNode("Gain send");
                gainNode.Add(gain);
                multiGraph.AddModifier(gainNode);
                multiGraph.ConnectSourceToModifier(sourceA, gainNode);
                multiGraph.ConnectModifierToOutput(gainNode, outA, 0.8f);
                multiGraph.Connect(sourceA, outA, 0.8f);
    
                var ducker = new SidechainDuckerProcessor();
                var duckNode = new ModifierNode("Keyed send");
                duckNode.Add(ducker);
                multiGraph.AddModifier(duckNode);
                multiGraph.ConnectSourceToModifier(sourceB, duckNode);
                multiGraph.ConnectSourceToModifierSidechain(sourceA, duckNode);
                multiGraph.ConnectModifierToOutput(duckNode, outA, 1f);
                multiGraph.Connect(sourceB, outB, 1f);
    
                multiTimeline.Seek(0);
                multiTimeline.Play();
                var multiBlock = new float[AudioEngineConfig.BlockFrames * 2];
                var multiBlockB = new float[AudioEngineConfig.BlockFrames * 2];
                double peakA = 0;
                double peakB = 0;
                for (int i = 0; i < 40; i++)
                {
                    multiGraph.RenderOfflineBlock();
                    int readA = outA.ReadOfflineBlock(multiBlock);
                    int readB = outB.ReadOfflineBlock(multiBlockB);
                    for (int sample = 0; sample < readA; sample++) peakA = Math.Max(peakA, Math.Abs(multiBlock[sample]));
                    for (int sample = 0; sample < readB; sample++) peakB = Math.Max(peakB, Math.Abs(multiBlockB[sample]));
                }
    
                run.Check("timeline multi-route bounce", clipsOk && peakA > 0.05 && peakB > 0.05 && peakA > peakB);
                multiTimeline.Stop();
                multiGraph.Dispose();
                multiTimeline.Dispose();
            }
    
            {
                var pitchTimeline = new TimelineService();
                var pitchTrack = pitchTimeline.AddTrack("Pitch test");
                bool pitchClipOk = pitchTimeline.AddClip(pitchTrack.Id, timelineWave, out _);
                var pitchClip = pitchTimeline.Project.Tracks[0].Clips[0];
                bool pitchSet = pitchTimeline.UpdateClip(pitchTrack.Id, pitchClip.Id,
                    null, null, null, null, null, null, 12f);
                var pitchSource = new SourceNode("Pitch self test", SourceKind.Timeline);
                var pitchSubscription = pitchSource.Subscribe();
                pitchTimeline.AttachSource(pitchTrack.Id, pitchSource);
                pitchSource.Start();
                pitchTimeline.Play();
                pitchTimeline.RenderBlock(480);
                var pitchBlock = new float[480 * 2];
                int pitchRead = pitchSubscription.Read(pitchBlock);
                int pitchCrossings = 0;
                for (int i = 2; i < pitchRead; i += 2)
                {
                    if ((pitchBlock[i - 2] <= 0f && pitchBlock[i] > 0f) ||
                        (pitchBlock[i - 2] >= 0f && pitchBlock[i] < 0f))
                    {
                        pitchCrossings++;
                    }
                }
    
                run.Check("timeline clip pitch", pitchClipOk && pitchSet &&
                    Math.Abs(pitchClip.PitchSemitones - 12f) < 0.001f && pitchCrossings >= 14);
    
                pitchTimeline.Seek(0);
                pitchTimeline.Play();
                bool pitchAudibleLate = false;
                for (int block = 0; block < 24; block++)
                {
                    pitchTimeline.RenderBlock(480);
                    int read = pitchSubscription.Read(pitchBlock);
                    if (block == 23 && read > 0)
                    {
                        for (int sample = 0; sample < read; sample++)
                        {
                            if (Math.Abs(pitchBlock[sample]) > 0.001f)
                            {
                                pitchAudibleLate = true;
                                break;
                            }
                        }
                    }
                }
    
                run.Check("timeline clip pitch preserves duration", pitchAudibleLate);
    
                var pitchLane = pitchTimeline.AddAutomationLane(
                    pitchTrack.Id, $"clip:{pitchClip.Id}", -1, 0, 0f);
                pitchTimeline.SetAutomationPoints(pitchTrack.Id, pitchLane.Id, new[]
                {
                    new TimelineAutomationPoint { Sample = 0, Value = 0f },
                    new TimelineAutomationPoint { Sample = 480, Value = 12f },
                });
                pitchTimeline.Seek(0);
                pitchTimeline.Play();
                pitchTimeline.RenderBlock(480);
                bool pitchAtStart = pitchClip.PitchAutomationSemitones.HasValue &&
                    Math.Abs(pitchClip.PitchAutomationSemitones.Value) < 0.01f;
                pitchTimeline.RenderBlock(480);
                bool pitchAtEnd = pitchClip.PitchAutomationSemitones.HasValue &&
                    Math.Abs(pitchClip.PitchAutomationSemitones.Value - 12f) < 0.01f;
                run.Check("timeline clip pitch automation", pitchAtStart && pitchAtEnd &&
                    Math.Abs(pitchClip.PitchSemitones - 12f) < 0.001f);
                pitchTimeline.RemoveAutomationLane(pitchTrack.Id, pitchLane.Id);
                run.Check("timeline clip pitch automation clears override",
                    pitchClip.PitchAutomationSemitones == null &&
                    Math.Abs(pitchClip.PitchSemitones - 12f) < 0.001f);
                pitchSubscription.Dispose();
                pitchSource.Dispose();
                pitchTimeline.Dispose();
            }
    
            string stretchPath = Path.Combine(Path.GetTempPath(), "ruse-timeline-selftest-stretch.wav");
            run.Check("timeline stretch", timeline.StretchClip(timelineTrack.Id, timelineClip.Id,
                12000, stretchPath, out _));
            run.Check("timeline stretch length", timeline.Project.Tracks[0].Clips[0].LengthSamples == 12000 &&
                File.Exists(stretchPath));
            int crossings = 0;
            int measuredFrames = 0;
            float previous = 0f;
            using (var reader = new AudioFileReader(stretchPath))
            {
                var buffer = new float[reader.WaveFormat.SampleRate * 2];
                int read;
                int frameIndex = 0;
                while ((read = reader.Read(buffer.AsSpan())) > 0)
                {
                    for (int sample = 0; sample < read; sample += 2)
                    {
                        if (frameIndex >= 3000 && frameIndex < 9000)
                        {
                            if (previous <= 0f && buffer[sample] > 0f) crossings++;
                            previous = buffer[sample];
                            measuredFrames++;
                        }
    
                        frameIndex++;
                    }
                }
            }
    
            run.Check("timeline stretch pitch", measuredFrames > 5000 &&
                Math.Abs(crossings * (double)AudioEngineConfig.SampleRate / measuredFrames - 440.0) < 35.0);
            timeline.Undo();
            run.Check("timeline stretch undo", timeline.Project.Tracks[0].Clips[0].LengthSamples == 6000);
            try { File.Delete(stretchPath); } catch { }
    
            timeline.SetTrackGain(timelineTrack.Id, 0.5f);
            run.Check("timeline can undo", timeline.CanUndo);
            timeline.LoadProject(timeline.SnapshotProject());
            run.Check("timeline load clears history", !timeline.CanUndo && !timeline.CanRedo);
    
            string timelineJson = JsonSerializer.Serialize(timeline.SnapshotProject(), _json);
            var restoredTimeline = JsonSerializer.Deserialize<TimelineProject>(timelineJson, _json);
            run.Check("timeline persistence",
                restoredTimeline is { Tracks.Count: 1 } &&
                restoredTimeline.Tracks[0].Automation.Count == 1 &&
                restoredTimeline.Tracks[0].Clips.Count > 0);
            if (restoredTimeline != null)
            {
                timeline.LoadProject(restoredTimeline);
            }
    
            timeline.Seek(0);
            timeline.Play();
            var renderTask = Task.Run(() =>
            {
                for (int i = 0; i < 200; i++) timeline.RenderBlock(480);
            });
            for (int i = 0; i < 12; i++)
            {
                var current = timeline.Project.Tracks[0].Clips.LastOrDefault();
                if (current != null) timeline.RemoveClip(timelineTrack.Id, current.Id);
                timeline.AddClip(timelineTrack.Id, timelineWave, out _);
            }
    
            renderTask.Wait();
            timeline.Stop();
            run.Check("timeline concurrent edits", true);
    
            var dropTrack = timeline.AddTrack("Drop test");
            run.Check("timeline add clip at", timeline.AddClip(dropTrack.Id, timelineWave, out _, 2400) &&
                timeline.Project.Tracks.First(track => track.Id == dropTrack.Id).Clips[0].StartSample == 2400);
            run.Check("timeline remove track", timeline.RemoveTrack(dropTrack.Id) &&
                timeline.Project.Tracks.All(track => track.Id != dropTrack.Id));
        }
        finally
        {
            timeline.Dispose();
            try { File.Delete(timelineWave); } catch { }
        }
    }
}