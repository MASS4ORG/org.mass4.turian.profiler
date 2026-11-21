namespace Turian.Editor.Profiling;

/// <summary>Retains bounded immutable GPU submission results keyed by their CPU capture frame.</summary>
sealed class GpuProfileHistory
{
    const int MaxSubmissions = 1024;
    readonly object _gate = new();
    readonly GpuProfileEntry[] _entries = new GpuProfileEntry[MaxSubmissions];
    readonly HashSet<long> _submissionIds = [];
    int _next;
    int _count;
    int _version;

    /// <summary>Changes whenever a retained submission is added or cleared.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>Gets a snapshot of GPU submissions associated with one capture frame.</summary>
    public GpuProfileEntry[] GetFrame(long frameNumber)
    {
        lock (_gate)
        {
            List<GpuProfileEntry>? result = null;
            var start = (_next - _count + _entries.Length) % _entries.Length;
            for (var i = 0; i < _count; i++)
            {
                var entry = _entries[(start + i) % _entries.Length];
                if (entry.FrameNumber == frameNumber)
                {
                    (result ??= []).Add(entry);
                }
            }
            return result?.ToArray() ?? [];
        }
    }

    /// <summary>Returns every retained submission in oldest-first order for trace export.</summary>
    public GpuProfileEntry[] Snapshot()
    {
        lock (_gate)
        {
            var result = new GpuProfileEntry[_count];
            var start = (_next - _count + _entries.Length) % _entries.Length;
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = _entries[(start + i) % _entries.Length];
            }
            return result;
        }
    }

    /// <summary>Stores one completed result into bounded history.</summary>
    internal void Add(long frameNumber, GpuSubmission result)
    {
        lock (_gate)
        {
            if (_submissionIds.Contains(result.SubmissionId))
            {
                return;
            }
            if (_count == _entries.Length)
            {
                _submissionIds.Remove(_entries[_next].Submission.SubmissionId);
            }
            _entries[_next] = new GpuProfileEntry(frameNumber, result);
            _submissionIds.Add(result.SubmissionId);
            _next = (_next + 1) % _entries.Length;
            _count = Math.Min(_count + 1, _entries.Length);
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>Discards all results when the capture is cleared.</summary>
    internal void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_entries);
            _submissionIds.Clear();
            _next = _count = 0;
            Interlocked.Increment(ref _version);
        }
    }
}

/// <summary>One GPU submission linked to the CPU frame that opened its capture token.</summary>
readonly record struct GpuProfileEntry(long FrameNumber, GpuSubmission Submission);
