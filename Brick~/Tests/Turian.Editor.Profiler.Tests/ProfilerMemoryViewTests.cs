namespace Turian.Editor.Profiling.Tests;

/// <summary>Checks the memory history projection and observed GC pause breakdown.</summary>
public sealed class ProfilerMemoryViewTests
{
    /// <summary>Managed heap history uses the estimated live bytes and selects its peak.</summary>
    [Fact]
    public void ManagedHeapHistorySelectsPeak()
    {
        CpuProfileFrame[] frames =
        [
            new(1, 0, 1, 0, 0, 0, 1024, 0, 0, 0, []),
            new(2, 1, 1, 0, 0, 0, 4096, 0, 0, 0, []),
            new(3, 2, 1, 0, 0, 0, 2048, 0, 0, 0, []),
        ];
        var history = new CpuFrameHistory();
        history.Update(frames, CpuHistoryMetric.ManagedHeap);
        Assert.Equal(1, history.PeakIndex);
        Assert.Equal(4f, history.Values[1]);
        Assert.Equal("KiB", history.Unit);
        Assert.True(float.IsNaN(history.Budget));
    }

    /// <summary>Only overlapping portions count, and unknown generations are unassigned.</summary>
    [Fact]
    public void ObservedPausesAreClippedAndGrouped()
    {
        GcPauseInterval[] pauses =
        [
            new(0, 15, 0), new(20, 30, 1), new(35, 45, 2), new(50, 80, null),
            new(80, 90, 0), new(5, 10, 0),
        ];
        var summary = GcPauseSummary.Create(pauses, 10, 80);
        Assert.Equal(new GcPauseSummary(5, 10, 10, 30, true), summary);
        Assert.False(GcPauseSummary.Create(pauses, 90, 100).HasSpans);
        Assert.False(GcPauseSummary.Create([], 10, 80).HasSpans);
    }
}
