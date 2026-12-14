using Ruse.App.Audio;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private void RunGraphRateSelfTests(SelfTestContext run)
    {
        var noTargets = Array.Empty<GraphRateTarget>();
        var device48 = new[] { new GraphRateTarget("Speakers", 48000) };
        var device96 = new[] { new GraphRateTarget("Studio", 96000) };
        var device88 = new[] { new GraphRateTarget("Odd device", 88200) };
        var recorder = new[] { new GraphRateTarget("Recorder", 0, IsFileRecorder: true) };
        var network = new[] { new GraphRateTarget("Network", NetworkPcm.SampleRate, IsNetwork: true) };

        var auto = GraphSampleRatePolicy.Resolve("auto", 44100, 0, false, noTargets);
        run.Check("graph rate: auto follows primary output",
            auto.SampleRate == 44100 && auto.Error == null && !auto.TimelineLocked);

        var manual = GraphSampleRatePolicy.Resolve("96000", 48000, 0, false, device96);
        run.Check("graph rate: compatible manual rate is honored",
            manual.SampleRate == 96000 && manual.RequestedHonored && manual.Error == null);

        var fallback = GraphSampleRatePolicy.Resolve("96000", 48000, 0, false, device48);
        run.Check("graph rate: incompatible manual rate falls back",
            fallback.SampleRate == 48000 &&
            !fallback.RequestedHonored &&
            fallback.Note != null &&
            fallback.Error == null);

        var recorderOnly = GraphSampleRatePolicy.Resolve("96000", 48000, 0, false, recorder);
        run.Check("graph rate: recorder does not constrain the graph",
            recorderOnly.SampleRate == 96000 && recorderOnly.Error == null);

        var networkOnly = GraphSampleRatePolicy.Resolve("96000", 48000, 0, false, network);
        run.Check("graph rate: network output forces 48 kHz",
            networkOnly.SampleRate == 48000 &&
            !networkOnly.RequestedHonored &&
            networkOnly.Note != null);

        var mixed = new[] { device48[0], device96[0] };
        var mixedDecision = GraphSampleRatePolicy.Resolve("auto", 48000, 0, false, mixed);
        run.Check("graph rate: mixed-rate outputs fall back with a note",
            mixedDecision.SampleRate == 48000 &&
            mixedDecision.Error == null &&
            mixedDecision.Note != null);

        var unsupported = GraphSampleRatePolicy.Resolve("auto", 88200, 0, false, device88);
        run.Check("graph rate: unsupported device rate is rejected",
            unsupported.Error != null);

        var timeline = GraphSampleRatePolicy.Resolve("44100", 48000, 96000, true, device96);
        run.Check("graph rate: timeline locks the graph",
            timeline.SampleRate == 96000 &&
            timeline.TimelineLocked &&
            !timeline.RequestedHonored &&
            timeline.Error == null);

        var timelineMismatch = GraphSampleRatePolicy.Resolve("auto", 48000, 96000, true, device48);
        run.Check("graph rate: timeline stays locked with a mismatched output",
            timelineMismatch.Error == null &&
            timelineMismatch.Note != null &&
            timelineMismatch.SampleRate == 96000 &&
            timelineMismatch.TimelineLocked);

        var timelineNetwork = GraphSampleRatePolicy.Resolve("auto", 48000, 96000, true, network);
        run.Check("graph rate: timeline notes a mismatched network output",
            timelineNetwork.Error == null &&
            timelineNetwork.Note != null &&
            timelineNetwork.SampleRate == 96000 &&
            timelineNetwork.TimelineLocked);

        var timelineNetwork48 = GraphSampleRatePolicy.Resolve("auto", 48000, 48000, true, network);
        run.Check("graph rate: 48 kHz timeline accepts network output",
            timelineNetwork48.SampleRate == 48000 && timelineNetwork48.Error == null);

        var unsupportedTimeline = GraphSampleRatePolicy.Resolve("auto", 48000, 88200, true, noTargets);
        run.Check("graph rate: unsupported timeline rate is rejected",
            unsupportedTimeline.Error != null && unsupportedTimeline.TimelineLocked);

        var project = new TimelineProject
        {
            SampleRate = 48000,
            LoopStartSample = 0,
            LoopEndSample = 96000,
            Markers =
            {
                new TimelineMarker { StartSample = 48000, EndSample = 96000 },
            },
            Tracks =
            {
                new TimelineTrack
                {
                    Automation =
                    {
                        new TimelineAutomationLane
                        {
                            Points =
                            {
                                new TimelineAutomationPoint { Sample = 24000, Value = 0.5f },
                            },
                        },
                    },
                },
            },
        };
        bool scaled = TimelineProjectScaling.TryRescale(project, 48000, 96000);
        run.Check("timeline metadata rescales with graph rate",
            scaled &&
            project.SampleRate == 96000 &&
            project.LoopEndSample == 192000 &&
            project.Markers[0].StartSample == 96000 &&
            project.Markers[0].EndSample == 192000 &&
            project.Tracks[0].Automation[0].Points[0].Sample == 48000);

        var clipProject = new TimelineProject
        {
            SampleRate = 48000,
            Tracks =
            {
                new TimelineTrack
                {
                    Clips =
                    {
                        new TimelineClip { StartSample = 0, LengthSamples = 100 },
                    },
                },
            },
        };
        run.Check("timeline clips block metadata rescale",
            !TimelineProjectScaling.TryRescale(clipProject, 48000, 96000));
    }
}
