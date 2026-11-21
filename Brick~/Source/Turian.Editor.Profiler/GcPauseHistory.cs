namespace Turian.Editor.Profiling;

/// <summary>A completed process GC suspension on the profiler's Stopwatch clock.</summary>
/// <param name="Start">Timestamp when the runtime began suspending managed execution.</param>
/// <param name="End">Timestamp when the runtime finished resuming managed execution.</param>
/// <param name="Generation">GC generation when one collection can be associated with the pause.</param>
readonly record struct GcPauseInterval(long Start, long End, int? Generation);

/// <summary>Correlates runtime suspension events and retains a bounded sequence of completed pauses.</summary>
sealed class GcPauseHistory
{
    readonly Lock gate = new();
    readonly GcPauseInterval[] pauses;
    long cutoff;
    long suspension = -1;
    long lastEnd;
    long latestCollectionStart;
    bool trackGeneration;
    uint? collection;
    int? generation;
    int next;
    int count;
    int version;

    /// <summary>Creates a history with a fixed retention limit.</summary>
    public GcPauseHistory(int capacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        pauses = new GcPauseInterval[capacity];
    }

    /// <summary>A change stamp for refreshing a viewer after delayed events arrive.</summary>
    public int Version => Volatile.Read(ref version);

    /// <summary>Starts a suspension and discards any unfinished predecessor.</summary>
    public void Suspend(long timestamp, uint reason)
    {
        lock (gate)
        {
            if (timestamp < cutoff || timestamp < lastEnd || timestamp < suspension)
            {
                return;
            }
            // CoreCLR uses 1 for GC and 6 for background GC preparation.
            suspension = reason is 1 or 6 ? timestamp : -1;
            trackGeneration = reason == 1;
            generation = null;
            collection = null;
            latestCollectionStart = -1;
        }
    }

    /// <summary>Associates a collection with the active suspension when the attribution is unambiguous.</summary>
    public void CollectionStarted(long timestamp, uint number, uint depth)
    {
        lock (gate)
        {
            if (suspension < 0 || timestamp < suspension || !trackGeneration || depth > 2)
            {
                return;
            }
            if (collection is { } known && (known != number || generation != (int)depth))
            {
                trackGeneration = false;
                generation = null;
                return;
            }
            collection = number;
            generation = (int)depth;
            latestCollectionStart = Math.Max(latestCollectionStart, timestamp);
        }
    }

    /// <summary>Publishes a complete positive interval when the execution engine resumes.</summary>
    public void Restarted(long timestamp)
    {
        lock (gate)
        {
            if (suspension < 0 || timestamp <= suspension)
            {
                return;
            }
            var attributedGeneration = latestCollectionStart <= timestamp ? generation : null;
            pauses[next] = new GcPauseInterval(suspension, timestamp, attributedGeneration);
            next = (next + 1) % pauses.Length;
            count = Math.Min(count + 1, pauses.Length);
            suspension = -1;
            lastEnd = timestamp;
            Interlocked.Increment(ref version);
        }
    }

    /// <summary>Returns retained pauses that overlap the given half-open interval.</summary>
    public GcPauseInterval[] Snapshot(long start = long.MinValue, long end = long.MaxValue)
    {
        if (end <= start)
        {
            return [];
        }

        lock (gate)
        {
            List<GcPauseInterval>? result = null;
            var oldest = (next + pauses.Length - count) % pauses.Length;
            for (var i = 0; i < count; i++)
            {
                var pause = pauses[(oldest + i) % pauses.Length];
                if (pause.Start < end && pause.End > start)
                {
                    (result ??= []).Add(pause);
                }
            }
            return result?.ToArray() ?? [];
        }
    }

    /// <summary>Discards an unfinished pause and ignores events older than the new capture boundary.</summary>
    public void ResetPending(long timestamp, bool clearHistory)
    {
        lock (gate)
        {
            cutoff = timestamp;
            suspension = -1;
            if (clearHistory)
            {
                next = count = 0;
                Interlocked.Increment(ref version);
            }
        }
    }
}
