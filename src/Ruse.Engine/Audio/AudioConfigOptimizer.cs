using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace Ruse.App.Audio;

/// <summary>
/// Finds a low-latency audio profile that is stable on this machine.
/// The app tests the default output device with a quiet tone. The optional
/// device ID is for diagnostics and never changes which endpoint the app
/// selects at runtime.
/// </summary>
public static class AudioConfigOptimizer
{
    /// <summary>
    /// A candidate must produce this close to real-time frames. The Focusrite
    /// exclusive endpoint can run ~4% slow while its engine ring never
    /// underruns, so underruns alone cannot reject it.
    /// </summary>
    public const double ClockRateTolerance = 0.025;

    public sealed record Candidate(
        string Label,
        double BlockMs,
        string OutputBufferMode,
        int OutputBufferManualMs,
        double EngineCushionMs,
        bool ElasticRing,
        bool DirectOutput,
        bool Exclusive);

    public sealed record Trial(
        Candidate Candidate,
        double MaxLatencyMs,
        double LastLatencyMs,
        long Underruns,
        long ShortReadFrames,
        long SkippedFrames,
        long EndpointStarvedFrames,
        long EndpointStarvedReads,
        long EndpointDroppedFrames,
        bool Running,
        bool Direct,
        bool Exclusive,
        double MeasuredSeconds,
        long SubmittedFrames)
    {
        /// <summary>
        /// Frames the graph actually produced divided by real-time frames over
        /// the measurement window. A slow endpoint lowers this ratio even when
        /// the engine ring never underruns.
        /// </summary>
        public double ClockRatio => MeasuredSeconds > 0
            ? SubmittedFrames / (MeasuredSeconds * AudioEngineConfig.SampleRate)
            : 0;

        public bool ClockStable =>
            ClockRatio >= 1 - ClockRateTolerance &&
            ClockRatio <= 1 + ClockRateTolerance;

        public bool Clean => Running &&
                             (!Candidate.DirectOutput || Direct) &&
                             (!Candidate.Exclusive || Exclusive) &&
                             Underruns == 0 &&
                             ShortReadFrames == 0 &&
                             SkippedFrames == 0 &&
                             EndpointStarvedFrames == 0 &&
                             EndpointStarvedReads == 0 &&
                             EndpointDroppedFrames == 0 &&
                             ClockStable;
    }

    public sealed record Result(Trial Winner, IReadOnlyList<Trial> Trials);

    public static IReadOnlyList<Candidate> Candidates { get; } = new[]
    {
        new Candidate("2.5 ms / exclusive direct", 2.5, "low", 0, 2.5, true, true, true),
        new Candidate("5 ms / exclusive direct", 5.0, "low", 0, 5.0, true, true, true),
        new Candidate("2.5 ms / low direct", 2.5, "low", 0, 2.5, true, true, false),
        new Candidate("5 ms / low direct", 5.0, "low", 0, 5.0, true, true, false),
        new Candidate("5 ms / low", 5.0, "low", 0, 5.0, true, false, false),
        new Candidate("5 ms / manual 3 ms", 5.0, "manual", 3, 5.0, false, false, false),
        new Candidate("5 ms / balanced", 5.0, "balanced", 0, 10.0, true, false, false),
        new Candidate("5 ms / manual 4 ms", 5.0, "manual", 4, 5.0, false, false, false),
        new Candidate("7.5 ms / balanced", 7.5, "balanced", 0, 15.0, true, false, false),
        new Candidate("10 ms / safe", 10.0, "safe", 0, 20.0, false, false, false),
    };

    public static Result Run(Action<double, string>? progress = null, string? deviceId = null)
    {
        using var enumerator = new MMDeviceEnumerator();
        string targetDeviceId;
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            targetDeviceId = defaultDevice.ID;
        }
        else
        {
            targetDeviceId = deviceId!;
        }

