namespace Turian.Editor.Profiling;

/// <summary>Observed GC suspension ticks within a selected frame, grouped by attributed generation.</summary>
readonly record struct GcPauseSummary(long Gen0, long Gen1, long Gen2, long Unassigned, bool HasSpans)
{
    /// <summary>Clips the retained suspension snapshot to a half-open frame interval and groups its durations.</summary>
    public static GcPauseSummary Create(ReadOnlySpan<GcPauseInterval> pauses, long start, long end)
    {
        long gen0 = 0, gen1 = 0, gen2 = 0, unassigned = 0;
        var hasSpans = false;
        foreach (var pause in pauses)
        {
            var duration = Math.Min(end, pause.End) - Math.Max(start, pause.Start);
            if (duration <= 0)
            {
                continue;
            }
            hasSpans = true;
            switch (pause.Generation)
            {
                case 0: gen0 += duration; break;
                case 1: gen1 += duration; break;
                case 2: gen2 += duration; break;
                default: unassigned += duration; break;
            }
        }
        return new GcPauseSummary(gen0, gen1, gen2, unassigned, hasSpans);
    }
}
