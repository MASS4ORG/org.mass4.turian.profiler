namespace Turian.Editor.Profiling;

/// <summary>Verifies bounded worker capture and correlation through engine entry points.</summary>
public sealed class CpuWorkHistoryTests
{
    /// <summary>A worker that starts late retains the frame and parent marker that scheduled it.</summary>
    [Fact]
    public async Task WorkerCanStartAfterItsFrameEnds()
    {
        var recorder = new CpuProfileRecorder { IsRecording = true };
        Profiler.ScheduledWork work;
        using (recorder.BeginFrame())
        using (Profiler.Sample("Schedule"))
        {
            work = Profiler.ScheduleWork("Job");
        }
        using (recorder.BeginFrame()) { }
        var frames = recorder.GetFrames();

        var workerThread = await Task.Run(() =>
        {
            using var interval = work.Begin();
            return Environment.CurrentManagedThreadId;
        }, TestContext.Current.CancellationToken);

        var interval = Assert.Single(recorder.Work.Snapshot(frames[0].Number));
        Assert.Empty(recorder.Work.Snapshot(frames[1].Number));
        Assert.Equal("Job", interval.Name);
        Assert.Equal(0, interval.ParentSampleIndex);
        Assert.Equal(workerThread, interval.ThreadId);
        var frame = frames[0];
        Assert.InRange(interval.ScheduledAt, frame.StartTimestamp, frame.StartTimestamp + frame.DurationTicks);
        Assert.True(interval.StartedAt >= frames[1].StartTimestamp + frames[1].DurationTicks);
        Assert.True(interval.EndedAt >= interval.StartedAt);
    }

    /// <summary>Runtime asset loading records the task that actually visits the database.</summary>
    [Fact]
    public async Task RuntimeAssetLoadRecordsItsWorker()
    {
        var recorder = new CpuProfileRecorder { IsRecording = true };
        var loader = new RuntimeAssetLoader(new AssetDatabase());
        Task<Asset?> load;
        using (recorder.BeginFrame())
        using (Profiler.Sample("Load scene"))
        {
            load = loader.LoadAsync<Asset>(Guid.NewGuid());
        }
        Assert.Null(await load.WaitAsync(TestContext.Current.CancellationToken));
        var frame = Assert.Single(recorder.GetFrames());
        var interval = Assert.Single(recorder.Work.Snapshot(frame.Number));
        Assert.Equal("Load Asset", interval.Name);
        Assert.Equal(0, interval.ParentSampleIndex);
        Assert.True(interval.StartedAt >= interval.ScheduledAt);
    }

    /// <summary>Evicted, stopped and cleared tokens cannot publish an interval.</summary>
    [Fact]
    public void InvalidatedWorkCannotPublish()
    {
        var history = new CpuWorkHistory(capacity: 1);
        Assert.Equal(0, history.Schedule(1, -1, "Disabled"));
        Assert.False(history.TryBegin(0));
        history.Complete(0);
        history.SetRecording(true);
        var old = history.Schedule(1, -1, "Evicted while running");
        Assert.True(history.TryBegin(old));
        Assert.False(history.TryBegin(old));
        var current = history.Schedule(2, -1, "Replacement");
        history.Complete(old);
        Assert.Empty(history.Snapshot());
        Assert.True(history.TryBegin(current));
        history.Complete(current);
        history.Complete(current);
        Assert.Equal("Replacement", Assert.Single(history.Snapshot()).Name);
        Assert.Empty(history.Snapshot(1));

        var pending = history.Schedule(3, -1, "Canceled on stop");
        history.SetRecording(false);
        history.SetRecording(true);
        Assert.False(history.TryBegin(pending));
        var running = history.Schedule(4, -1, "Canceled on clear");
        Assert.True(history.TryBegin(running));
        history.Clear();
        history.Complete(running);
        Assert.Empty(history.Snapshot());
    }
}
