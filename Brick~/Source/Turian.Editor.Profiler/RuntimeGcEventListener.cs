using System.Diagnostics.Tracing;

namespace Turian.Editor.Profiling;

/// <summary>Collects GC suspension events from the in-process runtime provider while enabled.</summary>
sealed class RuntimeGcEventListener(GcPauseHistory history) : EventListener
{
    const string ProviderName = "Microsoft-Windows-DotNETRuntime";
    const EventKeywords GcKeyword = (EventKeywords)1;
    readonly (long Stopwatch, long Utc) anchor = CaptureClockAnchor();

    /// <summary>Subscribes at informational level, which excludes verbose allocation tick events.</summary>
    public void Start()
    {
        foreach (var source in EventSource.GetSources())
        {
            if (source.Name == ProviderName)
            {
                EnableEvents(source, EventLevel.Informational, GcKeyword);
            }
        }
    }

    /// <inheritdoc />
    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventSource.Name != ProviderName || eventData.EventId is not (1 or 3 or 9))
        {
            return;
        }
        // Runtime callbacks can arrive after a pause. Use the original event timestamp on the capture clock.
        var elapsed = (eventData.TimeStamp.Ticks - anchor.Utc) * (Stopwatch.Frequency / (double)TimeSpan.TicksPerSecond);
        var timestamp = anchor.Stopwatch + (long)elapsed;
        switch (eventData.EventId)
        {
            case 1 when eventData.Payload is { Count: >= 2 } start
                && Unsigned(start[0]) is { } number && Unsigned(start[1]) is { } depth:
                history.CollectionStarted(timestamp, number, depth);
                break;
            case 3:
                history.Restarted(timestamp);
                break;
            case 9 when eventData.Payload is { Count: >= 1 } suspend && Unsigned(suspend[0]) is { } reason:
                history.Suspend(timestamp, reason);
                break;
        }
    }

    static (long Stopwatch, long Utc) CaptureClockAnchor()
    {
        var before = Stopwatch.GetTimestamp();
        var utc = DateTime.UtcNow.Ticks;
        var after = Stopwatch.GetTimestamp();
        return (before + (after - before) / 2, utc);
    }

    static uint? Unsigned(object? value) => value switch
    {
        uint number => number,
        int number when number >= 0 => (uint)number,
        ushort number => number,
        _ => null,
    };
}
