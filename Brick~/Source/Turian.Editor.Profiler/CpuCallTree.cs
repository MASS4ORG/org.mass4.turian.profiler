namespace Turian.Editor.Profiling;

/// <summary>Builds a raw hierarchy or combines calls with the same marker and parent path.</summary>
sealed class CpuCallTree
{
    readonly CpuCallRow[] rows;
    readonly int[] rowBySample;

    /// <summary>Builds a call hierarchy for a single completed frame.</summary>
    public CpuCallTree(CpuFrameAnalysis frame, bool aggregate)
    {
        var samples = frame.Frame.Samples.Span;
        rowBySample = new int[samples.Length];
        var result = new List<CpuCallRow>(samples.Length);
        var groups = aggregate ? new Dictionary<(int Parent, string Name), int>() : null;
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            var parent = sample.ParentIndex < 0 ? -1 : rowBySample[sample.ParentIndex];
            var key = (parent, sample.Name);
            var self = frame.SelfTicks(i);
            var selfBytes = frame.SelfAllocated(i);
            if (groups is not null && groups.TryGetValue(key, out var group))
            {
                var row = result[group];
                result[group] = row with
                {
                    Calls = row.Calls + 1,
                    TotalTicks = row.TotalTicks + sample.DurationTicks,
                    SelfTicks = row.SelfTicks + self,
                    AllocatedBytes = row.AllocatedBytes + sample.AllocatedBytes,
                    SelfAllocatedBytes = row.SelfAllocatedBytes + selfBytes,
                    SlowestSample = sample.DurationTicks > samples[row.SlowestSample].DurationTicks
                        ? i : row.SlowestSample,
                };
                rowBySample[i] = group;
                continue;
            }
            rowBySample[i] = result.Count;
            groups?.Add(key, result.Count);
            result.Add(new CpuCallRow(sample.Name, parent, frame.Depth(i), 1, sample.DurationTicks, self, i,
                sample.AllocatedBytes, selfBytes));
        }
        rows = [.. result];
    }

    /// <summary>Returns the row for any individual sample, including calls grouped into one row.</summary>
    public int RowForSample(int sample) => sample < 0 ? -1 : rowBySample[sample];

    /// <summary>Returns the row with the given index.</summary>
    public CpuCallRow this[int index] => rows[index];

    /// <summary>Sorts siblings and returns visible row indices, including ancestors of matches.</summary>
    public int[] Sort(CpuProfileSort column, bool descending, string filter = "")
    {
        var included = MatchPaths(filter);
        var children = new List<int>?[rows.Length + 1];
        for (var i = 0; i < rows.Length; i++)
        {
            if (included[i])
            {
                (children[rows[i].Parent + 1] ??= []).Add(i);
            }
        }
        var ordered = new List<int>(rows.Length);
        var pending = new Stack<int>();
        pending.Push(-1);
        while (pending.TryPop(out var index))
        {
            if (index >= 0)
            {
                ordered.Add(index);
            }
            if (children[index + 1] is { } siblings)
            {
                siblings.Sort(Compare);
                for (var i = siblings.Count - 1; i >= 0; i--)
                {
                    pending.Push(siblings[i]);
                }
            }
        }
        return [.. ordered];

        int Compare(int left, int right)
        {
            var a = rows[left];
            var b = rows[right];
            var result = column switch
            {
                CpuProfileSort.Name => string.CompareOrdinal(a.Name, b.Name),
                CpuProfileSort.Calls => a.Calls.CompareTo(b.Calls),
                CpuProfileSort.Total => a.TotalTicks.CompareTo(b.TotalTicks),
                CpuProfileSort.Self => a.SelfTicks.CompareTo(b.SelfTicks),
                CpuProfileSort.Allocated => a.AllocatedBytes.CompareTo(b.AllocatedBytes),
                CpuProfileSort.SelfAllocated => a.SelfAllocatedBytes.CompareTo(b.SelfAllocatedBytes),
                _ => throw new ArgumentOutOfRangeException(nameof(column)),
            };
            return result == 0 ? left.CompareTo(right) : descending ? -Math.Sign(result) : result;
        }
    }

    bool[] MatchPaths(string filter)
    {
        var included = new bool[rows.Length];
        if (filter.Length == 0)
        {
            Array.Fill(included, true);
            return included;
        }
        for (var i = rows.Length - 1; i >= 0; i--)
        {
            var row = rows[i];
            included[i] |= row.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);
            if (included[i] && row.Parent >= 0)
            {
                included[row.Parent] = true;
            }
        }
        return included;
    }
}

/// <summary>A raw call or aggregate with timings and the index of its slowest individual occurrence.</summary>
/// <param name="Name">Displayed marker name.</param>
/// <param name="Parent">Index of the parent row, or -1 for a root.</param>
/// <param name="Depth">Nesting level in the hierarchy.</param>
/// <param name="Calls">Number of recorded calls in this row.</param>
/// <param name="TotalTicks">Sum of inclusive durations.</param>
/// <param name="SelfTicks">Sum of durations outside the recorded direct children.</param>
/// <param name="SlowestSample">Index of the earliest call with the largest inclusive duration.</param>
/// <param name="AllocatedBytes">Inclusive allocated bytes summed across recorded calls.</param>
/// <param name="SelfAllocatedBytes">Bytes allocated outside the recorded direct children.</param>
readonly record struct CpuCallRow(string Name, int Parent, int Depth, int Calls, long TotalTicks, long SelfTicks,
    int SlowestSample, long AllocatedBytes = 0, long SelfAllocatedBytes = 0);

/// <summary>Sortable columns in the CPU call hierarchy.</summary>
enum CpuProfileSort
{
    /// <summary>Sort by marker name.</summary>
    Name,
    /// <summary>Sort by the number of calls.</summary>
    Calls,
    /// <summary>Sort by inclusive time.</summary>
    Total,
    /// <summary>Sort by time outside recorded children.</summary>
    Self,
    /// <summary>Sort by inclusive allocated bytes.</summary>
    Allocated,
    /// <summary>Sort by allocated bytes outside recorded children.</summary>
    SelfAllocated,
}
