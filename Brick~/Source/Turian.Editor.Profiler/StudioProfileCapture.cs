namespace Turian.Editor.Profiling;

/// <summary>Owns the independent capture sources for Play Mode and its Game viewport.</summary>
sealed class StudioProfileCapture(IEditorSettings? settings = null) : IPlayFrameProfiler, IDisposable
{
    RuntimeGcEventListener? gcListener;
    bool trackGcEvents;
    readonly CaptureSettings preferences = new();
    PlayModeService? playMode;
    PlayState lastState;
    bool autoStarted;

    /// <summary>Whether successful entry into Play automatically starts recording.</summary>
    public bool AutoRecordOnPlay
    {
        get => preferences.AutoRecordOnPlay;
        set
        {
            if (settings is null)
            {
                preferences.AutoRecordOnPlay = value;
            }
            else
            {
                settings.Write(CaptureSettings.PageId, nameof(CaptureSettings.AutoRecordOnPlay), SettingsScope.User, value);
            }
        }
    }

    internal void Attach(PlayModeService play)
    {
        settings?.Register(preferences);
        playMode = play;
        lastState = play.State;
        play.StateChanged += OnPlayStateChanged;
        play.SetLiveFrameProfiler(this);
    }

    void OnPlayStateChanged(PlayState state)
    {
        var previous = lastState;
        lastState = state;
        if (state == PlayState.Playing && previous == PlayState.Stopped && AutoRecordOnPlay && !IsRecording)
        {
            autoStarted = true;
            IsRecording = true;
        }
        if (state == PlayState.Stopped && autoStarted)
        {
            autoStarted = false;
            IsRecording = false;
        }
    }


    /// <summary>Retained GC suspensions for both sources, including events received after a frame.</summary>
    public GcPauseHistory GcPauses { get; } = new();
    /// <summary>Measures the scene tick and single-frame step.</summary>
    public CpuProfileRecorder Simulation { get; } = new();

    /// <summary>Measures visible Game viewport render work.</summary>
    public CpuProfileRecorder Viewport { get; } = new();

    /// <inheritdoc />
    public PlayFrameScope BeginFrame(PlayFrameSource source) => source switch
    {
        PlayFrameSource.Simulation => Simulation.BeginFrame(),
        PlayFrameSource.Viewport => Viewport.BeginFrame(),
        _ => default,
    };

    /// <summary>Arms or stops both sources together.</summary>
    public bool IsRecording
    {
        get => Simulation.IsRecording;
        set
        {
            Simulation.IsRecording = value;
            Viewport.IsRecording = value;
            UpdateGcListener();
        }
    }

    /// <summary>Whether new simulation and viewport frames record per-marker allocations.</summary>
    public bool TrackMarkerAllocations
    {
        get => Simulation.TrackMarkerAllocations;
        set
        {
            Simulation.TrackMarkerAllocations = value;
            Viewport.TrackMarkerAllocations = value;
        }
    }

    /// <summary>Whether to collect timestamped process GC events while recording.</summary>
    public bool TrackGcEvents
    {
        get => trackGcEvents;
        set
        {
            trackGcEvents = value;
            UpdateGcListener();
        }
    }

    /// <summary>Clears retained frames and GC events.</summary>
    public void Clear()
    {
        Simulation.Clear();
        Viewport.Clear();
        GcPauses.ResetPending(Stopwatch.GetTimestamp(), clearHistory: true);
    }

    /// <summary>Stops capture and unsubscribes from the runtime event provider.</summary>
    public void Dispose()
    {
        IsRecording = false;
        if (playMode is { } play)
        {
            play.StateChanged -= OnPlayStateChanged;
            play.SetLiveFrameProfiler(null);
            playMode = null;
            settings?.Remove(CaptureSettings.PageId);
        }
    }

    [Gaya.EditorSetting("Profiler", Id = PageId, Hidden = true)]
    sealed class CaptureSettings
    {
        internal const string PageId = "turian.profiler.capture";

        /// <summary>Begins a capture when the editor enters Play Mode.</summary>
        public bool AutoRecordOnPlay { get; set; }
    }

    void UpdateGcListener()
    {
        if (IsRecording && trackGcEvents)
        {
            if (gcListener is null)
            {
                GcPauses.ResetPending(Stopwatch.GetTimestamp(), clearHistory: false);
                gcListener = new RuntimeGcEventListener(GcPauses);
                gcListener.Start();
            }
        }
        else if (gcListener is { } listener)
        {
            gcListener = null;
            listener.Dispose();
            GcPauses.ResetPending(Stopwatch.GetTimestamp(), clearHistory: false);
        }
    }
}
