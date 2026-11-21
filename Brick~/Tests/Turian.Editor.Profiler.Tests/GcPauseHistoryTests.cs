namespace Turian.Editor.Profiling.Tests;

/// <summary>Checks bounded GC correlation, frame filtering, and live runtime event delivery.</summary>
public sealed class GcPauseHistoryTests
{
    /// <summary>Retains complete suspensions and assigns generations only when the event sequence agrees.</summary>
    [Fact]
    public void CorrelatesSuspensionsAndHandlesAmbiguousGenerations()
    {
        var history = new GcPauseHistory(capacity: 2);
        history.Restarted(9);
        history.Suspend(10, 1);
        history.CollectionStarted(11, 7, 0);
        history.Restarted(20);
        history.Suspend(30, 1);
        history.CollectionStarted(31, 8, 2);
        history.CollectionStarted(32, 9, 1);
        history.Restarted(40);
        Assert.Equal([new(10, 20, 0), new(30, 40, null)], history.Snapshot());

        history.Suspend(50, 6);
        history.CollectionStarted(51, 10, 2);
        history.Restarted(60);
        history.Suspend(70, 5);
        history.Restarted(80);
        Assert.Equal([new(30, 40, null), new(50, 60, null)], history.Snapshot());
        Assert.Equal([new(50, 60, null)], history.Snapshot(40, 60));
        Assert.Equal(3, history.Version);
    }

    /// <summary>Capture boundaries ignore delayed events and preserve earlier completed intervals until cleared.</summary>
    [Fact]
    public void ResetPreventsPairsAcrossRecordingBoundaries()
    {
        var history = new GcPauseHistory();
        history.Suspend(10, 1);
        history.Restarted(20);
        history.Suspend(30, 1);
        history.ResetPending(35, clearHistory: false);
        history.Suspend(32, 1);
        history.Restarted(40);
        Assert.Equal([new(10, 20, null)], history.Snapshot());
        history.ResetPending(50, clearHistory: true);
        Assert.Empty(history.Snapshot());
    }

    /// <summary>Only collection starts observed within a completed suspension can assign its generation.</summary>
    [Fact]
    public void CollectionStartsOutsideCompletedSuspensionsLeaveGenerationUnassigned()
    {
        var history = new GcPauseHistory();
        history.Suspend(10, 1);
        history.CollectionStarted(30, 1, 2);
        history.Restarted(20);
        history.Suspend(21, 1);
        history.CollectionStarted(15, 2, 0);
        history.Restarted(40);

        Assert.Equal([new(10, 20, null), new(21, 40, null)], history.Snapshot());
        Assert.Empty(history.Snapshot(25, 25));
    }

    /// <summary>A small blocking collection arrives with a timestamp and its runtime generation.</summary>
    [Fact]
    public void ListenerObservesARealGenerationZeroPause()
    {
        using var capture = new StudioProfileCapture { TrackGcEvents = true, IsRecording = true };
        var before = Stopwatch.GetTimestamp();
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        Assert.True(SpinWait.SpinUntil(() => capture.GcPauses.Snapshot(before).Any(static pause => pause.Generation == 0),
            TimeSpan.FromSeconds(3)));
        capture.IsRecording = false;
        Assert.NotEmpty(capture.GcPauses.Snapshot(before));
    }
}
