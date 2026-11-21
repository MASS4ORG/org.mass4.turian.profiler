namespace Turian.Editor.Profiling.Tests;

/// <summary>Checks delayed GPU result retention, stale-result rejection, and trace export metadata.</summary>
public sealed class GpuProfileHistoryTests
{
    /// <summary>A completed submission can arrive after its CPU frame has already been published.</summary>
    [Fact]
    public void RetainsDelayedSubmissionForItsCapturedFrame()
    {
        var recorder = new CpuProfileRecorder { IsRecording = true, TrackGpu = true };
        var token = CaptureSubmission(recorder);
        var frame = Assert.Single(recorder.GetFrames());
        Complete(token);
        Complete(token);

        var captured = Assert.Single(recorder.Gpu.GetFrame(frame.Number));
        Assert.Equal(token.SubmissionId, captured.Submission.SubmissionId);
        Assert.Equal("World", Assert.Single(captured.Submission.Passes.ToArray()).Name);
    }

    /// <summary>Clearing capture invalidates delayed tokens even when recording is restarted.</summary>
    [Fact]
    public void ClearRejectsDelayedSubmissionFromStaleFrame()
    {
        var recorder = new CpuProfileRecorder { IsRecording = true, TrackGpu = true };
        var oldToken = CaptureSubmission(recorder);
        var oldNumber = Assert.Single(recorder.GetFrames()).Number;
        recorder.Clear();
        _ = CaptureSubmission(recorder);
        Complete(oldToken);

        var current = Assert.Single(recorder.GetFrames());
        Assert.Empty(recorder.Gpu.GetFrame(oldNumber));
        Assert.Empty(recorder.Gpu.GetFrame(current.Number));
    }

    /// <summary>Clearing during an active frame invalidates every GPU token from that frame.</summary>
    [Fact]
    public void ClearPreventsReissuingTokensForTheActiveFrame()
    {
        var recorder = new CpuProfileRecorder { IsRecording = true, TrackGpu = true };
        using var frame = recorder.BeginFrame();
        var token = Profiler.BeginGpuSubmission();
        Assert.True(token.IsActive);
        recorder.Clear();

        Assert.False(Profiler.BeginGpuSubmission().IsActive);
        Complete(token);
        Assert.Empty(recorder.Gpu.Snapshot());
    }

    /// <summary>GPU results outlive CPU ring rollover so a separately pinned CPU frame can still be exported.</summary>
    [Fact]
    public void RetainsGpuEntryAfterCpuFrameRollsOut()
    {
        var recorder = new CpuProfileRecorder(frameCapacity: 1) { IsRecording = true, TrackGpu = true };
        var pinnedToken = CaptureSubmission(recorder);
        var pinnedNumber = Assert.Single(recorder.GetFrames()).Number;
        Complete(pinnedToken);
        _ = CaptureSubmission(recorder);

        Assert.DoesNotContain(recorder.GetFrames(), frame => frame.Number == pinnedNumber);
        Assert.Equal(pinnedToken.SubmissionId, Assert.Single(recorder.Gpu.GetFrame(pinnedNumber)).Submission.SubmissionId);
    }

    /// <summary>Trace metadata retains GPU clock values without placing them on CPU trace tracks.</summary>
    [Fact]
    public void TraceExportsGpuSubmissionInSeparateUncalibratedMetadata()
    {
        var frame = new CpuProfileFrame(7, 100, 50, 0, 0, 0, 0, 0, 0, 0, []);
        GpuProfileEntry[] gpu = [new(7, Submission(9, GpuSubmissionStatus.Complete))];
        using var stream = new MemoryStream();

        CpuProfileTrace.Write(stream, [], [frame], TestContext.Current.CancellationToken,
            gpuSubmissions: gpu);

        stream.Position = 0;
        using var trace = JsonDocument.Parse(stream);
        var metadata = trace.RootElement.GetProperty("otherData");
        Assert.Contains("not calibrated", metadata.GetProperty("gpuClockDomain").GetString());
        var pass = Assert.Single(metadata.GetProperty("gpuSubmissions")[0].GetProperty("passes").EnumerateArray());
        Assert.Equal(0.25, pass.GetProperty("startMilliseconds").GetDouble());
        Assert.Equal(1.5, pass.GetProperty("durationMilliseconds").GetDouble());
        Assert.DoesNotContain(trace.RootElement.GetProperty("traceEvents").EnumerateArray(),
            static entry => entry.GetProperty("name").GetString() == "World");
    }

    static Profiler.GpuCapture CaptureSubmission(CpuProfileRecorder recorder)
    {
        using var frame = recorder.BeginFrame();
        var token = Profiler.BeginGpuSubmission();
        Assert.True(token.IsActive);
        return token;
    }

    static void Complete(Profiler.GpuCapture token)
    {
        var result = Submission(token.SubmissionId, GpuSubmissionStatus.Complete);
        token.Complete(result.Status, result.Passes, result.Memory);
    }

    static GpuSubmission Submission(long id, GpuSubmissionStatus status) => new(id, status,
        new GpuPassTiming[] { new("World", 0.25, 1.5) }, new GpuMemoryCounter[] { new("Textures", 4096) });
}
