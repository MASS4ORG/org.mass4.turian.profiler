namespace Turian.Editor.Profiling;

sealed partial class ProfilerPanel
{
    static readonly Content[] SourceLabels = ["Game Loop", "Game Viewport", "Player"];
    bool headerMenuOpen;
    System.Numerics.Vector2 headerMenuPosition;

    /// <inheritdoc />
    public void RenderHeader(Gui gui, PanelHeaderContext context)
    {
        var width = Theme.Scale(220);
        var height = Theme.Scale(335);
        using (gui.Node(Theme.Scale(Theme.HeaderHeight), -1, $"{context.PanelId}/tabMenu")
                   .ExpandHeight().Enter())
        {
            var input = gui.GetInteractable();
            if (gui.Pass == Pass.Pass2Render && input.OnHover())
            {
                gui.DrawBackgroundRect(Theme.Hover);
            }
            gui.DrawText("…", Theme.Scale(11), Theme.Ink);
            if (gui.Pass == Pass.Pass2Render && input.OnClick())
            {
                var anchor = gui.CurrentNode.Rect;
                var screen = gui.ScreenRect;
                var x = Math.Clamp(anchor.X, screen.X, Math.Max(screen.X, screen.X + screen.W - width));
                var below = anchor.Y + anchor.H;
                var y = below + height <= screen.Y + screen.H ? below : Math.Max(screen.Y, anchor.Y - height);
                headerMenuPosition = new System.Numerics.Vector2(x, y);
                headerMenuOpen = true;
            }
        }
        gui.Popup(ref headerMenuOpen, () => HeaderOptions(gui), title: "Profiler", position: headerMenuPosition)
            .Width(width).Height(height);
    }

    void HeaderOptions(Gui gui)
    {
        using (gui.Node().Direction(Axis.Vertical).Gap(Theme.Scale(2)).Enter())
        {
            Button(gui, "Clear History", "profiler/clear", false, ClearSelection, Theme.Scale(200));
            Button(gui, "Save Trace…", "profiler/save", false, SaveTrace, Theme.Scale(200));
            CheckOption(gui, "Auto-record on Play", "profiler/auto-record", capture.AutoRecordOnPlay,
                () => capture.AutoRecordOnPlay = !capture.AutoRecordOnPlay);
            CheckOption(gui, "Track Allocations", "profiler/allocations", capture.TrackMarkerAllocations,
                () => capture.TrackMarkerAllocations = !capture.TrackMarkerAllocations);
            CheckOption(gui, "Track GC Events", "profiler/gc-events", capture.TrackGcEvents,
                () => capture.TrackGcEvents = !capture.TrackGcEvents);
            CheckOption(gui, "Track GPU", "profiler/gpu", capture.Viewport.TrackGpu,
                () => capture.Viewport.TrackGpu = !capture.Viewport.TrackGpu);
            CheckOption(gui, "History", "profiler/show-history", showHistory,
                () => showHistory = !showHistory);
            CheckOption(gui, "Frame Counters", "profiler/show-details", showDetails,
                () => showDetails = !showDetails);
            CheckOption(gui, "Timeline", "profiler/show-timeline", showTimeline,
                () => showTimeline = !showTimeline);
            CheckOption(gui, "Call Tree", "profiler/show-tree", showCallTree,
                () => showCallTree = !showCallTree);
            CheckOption(gui, "GPU Details", "profiler/show-gpu", showGpu,
                () => showGpu = !showGpu);
        }
    }

    void CheckOption(Gui gui, string label, string id, bool current, Action change)
    {
        var value = current;
        gui.Checkbox(ref value, label, id: id).Height(Theme.Scale(24));
        if (gui.Pass == Pass.Pass2Render && value != current)
        {
            pendingAction = change;
            refreshAt = 0;
            gui.RequestFrame();
        }
    }

    void Toolbar(Gui gui)
    {
        using (gui.Node().ExpandWidth().Direction(Axis.Horizontal).Gap(Theme.Scale(5)).Enter())
        {
            var source = showPlayer ? 2 : showViewport ? 1 : 0;
            var next = source;
            gui.Dropdown(SourceLabels, ref next, id: "profiler/source")
                .Width(Theme.Scale(145)).Height(Theme.Scale(24));
            if (gui.Pass == Pass.Pass1Build && next != source)
            {
                pendingAction = next == 2 ? SelectPlayer : () => SetSource(next == 1);
                refreshAt = 0;
                gui.RequestFrame();
            }
            if (showPlayer)
            {
                var connected = player.IsConnected;
                var label = connected ? (player.IsPaused ? "Resume" : "Pause") : "Connect Player";
                Button(gui, label, "profiler/player/connect", connected, () =>
                {
                    if (player.IsConnected)
                    {
                        player.Pause();
                    }
                    else
                    {
                        player.Connect();
                    }
                }, Theme.Scale(106));
                if (connected)
                {
                    Button(gui, "Disconnect", "profiler/player/disconnect", false, player.Disconnect);
                }
            }
            else
            {
                var recording = capture.IsRecording;
                Button(gui, recording ? "Stop Recording" : "Record", "profiler/record", recording,
                    () => capture.IsRecording = !recording, Theme.Scale(110));
            }
            Button(gui, "Live", "profiler/live", pinnedFrame is null, () => pinnedFrame = null);
        }
        if (showPlayer)
        {
            var current = inspectedPlayerSession;
            Label(gui, player.Error ?? (current is null
                ? (player.IsConnected ? "Connecting to player…" : "Player profiler is disconnected.")
                : $"{current.Device} · PID {current.ProcessId} · {current.Build} · dropped {playerDroppedFrames}"));
        }
        else if (!showViewport)
        {
            Label(gui, "Game Loop measures Play Mode scene ticks.");
        }
    }

    void SelectPlayer()
    {
        if (!showPlayer)
        {
            SetSource(viewport: false);
            showPlayer = true;
            if (historyMetric is CpuHistoryMetric.ProcessAllocated or CpuHistoryMetric.GcPauses)
            {
                historyMetric = CpuHistoryMetric.CpuTime;
            }
            pinnedFrame = null;
        }
    }

    void ClearSelection()
    {
        if (showPlayer)
        {
            player.Clear();
        }
        else
        {
            capture.Clear();
        }
        pinnedFrame = null;
    }

    void SetSource(bool viewport)
    {
        if (showViewport != viewport || showPlayer)
        {
            showPlayer = false;
            showViewport = viewport;
            pinnedFrame = null;
        }
    }
}
