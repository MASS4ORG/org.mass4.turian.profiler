using System.Text.Json;

namespace Turian.Editor.Profiling;

/// <summary>Writes completed Studio CPU frames using the Chrome trace event format.</summary>
static class CpuProfileTrace
{
    static readonly double microsecondsPerTick = 1_000_000d / Stopwatch.Frequency;

    /// <summary>Writes a complete trace beside its destination and publishes it without replacing an existing file.</summary>
    public static void Save(string path, CpuProfileFrame[] simulation, CpuProfileFrame[] viewport,
        CancellationToken ct, ReadOnlySpan<GcPauseInterval> gcPauses = default,
        ReadOnlySpan<CpuWorkInterval> simulationWork = default, ReadOnlySpan<CpuWorkInterval> viewportWork = default,
        ReadOnlySpan<GpuProfileEntry> gpuSubmissions = default, CpuProfileFrame[]? playerFrames = null,
        PlayerProfileSession? playerSession = null, long playerDroppedFrames = 0)
    {
        ct.ThrowIfCancellationRequested();
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                Write(stream, simulation, viewport, ct, gcPauses, simulationWork, viewportWork, gpuSubmissions,
                    playerFrames, playerSession, playerDroppedFrames);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        finally
        {
            if (created)
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>Writes both sources with a shared timestamp origin and a track per source.</summary>
    public static void Write(Stream stream, CpuProfileFrame[] simulation, CpuProfileFrame[] viewport,
        CancellationToken ct = default, ReadOnlySpan<GcPauseInterval> gcPauses = default,
        ReadOnlySpan<CpuWorkInterval> simulationWork = default, ReadOnlySpan<CpuWorkInterval> viewportWork = default,
        ReadOnlySpan<GpuProfileEntry> gpuSubmissions = default, CpuProfileFrame[]? playerFrames = null,
        PlayerProfileSession? playerSession = null, long playerDroppedFrames = 0)
    {
        playerFrames ??= [];
        var origin = Math.Min(simulation.FirstOrDefault()?.StartTimestamp ?? long.MaxValue,
            viewport.FirstOrDefault()?.StartTimestamp ?? long.MaxValue);
        origin = Math.Min(origin, playerFrames.FirstOrDefault()?.StartTimestamp ?? long.MaxValue);
        foreach (var pause in gcPauses)
        {
            origin = Math.Min(origin, pause.Start);
        }
        using var json = new Utf8JsonWriter(stream);
        json.WriteStartObject();
        json.WriteString("displayTimeUnit", "ms");
        json.WriteStartObject("otherData");
        json.WriteNumber("turianCpuProfileVersion", 1);
        json.WriteNumber("turianGpuProfileVersion", 1);
        json.WriteString("gpuClockDomain", "Vulkan queue timestamps; not calibrated or aligned with CPU Stopwatch time");
        json.WriteNumber("stopwatchFrequency", Stopwatch.Frequency);
        json.WriteNumber("originTicks", origin == long.MaxValue ? 0 : origin);
        if (playerSession is not null)
        {
            json.WriteStartObject("playerSession");
            json.WriteString("id", playerSession.Id);
            json.WriteNumber("processId", playerSession.ProcessId);
            json.WriteString("device", playerSession.Device);
            json.WriteString("build", playerSession.Build);
            json.WriteNumber("clockFrequency", playerSession.ClockFrequency);
            json.WriteNumber("droppedFrames", playerDroppedFrames);
            json.WriteString("clockDomain", "Player-relative time; rescaled to trace Stopwatch units");
            json.WriteStartArray("capabilities");
            foreach (var capability in playerSession.Capabilities)
            {
                json.WriteStringValue(capability);
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        WriteGpuSubmissions(json, gpuSubmissions, ct);
        json.WriteEndObject();
        json.WriteStartArray("traceEvents");
        WriteSource(json, "Play Simulation", 1, simulation, origin, ct);
        WriteSource(json, "Game Viewport", 2, viewport, origin, ct);
        WriteSource(json, "Development Player", 4, playerFrames, origin, ct, includeProcessCounters: false);
        WriteGcPauses(json, gcPauses, origin, ct);
        if (!simulationWork.IsEmpty || !viewportWork.IsEmpty)
        {
            var workerThreads = new HashSet<int>();
            WriteWork(json, 1, simulationWork, workerThreads, origin, ct);
            WriteWork(json, 2, viewportWork, workerThreads, origin, ct);
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    static void WriteGpuSubmissions(Utf8JsonWriter json, ReadOnlySpan<GpuProfileEntry> entries, CancellationToken ct)
    {
        json.WriteStartArray("gpuSubmissions");
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var submission = entry.Submission;
            json.WriteStartObject();
            json.WriteNumber("frame", entry.FrameNumber);
            json.WriteNumber("submission", submission.SubmissionId);
            json.WriteString("status", submission.Status.ToString());
            json.WriteString("clockOrigin", "submission-relative GPU timestamps; no CPU clock alignment");
            json.WriteStartArray("passes");
            foreach (var pass in submission.Passes.Span)
            {
                json.WriteStartObject();
                json.WriteString("name", pass.Name);
                json.WriteNumber("startMilliseconds", pass.StartMilliseconds);
                json.WriteNumber("durationMilliseconds", pass.DurationMilliseconds);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteStartArray("memory");
            foreach (var counter in submission.Memory.Span)
            {
                json.WriteStartObject();
                json.WriteString("name", counter.Name);
                json.WriteNumber("bytes", counter.Bytes);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    static void WriteSource(Utf8JsonWriter json, string source, int track, CpuProfileFrame[] frames, long origin,
        CancellationToken ct, bool includeProcessCounters = true)
    {
        if (frames.Length == 0)
        {
            return;
        }
        BeginEvent(json, "thread_name", "M", track);
        json.WriteStartObject("args");
        json.WriteString("name", source);
        json.WriteEndObject();
        json.WriteEndObject();

        foreach (var frame in frames)
        {
            ct.ThrowIfCancellationRequested();
            var offset = frame.StartTimestamp - origin;
            BeginInterval(json, source, track, offset, frame.DurationTicks);
            json.WriteStartObject("args");
            json.WriteNumber("frame", frame.Number);
            json.WriteNumber("durationTicks", frame.DurationTicks);
            json.WriteNumber("offsetTicks", offset);
            json.WriteNumber("droppedSamples", frame.DroppedSamples);
            json.WriteNumber("unfinishedSamples", frame.UnfinishedSamples);
            json.WriteNumber("threadAllocatedBytes", frame.AllocatedBytes);
            if (includeProcessCounters)
            {
                json.WriteNumber("processAllocatedBytesEstimate", frame.ProcessAllocatedBytesEstimate);
                json.WriteNumber("processGcPauseMicroseconds", frame.GcPause.TotalMicroseconds);
            }
            json.WriteNumber("managedBytes", frame.ManagedBytes);
            json.WriteNumber("gen0Collections", frame.Gen0Collections);
            json.WriteNumber("gen1Collections", frame.Gen1Collections);
            json.WriteNumber("gen2Collections", frame.Gen2Collections);
            json.WriteBoolean("hasMarkerAllocations", frame.HasMarkerAllocations);
            json.WriteEndObject();
            json.WriteEndObject();

            var samples = frame.Samples.Span;
            for (var i = 0; i < samples.Length; i++)
            {
                var sample = samples[i];
                BeginInterval(json, sample.Name, track, offset + sample.StartTicks, sample.DurationTicks);
                json.WriteStartObject("args");
                json.WriteNumber("frame", frame.Number);
                json.WriteNumber("sample", i);
                json.WriteNumber("parent", sample.ParentIndex);
                json.WriteNumber("startTicks", sample.StartTicks);
                json.WriteNumber("durationTicks", sample.DurationTicks);
                if (frame.HasMarkerAllocations)
                {
                    json.WriteNumber("threadAllocatedBytes", sample.AllocatedBytes);
                }
                json.WriteEndObject();
                json.WriteEndObject();
            }
        }
    }

    static void WriteGcPauses(Utf8JsonWriter json, ReadOnlySpan<GcPauseInterval> pauses, long origin,
        CancellationToken ct)
    {
        if (pauses.IsEmpty)
        {
            return;
        }
        const int track = 3;
        BeginEvent(json, "thread_name", "M", track);
        json.WriteStartObject("args");
        json.WriteString("name", ".NET GC Suspensions");
        json.WriteEndObject();
        json.WriteEndObject();
        foreach (var pause in pauses)
        {
            ct.ThrowIfCancellationRequested();
            var start = pause.Start - origin;
            var duration = pause.End - pause.Start;
            BeginInterval(json, "GC Suspension", track, start, duration, "dotnet.gc");
            json.WriteStartObject("args");
            json.WriteNumber("startTicks", start);
            json.WriteNumber("durationTicks", duration);
            if (pause.Generation is { } generation)
            {
                json.WriteNumber("generation", generation);
            }
            json.WriteEndObject();
            json.WriteEndObject();
        }
    }

    static void WriteWork(Utf8JsonWriter json, int source, ReadOnlySpan<CpuWorkInterval> intervals,
        HashSet<int> workerThreads, long origin, CancellationToken ct)
    {
        foreach (var work in intervals)
        {
            ct.ThrowIfCancellationRequested();
            var track = work.ThreadId + 3L;
            if (workerThreads.Add(work.ThreadId))
            {
                BeginEvent(json, "thread_name", "M", track);
                json.WriteStartObject("args");
                json.WriteString("name", $"Worker {work.ThreadId}");
                json.WriteEndObject();
                json.WriteEndObject();
            }
            BeginInterval(json, work.Name, track, work.StartedAt - origin, work.EndedAt - work.StartedAt,
                "turian.worker");
            json.WriteStartObject("args");
            json.WriteNumber("sourceTrack", source);
            json.WriteNumber("sourceFrame", work.FrameNumber);
            json.WriteNumber("sourceSample", work.ParentSampleIndex);
            json.WriteNumber("scheduledTicks", work.ScheduledAt - origin);
            json.WriteNumber("queueTicks", work.StartedAt - work.ScheduledAt);
            json.WriteNumber("managedThreadId", work.ThreadId);
            json.WriteEndObject();
            json.WriteEndObject();
        }
    }

    static void BeginInterval(Utf8JsonWriter json, string name, long track, long start, long duration,
        string category = "turian.cpu")
    {
        BeginEvent(json, name, "X", track);
        json.WriteString("cat", category);
        json.WriteNumber("ts", start * microsecondsPerTick);
        json.WriteNumber("dur", duration * microsecondsPerTick);
    }

    static void BeginEvent(Utf8JsonWriter json, string name, string phase, long track)
    {
        json.WriteStartObject();
        json.WriteString("name", name);
        json.WriteString("ph", phase);
        json.WriteNumber("pid", 1);
        json.WriteNumber("tid", track);
    }
}
