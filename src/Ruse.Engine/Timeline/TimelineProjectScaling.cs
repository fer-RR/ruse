namespace Ruse.App.Audio;

/// <summary>
/// Rescales timeline metadata when the graph rate changes while the project has
/// no clips. Clip audio must be converted by the caller; projects that already
/// contain clips are rejected so sample positions are never reinterpreted.
/// </summary>
public static class TimelineProjectScaling
{
    public static bool TryRescale(TimelineProject project, int oldRate, int newRate)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (oldRate <= 0 || newRate <= 0 || oldRate == newRate)
        {
            return false;
        }

        project.Tracks ??= new();
        project.Markers ??= new();
        project.Tracks.RemoveAll(track => track == null);
        project.Markers.RemoveAll(marker => marker == null);
        foreach (var track in project.Tracks)
        {
            track.Clips ??= new();
            track.Automation ??= new();
            track.Clips.RemoveAll(clip => clip == null);
            track.Automation.RemoveAll(lane => lane == null);
            foreach (var lane in track.Automation)
            {
                lane.Points ??= new();
                lane.Points.RemoveAll(point => point == null);
            }
        }

        if (project.Tracks.Any(track => track.Clips.Count > 0))
        {
            return false;
        }

        double scale = (double)newRate / oldRate;
        long ScaleSample(long sample) =>
            sample < 0
                ? sample
                : (long)Math.Round(sample * scale, MidpointRounding.AwayFromZero);

        project.LoopStartSample = ScaleSample(project.LoopStartSample);
        project.LoopEndSample = ScaleSample(project.LoopEndSample);
        foreach (var marker in project.Markers)
        {
            marker.StartSample = Math.Max(0, ScaleSample(marker.StartSample));
            marker.EndSample = marker.EndSample >= 0
                ? ScaleSample(marker.EndSample)
                : -1;
        }

        foreach (var track in project.Tracks)
        {
            foreach (var lane in track.Automation)
            {
                foreach (var point in lane.Points)
                {
                    point.Sample = Math.Max(0, ScaleSample(point.Sample));
                }
            }
        }

        project.SampleRate = newRate;
        return true;
    }
}
