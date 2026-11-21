namespace Turian.Editor.Profiling;

/// <summary>Projects one frame into timeline depths and per-call self times.</summary>
sealed class CpuFrameAnalysis
{
    readonly long[] selfTicks;
    readonly long[] selfAllocated;
    readonly int[] depths;

    /// <summary>Builds the hierarchy once for a selected frame.</summary>
    public CpuFrameAnalysis(CpuProfileFrame frame)
    {
        Frame = frame;
        var samples = frame.Samples.Span;
        selfTicks = new long[samples.Length];
        selfAllocated = frame.HasMarkerAllocations ? new long[samples.Length] : [];
        depths = new int[samples.Length];

        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            var parent = sample.ParentIndex;
            selfTicks[i] = sample.DurationTicks;
            if (parent >= 0)
            {
                depths[i] = depths[parent] + 1;
                selfTicks[parent] = Math.Max(0, selfTicks[parent] - sample.DurationTicks);
            }
            DepthCount = Math.Max(DepthCount, depths[i] + 1);
        }
        for (var i = 0; i < selfAllocated.Length; i++)
        {
            var sample = samples[i];
            selfAllocated[i] = sample.AllocatedBytes;
            if (sample.ParentIndex >= 0)
            {
                ref var parent = ref selfAllocated[sample.ParentIndex];
                parent = Math.Max(0, parent - sample.AllocatedBytes);
            }
        }
    }

    /// <summary>The captured frame backing this analysis.</summary>
    public CpuProfileFrame Frame { get; }

    /// <summary>The number of nesting rows needed by the timeline.</summary>
    public int DepthCount { get; }

    /// <summary>Returns the zero-based depth of a sample.</summary>
    public int Depth(int index) => depths[index];

    /// <summary>Returns time spent outside the sample's recorded children.</summary>
    public long SelfTicks(int index) => selfTicks[index];

    /// <summary>Returns thread allocation bytes outside the sample's recorded children.</summary>
    public long SelfAllocated(int index) => selfAllocated.Length > 0 ? selfAllocated[index] : 0;

    /// <summary>Converts CPU clock ticks into milliseconds.</summary>
    public static double Milliseconds(long ticks) => ticks * (1000d / Stopwatch.Frequency);
}
