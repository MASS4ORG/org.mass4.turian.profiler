namespace Turian.Editor.Profiling;

/// <summary>Captures bounded, synchronous CPU samples and publishes completed frames in oldest-first order.</summary>
/// <remarks>Only one frame may be active per recorder. Open and dispose its scopes on the same thread;
/// control and history access are thread-safe.</remarks>
sealed class CpuProfileRecorder
{
    const int MaxNameLength = 128;
    readonly object _gate = new();
    readonly CpuProfileFrame?[] _frames;
    readonly FrameState _state;
    readonly Action<long> _completeFrame;
    int _nextFrame;
    int _frameCount;
    long _number;
    bool _active;
    volatile bool _isRecording;
    volatile bool _trackMarkerAllocations;
    volatile bool _trackGpu;
    long _clearedThroughGpuFrame;

    /// <summary>Creates a recorder with fixed history and sample capacities; recording starts disabled.</summary>
    public CpuProfileRecorder(int frameCapacity = 240, int sampleCapacity = 512)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleCapacity);
        _frames = new CpuProfileFrame[frameCapacity];
        _state = new FrameState(this, sampleCapacity);
        _completeFrame = EndFrame;
    }

    /// <summary>Gets or sets whether newly opened scopes record samples; the default is disabled.</summary>
    public bool IsRecording
    {
        get => _isRecording;
        set
        {
            lock (_gate)
            {
                if (_isRecording != value)
                {
                    Work.SetRecording(value);
                    _isRecording = value;
                }
            }
        }
    }

    /// <summary>Independent worker history keyed by frames from this recorder.</summary>
    public CpuWorkHistory Work { get; } = new();

    /// <summary>Bounded GPU submissions associated with frames from this recorder.</summary>
    public GpuProfileHistory Gpu { get; } = new();

    /// <summary>Whether new frames retain GPU submission results.</summary>
    public bool TrackGpu
    {
        get => _trackGpu;
        set => _trackGpu = value;
    }

    /// <summary>Whether new frames measure allocations within each recorded marker.</summary>
    public bool TrackMarkerAllocations
    {
        get => _trackMarkerAllocations;
        set => _trackMarkerAllocations = value;
    }

    /// <summary>Activates one frame on the calling thread; nested or disabled activation returns a no-op scope.</summary>
    /// <remarks>The frame scope must be disposed synchronously on its opening thread.</remarks>
    public PlayFrameScope BeginFrame()
    {
        if (!IsRecording)
        {
            return default;
        }
        lock (_gate)
        {
            if (_active || !IsRecording || !Profiler.TryAttach(_state))
            {
                return default;
            }
            _active = true;
            _state.Begin(++_number);
            return new PlayFrameScope(_completeFrame, _number);
        }
    }

    /// <summary>Returns completed immutable snapshots in oldest-first order.</summary>
    public CpuProfileFrame[] GetFrames()
    {
        lock (_gate)
        {
            var result = new CpuProfileFrame[_frameCount];
            var start = (_nextFrame - _frameCount + _frames.Length) % _frames.Length;
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = _frames[(start + i) % _frames.Length]!;
            }
            return result;
        }
    }

    /// <summary>Clears published history without changing recording state or an active frame.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_frames);
            _nextFrame = 0;
            _frameCount = 0;
            Work.Clear();
            Gpu.Clear();
            _clearedThroughGpuFrame = _number;
            _state.ClearGpuFrames();
        }
    }

    void EndFrame(long number)
    {
        var state = _state;
        if (state.Number != number || !Profiler.TryDetach(state))
        {
            return;
        }
        var ended = Stopwatch.GetTimestamp();
        var currentAllocated = GC.GetAllocatedBytesForCurrentThread();
        var allocated = currentAllocated - state.AllocatedStart;
        var processAllocated = Math.Max(0, GC.GetTotalAllocatedBytes(precise: false) - state.ProcessAllocatedStart);
        var gcPause = GC.GetTotalPauseDuration() - state.GcPauseStart;
        var managed = GC.GetTotalMemory(false);
        var gen0 = GC.CollectionCount(0) - state.Gen0;
        var gen1 = GC.CollectionCount(1) - state.Gen1;
        var gen2 = GC.CollectionCount(2) - state.Gen2;
        var unfinished = state.Depth;
        state.CloseOpenSamples(ended, currentAllocated);
        var samples = state.Count == 0 ? [] : new CpuProfileSample[state.Count];
        for (var i = 0; i < samples.Length; i++)
        {
            var item = state.Items[i];
            samples[i] = new CpuProfileSample(item.Name!, item.Parent, item.Start - state.Start, item.Duration,
                item.AllocatedBytes);
        }
        var frame = new CpuProfileFrame(state.Number, state.Start, ended - state.Start, state.Dropped, unfinished,
            allocated, managed, gen0, gen1, gen2, samples, state.TrackAllocations, gcPause, processAllocated);
        Array.Clear(state.Items, 0, state.Count);
        lock (_gate)
        {
            _frames[_nextFrame] = frame;
            _nextFrame = (_nextFrame + 1) % _frames.Length;
            _frameCount = Math.Min(_frameCount + 1, _frames.Length);
            _active = false;
        }
    }

    void RecordGpuSubmission(long frameNumber, GpuSubmission result)
    {
        lock (_gate)
        {
            if (_state.AcceptsGpuFrame(frameNumber))
            {
                Gpu.Add(frameNumber, result);
            }
        }
    }

    long GetGpuFrameNumber()
    {
        lock (_gate)
        {
            if (!_active || !TrackGpu || _state.Number <= _clearedThroughGpuFrame)
            {
                return 0;
            }
            _state.TrackGpuFrame(_state.Number);
            return _state.Number;
        }
    }

    sealed class FrameState : ICpuWorkSink, IGpuProfileSink
    {
        internal struct Item
        {
            internal string? Name;
            internal int Parent;
            internal long Start;
            internal long Duration;
            internal long AllocatedBytes;
        }
        internal readonly CpuProfileRecorder Recorder;
        internal readonly Item[] Items;
        readonly int[] _stack;
        internal int Count;
        internal int Depth;
        internal int Dropped;
        internal long Number;
        internal long Start;
        internal long AllocatedStart;
        internal long ProcessAllocatedStart;
        internal TimeSpan GcPauseStart;
        internal bool TrackAllocations;
        internal int Gen0;
        internal int Gen1;
        internal int Gen2;
        const int MaxTrackedGpuFrames = 1024;
        readonly HashSet<long> _gpuFrames = [];
        readonly Queue<long> _gpuFrameOrder = new();

        public long GpuFrameNumber => Recorder.GetGpuFrameNumber();

        internal FrameState(CpuProfileRecorder recorder, int capacity)
        {
            Recorder = recorder;
            Items = new Item[capacity];
            _stack = new int[capacity];
        }

        public bool IsRecording => Recorder.IsRecording;

        internal void Begin(long number)
        {
            Number = number;
            Count = Depth = Dropped = 0;
            TrackAllocations = Recorder.TrackMarkerAllocations;
            AllocatedStart = GC.GetAllocatedBytesForCurrentThread();
            ProcessAllocatedStart = GC.GetTotalAllocatedBytes(precise: false);
            GcPauseStart = GC.GetTotalPauseDuration();
            Gen0 = GC.CollectionCount(0);
            Gen1 = GC.CollectionCount(1);
            Gen2 = GC.CollectionCount(2);
            Start = Stopwatch.GetTimestamp();
        }

        public long ScheduleWork(string name) => Recorder.Work.Schedule(Number, Depth == 0 ? -1 : _stack[Depth - 1],
            name is { Length: > MaxNameLength } ? name[..MaxNameLength] : name);

        public bool TryBeginWork(long token) => Recorder.Work.TryBegin(token);

        public void EndWork(long token) => Recorder.Work.Complete(token);

        public void RecordGpuSubmission(long frameNumber, GpuSubmission result) =>
            Recorder.RecordGpuSubmission(frameNumber, result);

        internal bool AcceptsGpuFrame(long frameNumber) => _gpuFrames.Contains(frameNumber);

        internal void TrackGpuFrame(long frameNumber)
        {
            if (!_gpuFrames.Add(frameNumber))
            {
                return;
            }
            _gpuFrameOrder.Enqueue(frameNumber);
            if (_gpuFrameOrder.Count > MaxTrackedGpuFrames)
            {
                _gpuFrames.Remove(_gpuFrameOrder.Dequeue());
            }
        }

        internal void ClearGpuFrames()
        {
            _gpuFrames.Clear();
            _gpuFrameOrder.Clear();
        }

        public long BeginSample(string name)
        {
            if (Count == Items.Length || string.IsNullOrEmpty(name))
            {
                Dropped++;
                return 0;
            }
            if (name.Length > MaxNameLength)
            {
                name = name[..MaxNameLength];
            }
            var index = Count++;
            Items[index] = new Item
            {
                Name = name,
                Parent = Depth == 0 ? -1 : _stack[Depth - 1],
                Start = Stopwatch.GetTimestamp(),
                AllocatedBytes = TrackAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0,
            };
            _stack[Depth++] = index;
            return unchecked((Number << 32) | (uint)(index + 1));
        }
        public void EndSample(long token)
        {
            var index = unchecked((int)(uint)token) - 1;
            if (unchecked((uint)(token >> 32)) != unchecked((uint)Number)
                || Depth == 0 || _stack[Depth - 1] != index)
            {
                return;
            }
            var ended = Stopwatch.GetTimestamp();
            CompleteItem(index, ended, TrackAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0);
            Depth--;
        }

        internal void CloseOpenSamples(long ended, long currentAllocated)
        {
            while (Depth > 0)
            {
                CompleteItem(_stack[--Depth], ended, currentAllocated);
            }
        }

        void CompleteItem(int index, long ended, long currentAllocated)
        {
            ref var item = ref Items[index];
            item.Duration = ended - item.Start;
            if (TrackAllocations)
            {
                item.AllocatedBytes = currentAllocated - item.AllocatedBytes;
            }
        }
    }
}

