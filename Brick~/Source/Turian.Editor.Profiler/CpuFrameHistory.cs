namespace Turian.Editor.Profiling;

/// <summary>Projects retained frames onto one history chart and identifies its peak frame.</summary>
sealed class CpuFrameHistory
{
    const float CpuBudgetMs = 1000f / 60f;
    float[] values = [];

    /// <summary>Values in frame order, suitable for rendering the history strip.</summary>
    public ReadOnlySpan<float> Values => values;

    /// <summary>Upper chart bound in the displayed unit.</summary>
    public float Maximum { get; private set; }

    /// <summary>The CPU frame budget in milliseconds, or NaN when the history uses a different measure.</summary>
    public float Budget { get; private set; }

    /// <summary>The displayed unit for this projection.</summary>
    public string Unit { get; private set; } = "ms";

    /// <summary>Index of the earliest maximum, or -1 when no frames exist.</summary>
    public int PeakIndex { get; private set; } = -1;

    /// <summary>Refreshes the history from a bounded sequence of frames.</summary>
    public void Update(ReadOnlySpan<CpuProfileFrame> frames, CpuHistoryMetric metric)
    {
        Budget = metric == CpuHistoryMetric.CpuTime ? CpuBudgetMs : float.NaN;
        Unit = metric is CpuHistoryMetric.ThreadAllocated or CpuHistoryMetric.ProcessAllocated
            or CpuHistoryMetric.ManagedHeap ? "KiB" : "ms";
        if (values.Length != frames.Length)
        {
            values = new float[frames.Length];
        }

        var best = double.NegativeInfinity;
        PeakIndex = -1;
        for (var index = 0; index < frames.Length; index++)
        {
            var frame = frames[index];
            var value = metric switch
            {
                CpuHistoryMetric.CpuTime => CpuFrameAnalysis.Milliseconds(frame.DurationTicks),
                CpuHistoryMetric.ThreadAllocated => frame.AllocatedBytes / 1024d,
                CpuHistoryMetric.ProcessAllocated => frame.ProcessAllocatedBytesEstimate / 1024d,
                CpuHistoryMetric.GcPauses => frame.GcPause.TotalMilliseconds,
                CpuHistoryMetric.ManagedHeap => frame.ManagedBytes / 1024d,
                _ => throw new ArgumentOutOfRangeException(nameof(metric)),
            };
            values[index] = (float)value;
            if (value > best)
            {
                best = value;
                PeakIndex = index;
            }
        }
        Maximum = best > 0d ? (float)best : 1f;
    }
}

/// <summary>Measured values that can be shown in the frame history.</summary>
enum CpuHistoryMetric
{
    /// <summary>Elapsed frame time in milliseconds.</summary>
    CpuTime,
    /// <summary>Captured-thread allocation in kibibytes.</summary>
    ThreadAllocated,
    /// <summary>Estimated allocation across the process in kibibytes.</summary>
    ProcessAllocated,
    /// <summary>Process GC pause counter delta in milliseconds.</summary>
    GcPauses,
    /// <summary>Estimated live managed heap in kibibytes.</summary>
    ManagedHeap,
}
