namespace Turian.Editor.Profiling.Tests;

/// <summary>Verifies clock conversion, session boundaries and export for Development player captures.</summary>
public sealed class PlayerProfileSourceTests
{
    /// <summary>Clear skips previously received frames and a restarted player gets a new clock origin.</summary>
    [Fact]
    public void ClearsRetainedFramesAndResetsTheClockForANewSession()
    {
        var source = new PlayerProfileSource();
        var session = NewSession();
        source.AcceptResponse(Batch(session, 4, Frame(5, 7000)));
        var initial = source.GetSnapshot();
        var frame = Assert.Single(initial.Frames);
        Assert.Equal(0, frame.StartTimestamp);
        Assert.Equal(Stopwatch.Frequency / 10, frame.DurationTicks);
        Assert.Equal(Stopwatch.Frequency / 100, frame.Samples.Span[0].StartTicks);
        Assert.Equal(4, initial.DroppedFrames);

        source.Clear();
        source.AcceptResponse(Batch(session, 0, Frame(5, 7000), Frame(6, 7100)));
        var cleared = source.GetSnapshot();
        frame = Assert.Single(cleared.Frames);
        Assert.Equal(6, frame.Number);
        Assert.Equal(Stopwatch.Frequency / 10, frame.StartTimestamp);
        Assert.Equal(0, cleared.DroppedFrames);

        var restarted = NewSession();
        source.AcceptResponse(Batch(restarted, 0, Frame(1, 4000)));
        var reset = source.GetSnapshot();
        Assert.Equal(restarted, reset.Session);
        frame = Assert.Single(reset.Frames);
        Assert.Equal(1, frame.Number);
        Assert.Equal(0, frame.StartTimestamp);
    }

    /// <summary>The player trace carries its own clock and exposes the counters the player recorded.</summary>
    [Fact]
    public void SavesPlayerMetadataAndSamplesOnTheirOwnTrack()
    {
        var source = new PlayerProfileSource();
        var session = NewSession();
        source.AcceptResponse(Batch(session, 2, Frame(3, 7000)));
        var snapshot = source.GetSnapshot();

        using var stream = new MemoryStream();
        CpuProfileTrace.Write(stream, [], [], TestContext.Current.CancellationToken, playerFrames: snapshot.Frames, playerSession: snapshot.Session,
            playerDroppedFrames: snapshot.DroppedFrames);
        using var document = JsonDocument.Parse(stream.ToArray());
        var root = document.RootElement;
        var metadata = root.GetProperty("otherData").GetProperty("playerSession");
        Assert.Equal(session.Id, metadata.GetProperty("id").GetGuid());
        Assert.Equal(session.ClockFrequency, metadata.GetProperty("clockFrequency").GetInt64());
        Assert.Equal(2, metadata.GetProperty("droppedFrames").GetInt64());
        var events = root.GetProperty("traceEvents").EnumerateArray().ToArray();
        var frame = Assert.Single(events, static entry =>
            entry.GetProperty("name").GetString() == "Development Player");
        var counters = frame.GetProperty("args");
        Assert.Equal(128, counters.GetProperty("threadAllocatedBytes").GetInt64());
        Assert.False(counters.TryGetProperty("processGcPauseMicroseconds", out _));
        Assert.Contains(events, static entry => entry.GetProperty("name").GetString() == "Scene Tick");
    }

    static PlayerProfileSession NewSession() =>
        new(Guid.NewGuid(), 42, "Test / X64", "Game 1 / Engine 2", 1000, ["cpu", "managed-frame-counters"]);

    static PlayerProfileResponse Batch(PlayerProfileSession session, long dropped, params PlayerProfileFrame[] frames) =>
        new(PlayerProfileProtocol.Version, session, null, dropped, frames);

    static PlayerProfileFrame Frame(long number, long start) =>
        new(number, start, 100, 0, 0, 128, 2048, 0, 0, 0, [new("Scene Tick", -1, 10, 60)]);
}
