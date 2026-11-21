namespace Turian.Editor.Profiling.Tests;

/// <summary>Checks bounded recording, scope lifetime, and thread-local profiler activation.</summary>
public sealed class CpuProfileRecorderTests
{
    /// <summary>Allocation attribution follows the frame setting and preserves nested call totals.</summary>
    [Fact]
    public void MarkerAllocationsAreOptInForEachFrame()
    {
        var recorder = new CpuProfileRecorder { IsRecording = true, TrackMarkerAllocations = true };
        using (recorder.BeginFrame())
        using (Profiler.Sample("Outer"))
        {
            GC.KeepAlive(new byte[256]);
            using (Profiler.Sample("Inner"))
            {
                recorder.TrackMarkerAllocations = false;
                GC.KeepAlive(new byte[1024]);
            }
        }

        using (recorder.BeginFrame())
        using (Profiler.Sample("No attribution"))
        {
            GC.KeepAlive(new byte[512]);
        }

        var frames = recorder.GetFrames();
        Assert.Equal(2, frames.Length);
        var measured = frames[0];
        var markers = measured.Samples.Span;
        Assert.True(measured.HasMarkerAllocations);
        Assert.True(markers[1].AllocatedBytes >= 1024);
        Assert.True(markers[0].AllocatedBytes - markers[1].AllocatedBytes >= 256);
        Assert.True(measured.AllocatedBytes >= markers[0].AllocatedBytes);
        Assert.True(measured.GcPause >= TimeSpan.Zero);
        Assert.False(frames[1].HasMarkerAllocations);
        Assert.Equal(0, Assert.Single(frames[1].Samples.ToArray()).AllocatedBytes);
        Assert.True(frames[1].AllocatedBytes >= 512);
    }

    /// <summary>Inactive markers leave the thread's allocation counter unchanged.</summary>
    [Fact]
    public void DisabledRecorderProducesNoFrameAndSampleIsAllocationFree()
    {
        var recorder = new CpuProfileRecorder();
        Assert.False(Profiler.IsRecording);
        using (Profiler.Sample("ignored")) { }
        using (recorder.BeginFrame()) { }
        Assert.Empty(recorder.GetFrames());

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            using var sample = Profiler.Sample("disabled");
        }
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    /// <summary>Exception unwinding preserves nested samples and publishes the frame.</summary>
    [Fact]
    public void PublishesNestedSamplesAndClosesScopesDuringExceptionUnwind()
    {
        var recorder = new CpuProfileRecorder { IsRecording = true };
        try
        {
            using var frame = recorder.BeginFrame();
            Assert.True(Profiler.IsRecording);
            using (recorder.BeginFrame()) { }
            using var outer = Profiler.Sample("outer");
            using var inner = Profiler.Sample("inner");
            throw new InvalidOperationException();
        }
        catch (InvalidOperationException) { }

        var snapshot = Assert.Single(recorder.GetFrames());
        var samples = snapshot.Samples.ToArray();
        Assert.Equal("outer", samples[0].Name);
        Assert.Equal(-1, samples[0].ParentIndex);
        Assert.Equal("inner", samples[1].Name);
        Assert.Equal(0, samples[1].ParentIndex);
        Assert.All(samples, static sample => Assert.True(sample.DurationTicks >= 0));
        Assert.Equal(0, snapshot.DroppedSamples);
    }

    /// <summary>Over-budget markers are counted and older frames roll out in order.</summary>
    [Fact]
    public void BoundedSamplesDropAndHistoryKeepsNewestFramesInOrder()
    {
        var recorder = new CpuProfileRecorder(frameCapacity: 2, sampleCapacity: 1) { IsRecording = true };
        for (var i = 0; i < 3; i++)
        {
            using var frame = recorder.BeginFrame();
            using (Profiler.Sample("kept"))
            using (Profiler.Sample("dropped")) { }
        }

        var frames = recorder.GetFrames();
        Assert.Equal(new long[] { 2, 3 }, frames.Select(static frame => frame.Number));
        Assert.All(frames, static frame =>
        {
            Assert.Equal(1, frame.DroppedSamples);
            Assert.Equal("kept", Assert.Single(frame.Samples.ToArray()).Name);
        });
        recorder.Clear();
        Assert.Empty(recorder.GetFrames());
    }

    /// <summary>Old or misordered scope tokens cannot close another valid sample.</summary>
    [Fact]
    public void DuplicateAndMisorderedDisposalDoNotCorruptParentage()
    {
        var recorder = new CpuProfileRecorder { IsRecording = true };
        var frame = recorder.BeginFrame();
        var outer = Profiler.Sample("outer");
        var inner = Profiler.Sample("inner");
        outer.Dispose();
        inner.Dispose();
        outer.Dispose();
        frame.Dispose();
        frame.Dispose();

        var samples = Assert.Single(recorder.GetFrames()).Samples.ToArray();
        Assert.Equal(0, samples[1].ParentIndex);
        Assert.True(samples[0].DurationTicks >= samples[1].DurationTicks);

        using (recorder.BeginFrame())
        {
            outer.Dispose();
            using (Profiler.Sample("new")) { }
        }
        var current = recorder.GetFrames()[1].Samples.Span[0];
        Assert.Equal("new", current.Name);
        Assert.Equal(-1, current.ParentIndex);
    }

    /// <summary>A frame captures only its owning thread and can stop admitting scopes before it closes.</summary>
    [Fact]
    public void SamplesAreIsolatedByThreadAndRecordingCanBeDisabledMidFrame()
    {
        var recorder = new CpuProfileRecorder { IsRecording = true };
        using (recorder.BeginFrame())
        {
            using (Profiler.Sample("owner"))
            {
                var thread = new Thread(static () => { using var otherThread = Profiler.Sample("other"); });
                thread.Start();
                thread.Join();
            }
            recorder.IsRecording = false;
            using var disabled = Profiler.Sample("disabled");
        }

        var samples = Assert.Single(recorder.GetFrames()).Samples.ToArray();
        Assert.Equal(new[] { "owner" }, samples.Select(static sample => sample.Name));
    }

    /// <summary>Unfinished and missing markers have explicit accounting and the next frame starts clean.</summary>
    [Fact]
    public void AccountsForUnfinishedAndInvalidSamples()
    {
        var recorder = new CpuProfileRecorder { IsRecording = true };
        Profiler.SampleScope unfinished;
        using (recorder.BeginFrame())
        {
            unfinished = Profiler.Sample("Unclosed");
            using var invalid = Profiler.Sample("");
        }
        var captured = Assert.Single(recorder.GetFrames());
        Assert.Equal(1, captured.UnfinishedSamples);
        Assert.Equal(1, captured.DroppedSamples);
        Assert.Equal("Unclosed", captured.Samples.Span[0].Name);

        using (recorder.BeginFrame())
        {
            unfinished.Dispose();
            using var sample = Profiler.Sample("Next");
        }
        Assert.Equal(0, recorder.GetFrames()[1].UnfinishedSamples);
    }
}
