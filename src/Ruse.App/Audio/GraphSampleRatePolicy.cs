namespace Ruse.App.Audio;

/// <summary>One output considered when the graph sample rate is chosen.</summary>
internal readonly record struct GraphRateTarget(
    string Title,
    int PreferredSampleRate,
    bool IsFileRecorder = false,
    bool IsNetwork = false);

/// <summary>
/// Result of choosing a graph rate. <see cref="Error"/> is set only when the
/// graph cannot use any supported rate at all. Output mismatches are reported
/// through <see cref="Note"/>: the graph still loads at a usable rate so the
/// routing can be edited, and the routing start guard keeps it silent until
/// every active output accepts the rate.
/// </summary>
internal readonly record struct GraphRateDecision(
    int SampleRate,
    bool TimelineLocked,
    bool RequestedHonored,
    string? Error,
    string? Note);

/// <summary>
/// Chooses the graph sample rate from the saved preference, the primary output
/// and the active timeline. The timeline is authoritative while it owns clips:
/// a graph never reinterprets those sample positions at another rate, because
/// that would change pitch and tempo.
/// </summary>
internal static class GraphSampleRatePolicy
{
    public static bool IsSupported(int sampleRate) =>
        sampleRate is 44100 or 48000 or 96000;

    public static int Parse(string? setting) => setting switch
    {
        "44100" => 44100,
        "48000" => 48000,
        "96000" => 96000,
        _ => 0,
    };

    public static GraphRateDecision Resolve(
        string? setting,
        int primarySampleRate,
        int timelineSampleRate,
        bool timelineHasClips,
        IReadOnlyList<GraphRateTarget> targets)
    {
        int requested = Parse(setting);

        if (timelineHasClips)
        {
            int timelineRate = timelineSampleRate > 0 ? timelineSampleRate : 48000;
            if (!IsSupported(timelineRate))
            {
                return new(
                    SampleRate: timelineRate,
                    TimelineLocked: true,
                    RequestedHonored: false,
                    Error: $"The timeline project uses {timelineRate} Hz, which the graph does " +
                           "not support. Convert the project to 44.1, 48 or 96 kHz before playing it.",
                    Note: null);
            }

            string? timelineNote = null;
            if (timelineRate != NetworkPcm.SampleRate &&
                targets.Any(target => target.IsNetwork && !target.IsFileRecorder))
            {
                timelineNote = $"The timeline project is {timelineRate} Hz but network outputs stream " +
                               $"at {NetworkPcm.SampleRate} Hz. Routing stays blocked until the network " +
                               "output is removed or the project uses a matching rate.";
            }
            else
            {
                var incompatible = targets.FirstOrDefault(target =>
                    !target.IsFileRecorder &&
                    !target.IsNetwork &&
                    target.PreferredSampleRate > 0 &&
                    target.PreferredSampleRate != timelineRate);
                if (!string.IsNullOrEmpty(incompatible.Title))
                {
                    timelineNote = $"The timeline project is {timelineRate} Hz but output " +
                                   $"'{incompatible.Title}' supports {incompatible.PreferredSampleRate} Hz. " +
                                   "Routing stays blocked until a matching output is available.";
                }
            }

            return new(
                SampleRate: timelineRate,
                TimelineLocked: true,
                RequestedHonored: requested == 0 || requested == timelineRate,
                Error: null,
                Note: timelineNote);
        }

        int candidate = requested > 0
            ? requested
            : primarySampleRate > 0
                ? primarySampleRate
                : 48000;

        var physicalRates = targets
            .Where(target => !target.IsFileRecorder && !target.IsNetwork)
            .Select(target => target.PreferredSampleRate)
            .Where(rate => rate > 0)
            .Distinct()
            .ToList();
        if (targets.Any(target => target.IsNetwork && !target.IsFileRecorder))
        {
            physicalRates.Add(NetworkPcm.SampleRate);
            physicalRates = physicalRates.Distinct().ToList();
        }

        if (physicalRates.Count > 1)
        {
            int fallback = PickFallback(physicalRates, primarySampleRate);
            if (!IsSupported(fallback))
            {
                return UnsupportedOutputs(physicalRates);
            }

            string rates = string.Join(
                " and ",
                physicalRates.OrderBy(rate => rate).Select(rate => $"{rate} Hz"));
            return new(
                SampleRate: fallback,
                TimelineLocked: false,
                RequestedHonored: requested == 0 || fallback == requested,
                Error: null,
                Note: $"The active outputs need different sample rates ({rates}); using " +
                      $"{fallback} Hz. Routing stays blocked until every active output accepts it.");
        }

        int rate = candidate;
        if (physicalRates.Count == 1 && rate != physicalRates[0])
        {
            rate = physicalRates[0];
        }

        if (!IsSupported(rate))
        {
            if (physicalRates.Count == 0)
            {
                return new(
                    SampleRate: 48000,
                    TimelineLocked: false,
                    RequestedHonored: false,
                    Error: null,
                    Note: $"The primary output reports {rate} Hz; using 48000 Hz.");
            }

            return UnsupportedOutputs(physicalRates);
        }

        string? note = requested > 0 && rate != requested
            ? $"Requested {requested} Hz; the active outputs keep the graph at {rate} Hz."
            : null;
        return new(
            SampleRate: rate,
            TimelineLocked: false,
            RequestedHonored: requested == 0 || rate == requested,
            Error: null,
            Note: note);
    }

    private static int PickFallback(IReadOnlyList<int> physicalRates, int primarySampleRate)
    {
        if (primarySampleRate > 0 &&
            physicalRates.Contains(primarySampleRate) &&
            IsSupported(primarySampleRate))
        {
            return primarySampleRate;
        }

        foreach (int rate in physicalRates)
        {
            if (IsSupported(rate))
            {
                return rate;
            }
        }

        return physicalRates[0];
    }

    private static GraphRateDecision UnsupportedOutputs(IReadOnlyList<int> physicalRates)
    {
        string rates = string.Join(
            " and ",
            physicalRates.OrderBy(rate => rate).Select(rate => $"{rate} Hz"));
        return new(
            SampleRate: 48000,
            TimelineLocked: false,
            RequestedHonored: false,
            Error: $"The active outputs use {rates}, but the graph supports 44.1, 48 or 96 kHz. " +
                   "Set the outputs to a supported rate, then apply the graph rate again.",
            Note: null);
    }
}