/// <summary>An immutable completed CPU profile frame with timing, allocation, and collection telemetry.</summary>
sealed class CpuProfileFrame
{
    /// <summary>Gets the recorder-wide frame number.</summary>
    public long Number { get; }
    /// <summary>Gets the frame start timestamp in Stopwatch ticks.</summary>
    public long StartTimestamp { get; }
    /// <summary>Gets the frame duration in Stopwatch ticks.</summary>
    public long DurationTicks { get; }
    /// <summary>Gets the number of samples omitted due to capacity or missing names.</summary>
    public int DroppedSamples { get; }
    /// <summary>Gets the number of open samples that had to be closed at the frame boundary.</summary>
    public int UnfinishedSamples { get; }
    /// <summary>Gets bytes allocated on the profiling thread before the snapshot was copied.</summary>
    public long AllocatedBytes { get; }
    /// <summary>Gets the estimated allocation delta across all managed threads in the process.</summary>
    public long ProcessAllocatedBytesEstimate { get; }
    /// <summary>Gets the estimated live managed bytes reported at the end of the frame.</summary>
    public long ManagedBytes { get; }
    /// <summary>Gets process-wide generation 0 collections since this frame began.</summary>
    public int Gen0Collections { get; }
    /// <summary>Gets process-wide generation 1 collections since this frame began.</summary>
    public int Gen1Collections { get; }
    /// <summary>Gets process-wide generation 2 collections since this frame began.</summary>
    public int Gen2Collections { get; }
    /// <summary>Whether the marker samples contain allocation measurements.</summary>
    public bool HasMarkerAllocations { get; }
    /// <summary>Process-wide GC pause time reported between the frame's counter reads.</summary>
    public TimeSpan GcPause { get; }
    /// <summary>Gets the frame's owned immutable sample snapshot.</summary>
    public ReadOnlyMemory<CpuProfileSample> Samples { get; }
    internal CpuProfileFrame(long number, long start, long duration, int dropped, int unfinished, long allocated,
        long managed, int gen0, int gen1, int gen2, CpuProfileSample[] samples,
        bool hasMarkerAllocations = false, TimeSpan gcPause = default, long processAllocatedBytesEstimate = 0)
    {
        Number = number;
        StartTimestamp = start;
        DurationTicks = duration;
        DroppedSamples = dropped;
        UnfinishedSamples = unfinished;
        AllocatedBytes = allocated;
        ProcessAllocatedBytesEstimate = processAllocatedBytesEstimate;
        ManagedBytes = managed;
        Gen0Collections = gen0;
        Gen1Collections = gen1;
        Gen2Collections = gen2;
        HasMarkerAllocations = hasMarkerAllocations;
        GcPause = gcPause;
        Samples = samples;
    }
}

/// <summary>An immutable synchronous CPU sample whose parent points to an earlier sample in the same frame.</summary>
/// <param name="Name">Display name of the marker.</param>
/// <param name="ParentIndex">Index of the parent in the frame, or -1 for a root.</param>
/// <param name="StartTicks">Start offset in Stopwatch ticks relative to the frame.</param>
/// <param name="DurationTicks">Elapsed Stopwatch ticks covered by the marker.</param>
/// <param name="AllocatedBytes">Inclusive allocations on the captured thread when enabled for the frame.</param>
readonly record struct CpuProfileSample(string Name, int ParentIndex, long StartTicks, long DurationTicks,
    long AllocatedBytes = 0);
