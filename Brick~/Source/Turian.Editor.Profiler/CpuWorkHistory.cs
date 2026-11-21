namespace Turian.Editor.Profiling;

/// <summary>A completed worker operation on the same clock as its scheduling frame.</summary>
/// <param name="FrameNumber">Frame that scheduled the operation.</param>
/// <param name="ParentSampleIndex">Scheduling marker index, or -1 when none was open.</param>
/// <param name="Name">Operation name.</param>
/// <param name="ScheduledAt">Timestamp when the operation was queued.</param>
/// <param name="StartedAt">Timestamp when the worker began.</param>
/// <param name="EndedAt">Timestamp when the worker finished.</param>
/// <param name="ThreadId">Managed execution thread identity.</param>
readonly record struct CpuWorkInterval(long FrameNumber, int ParentSampleIndex, string Name,
    long ScheduledAt, long StartedAt, long EndedAt, int ThreadId);

/// <summary>Keeps worker intervals bounded independently of completed immutable frame snapshots.</summary>
sealed class CpuWorkHistory
{
    readonly Lock gate = new();
    readonly Entry[] entries;
    long lastToken;
    int version;
    bool enabled;

    /// <summary>Creates the bounded queue of scheduled, running and completed operations.</summary>
    public CpuWorkHistory(int capacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        entries = new Entry[capacity];
    }

    /// <summary>A change stamp for viewers when retained completed intervals change.</summary>
    public int Version => Volatile.Read(ref version);

    /// <summary>Controls scheduling and cancels unpublished operations when recording stops.</summary>
    public void SetRecording(bool value)
    {
        lock (gate)
        {
            enabled = value;
            if (enabled)
            {
                return;
            }
            for (var index = 0; index < entries.Length; index++)
            {
                if (entries[index].State != WorkState.Completed)
                {
                    entries[index] = default;
                }
            }
        }
    }

    /// <summary>Captures the scheduling frame and returns a token, or zero when inactive.</summary>
    public long Schedule(long frameNumber, int parentSampleIndex, string name)
    {
        lock (gate)
        {
            if (!enabled || string.IsNullOrEmpty(name))
            {
                return 0;
            }
            var token = ++lastToken;
            ref var entry = ref Slot(token);
            if (entry.State == WorkState.Completed)
            {
                Interlocked.Increment(ref version);
            }
            entry = new Entry
            {
                Token = token,
                State = WorkState.Scheduled,
                Interval = new CpuWorkInterval(frameNumber, parentSampleIndex, name, Stopwatch.GetTimestamp(), 0, 0, 0),
            };
            return token;
        }
    }

    /// <summary>Starts one pending operation on the current worker.</summary>
    public bool TryBegin(long token)
    {
        if (token <= 0)
        {
            return false;
        }
        lock (gate)
        {
            ref var entry = ref Slot(token);
            if (entry.Token != token || entry.State != WorkState.Scheduled)
            {
                return false;
            }
            entry.State = WorkState.Running;
            entry.Interval = entry.Interval with
            {
                StartedAt = Stopwatch.GetTimestamp(),
                ThreadId = Environment.CurrentManagedThreadId,
            };
            return true;
        }
    }

    /// <summary>Publishes a completed interval from the same worker that started it.</summary>
    public void Complete(long token)
    {
        if (token <= 0)
        {
            return;
        }
        lock (gate)
        {
            ref var entry = ref Slot(token);
            if (entry.Token != token || entry.State != WorkState.Running
                || entry.Interval.ThreadId != Environment.CurrentManagedThreadId)
            {
                return;
            }
            entry.Interval = entry.Interval with { EndedAt = Stopwatch.GetTimestamp() };
            entry.State = WorkState.Completed;
            Interlocked.Increment(ref version);
        }
    }

    /// <summary>Returns completed work in scheduling order, optionally for a specific frame.</summary>
    public CpuWorkInterval[] Snapshot(long? frameNumber = null)
    {
        lock (gate)
        {
            List<CpuWorkInterval>? result = null;
            var oldest = Math.Max(1, lastToken - entries.Length + 1);
            for (var token = oldest; token <= lastToken; token++)
            {
                ref var entry = ref Slot(token);
                if (entry.Token == token && entry.State == WorkState.Completed
                    && (frameNumber is null || entry.Interval.FrameNumber == frameNumber))
                {
                    (result ??= []).Add(entry.Interval);
                }
            }
            return result?.ToArray() ?? [];
        }
    }

    /// <summary>Clears retained work while keeping tokens unique across captures.</summary>
    public void Clear()
    {
        lock (gate)
        {
            Array.Clear(entries);
            Interlocked.Increment(ref version);
        }
    }

    ref Entry Slot(long token) => ref entries[(int)((token - 1) % entries.Length)];

    struct Entry
    {
        public long Token;
        public WorkState State;
        public CpuWorkInterval Interval;
    }

    enum WorkState : byte
    {
        Empty,
        Scheduled,
        Running,
        Completed,
    }
}