        bool previousExclusive = OutputNode.ExclusiveMode;
        try
        {
            var trials = new List<Trial>(Candidates.Count + 1);
            for (int i = 0; i < Candidates.Count; i++)
            {
                Candidate candidate = Candidates[i];
                progress?.Invoke((double)i / (Candidates.Count + 1),
                    $"Testing {candidate.Label} ({i + 1} of {Candidates.Count})\u2026");

                Trial trial = RunCandidate(enumerator, targetDeviceId, candidate);
                trials.Add(trial);
                string fallback = candidate.Exclusive && !trial.Exclusive
                    ? " (exclusive unavailable)"
                    : candidate.DirectOutput && !trial.Direct
                        ? " (direct unavailable)"
                        : string.Empty;
                string clock = trial.ClockStable
                    ? string.Empty
                    : $", clock {trial.ClockRatio:P1}";
                progress?.Invoke((double)(i + 1) / (Candidates.Count + 1),
                    trial.Clean
                        ? $"{candidate.Label}: clean, {trial.MaxLatencyMs:0.0} ms."
                        : $"{candidate.Label}: {trial.Underruns} underrun(s), {trial.ShortReadFrames} short-read frame(s), {trial.EndpointStarvedReads} starved read(s){clock}{fallback}.");
            }

            Trial? winner = null;
            var rejectedExclusive = new HashSet<string>(StringComparer.Ordinal);
            var ranked = trials
                .Where(trial => trial.Clean)
                .OrderBy(trial => trial.MaxLatencyMs)
                .ThenBy(trial => trial.Candidate.BlockMs)
                .ToList();
            foreach (Trial candidateTrial in ranked)
            {
                if (!candidateTrial.Candidate.Exclusive)
                {
                    winner = candidateTrial;
                    break;
                }

                // Exclusive mode can be granted by the endpoint and still
                // produce a rare short read later. Confirm the winner with a
                // longer run before applying it, then fall back to the next
                // clean candidate if it is not stable.
                progress?.Invoke((double)Candidates.Count / (Candidates.Count + 1),
                    $"Confirming {candidateTrial.Candidate.Label}\u2026");
                Trial confirmation = RunCandidate(
                    enumerator, targetDeviceId, candidateTrial.Candidate, measureSamples: 50);
                trials.Add(confirmation);
                if (confirmation.Clean)
                {
                    winner = confirmation;
                    break;
                }

                rejectedExclusive.Add(candidateTrial.Candidate.Label);
            }

            var fallbackPool = trials
                .Where(trial => !rejectedExclusive.Contains(trial.Candidate.Label))
                .ToList();
            if (fallbackPool.Count == 0)
            {
                fallbackPool = trials;
            }

            Trial finalWinner = winner ?? fallbackPool
                .OrderBy(trial => trial.ClockStable ? 0 : 1)
                .ThenBy(trial => trial.Underruns + trial.ShortReadFrames + trial.SkippedFrames +
                                 trial.EndpointStarvedFrames + trial.EndpointStarvedReads +
                                 trial.EndpointDroppedFrames)
                .ThenBy(trial => trial.MaxLatencyMs)
                .First();

            progress?.Invoke(1.0, $"Selected {finalWinner.Candidate.Label}.");
            return new Result(finalWinner, trials);
        }
        finally
        {
            OutputNode.ExclusiveMode = previousExclusive;
        }
    }

    private static Trial RunCandidate(
        MMDeviceEnumerator enumerator,
        string deviceId,
        Candidate candidate,
        int measureSamples = 20)
    {
        bool previousExclusive = OutputNode.ExclusiveMode;
        OutputNode.ExclusiveMode = candidate.Exclusive;
        try
        {
            Configure(candidate);

            MMDevice device = enumerator.GetDevice(deviceId);
            using var graph = new AudioGraph { AutoRun = false };
            var source = new SourceNode("Audio optimization", SourceKind.Tone);
            source.SetTone(1000, ToneWaveform.Sine, -46);
            var output = graph.AddOutput(device);
            output.DirectGraphOutput = candidate.DirectOutput;
            graph.AddSource(source);
            graph.Connect(source, output);

            try
            {
                output.Start();
                source.Start();
                graph.StartEngine();

                // Let capture, the engine and the device settle before measuring.
                Thread.Sleep(500);
                long baselineUnderruns = output.Underruns;
                long baselineShortReads = output.ShortReadFrames;
                long baselineSkipped = source.SkippedFrames;
                long baselineEndpointStarved = output.EndpointStarvedFrames;
                long baselineEndpointReads = output.EndpointStarvedReads;
                long baselineEndpointDropped = output.EndpointDroppedFrames;
                long baselineSubmitted = output.EngineSubmittedFrames;
                var measureClock = Stopwatch.StartNew();
                double maxLatency = 0;
                double lastLatency = 0;
                for (int sample = 0; sample < Math.Max(1, measureSamples); sample++)
                {
                    Thread.Sleep(100);
                    lastLatency = output.EstimatedLatencyMs;
                    if (lastLatency > maxLatency)
                    {
                        maxLatency = lastLatency;
                    }
                }

                double measuredSeconds = measureClock.Elapsed.TotalSeconds;
                long submittedFrames = output.EngineSubmittedFrames - baselineSubmitted;
                return new Trial(
                    candidate,
                    maxLatency,
                    lastLatency,
                    output.Underruns - baselineUnderruns,
                    output.ShortReadFrames - baselineShortReads,
                    source.SkippedFrames - baselineSkipped,
                    output.EndpointStarvedFrames - baselineEndpointStarved,
                    output.EndpointStarvedReads - baselineEndpointReads,
                    output.EndpointDroppedFrames - baselineEndpointDropped,
                    output.IsRunning,
                    output.IsDirectGraphOutput,
                    output.IsExclusiveActive,
                    measuredSeconds,
                    submittedFrames);
            }
            finally
            {
                source.Stop();
                output.Stop();
                graph.StopEngine();
            }
        }
        finally
        {
            OutputNode.ExclusiveMode = previousExclusive;
        }
    }

    private static void Configure(Candidate candidate)
    {
        int blockFrames = AudioEngineConfig.FramesForMs(candidate.BlockMs);
        int cushionFrames = AudioEngineConfig.CushionFramesForMs(candidate.EngineCushionMs);
        int periods = candidate.OutputBufferMode.ToLowerInvariant() switch
        {
            "low" => 1,
            "safe" => 3,
            _ => 2,
        };

        AudioEngineConfig.Configure(blockFrames, cushionFrames, periods, candidate.OutputBufferManualMs);
        AudioEngineConfig.ElasticRing = candidate.ElasticRing;
        OutputNode.ClipGuardLookaheadFrames = candidate.BlockMs <= 2.5 ? 16 : 64;
    }
}

