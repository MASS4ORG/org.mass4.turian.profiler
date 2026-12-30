using Guinevere.Charts;

namespace Turian.Editor.Profiling;

/// <summary>Records Play Mode CPU work and inspects individual frames in Studio.</summary>
sealed partial class ProfilerPanel(StudioProfileCapture capture, PlayModeService playMode, IEditorSaveDialog dialogs,
    SettingsService settings, BackgroundTaskRunner tasks, ILogger logger) : IPanel, IDisposable
{
    static ThemeTokens Theme => ThemeTokens.Current;

    CpuProfileFrame[] frames = [];
    readonly CpuFrameHistory history = new();
    readonly PlayerProfileSource player = new();
    PlayerProfileSession? inspectedPlayerSession;
    long playerDroppedFrames;
    CpuHistoryMetric historyMetric;
    long refreshAt;
    bool wasRecording;
    CpuProfileFrame? pinnedFrame;
    CpuFrameAnalysis? analysis;
    TimelineSpan[] spans = [];
    TimelineSpan[] gcSpans = [];
    GcPauseSummary gcSummary;
    string[] sampleLabels = [];
    string[] gcLabels = [];
    int gcVersion;
    ThemeTokens? timelineTheme;
    CpuCallTree? callTree;
    int[]? hierarchy;
    string markerFilter = "";
    bool aggregateCalls = true;
    int selectedSample = -1;
    int zoomedSample = -1;
    bool showViewport;
    bool showPlayer;
    bool showHistory = true;
    bool showDetails;
    bool showTimeline = true;
    bool showCallTree = true;
    bool showGpu;
    Action? pendingAction;
    CpuProfileSort sort = CpuProfileSort.Total;
    bool descending = true;

    CpuProfileRecorder Source => showViewport ? capture.Viewport : capture.Simulation;

    /// <inheritdoc />
    public void Render(Gui gui)
    {
        if (gui.Pass == Pass.Pass1Build)
        {
            var action = pendingAction;
            pendingAction = null;
            action?.Invoke();
            PrepareFrame();
        }
        using (gui.Node().Expand().Direction(Axis.Vertical).Gap(Theme.Gap).Padding(Theme.Spacing * 2f).Enter())
        {
            Toolbar(gui);
            if (showHistory)
            {
                DrawHistoryControls(gui);
                DrawHistory(gui);
            }
            if (analysis is { } frame)
            {
                DrawFrame(gui, frame);
            }
            else
            {
                Label(gui, showViewport ? "Play with the Game panel visible to capture viewport rendering."
                    : showPlayer ? "Connect to an opted-in development player to inspect its CPU frames."
                    : "Record while Play Mode runs to capture scene ticks.");
            }
        }
        if ((capture.IsRecording && playMode.State == PlayState.Playing) || (showPlayer && player.IsConnected))
        {
            gui.RequestFrameIn(0.1);
        }
    }

    void PrepareFrame()
    {
        if (capture.IsRecording != wasRecording)
        {
            wasRecording = capture.IsRecording;
            refreshAt = 0;
        }
        var now = Stopwatch.GetTimestamp();
        if (now >= refreshAt)
        {
            if (showPlayer)
            {
                var snapshot = player.GetSnapshot();
                if (inspectedPlayerSession?.Id != snapshot.Session?.Id)
                {
                    pinnedFrame = null;
                }
                inspectedPlayerSession = snapshot.Session;
                playerDroppedFrames = snapshot.DroppedFrames;
                frames = snapshot.Frames;
            }
            else
            {
                frames = Source.GetFrames();
            }
            history.Update(frames, historyMetric);
            var live = showPlayer ? player.IsConnected : capture.IsRecording;
            refreshAt = live ? now + Stopwatch.Frequency / 10 : long.MaxValue;
        }
        var frame = pinnedFrame ?? frames.LastOrDefault();
        if (!ReferenceEquals(frame, analysis?.Frame))
        {
            analysis = frame is null ? null : new CpuFrameAnalysis(frame);
            InvalidateCallTree();
            selectedSample = -1;
            selectedWorker = null;
            zoomedSample = -1;
            if (frame?.HasMarkerAllocations != true
                && sort is CpuProfileSort.Allocated or CpuProfileSort.SelfAllocated)
            {
                sort = CpuProfileSort.Total;
                descending = true;
            }
            timelineTheme = null;
        }
        var nextGcVersion = showPlayer ? 0 : capture.GcPauses.Version;
        var nextWorkVersion = showPlayer ? 0 : Source.Work.Version;
        if (analysis is { } current && (!ReferenceEquals(Theme, timelineTheme) || gcVersion != nextGcVersion
            || workVersion != nextWorkVersion))
        {
            BuildTimeline(current);
            if (showPlayer)
            {
                gcSpans = [];
                gcLabels = [];
                gcSummary = default;
                workSpans = [];
                workLabels = [];
                workRows = 0;
                workTimelineEnd = 0;
            }
            else
            {
                BuildGcTimeline(current.Frame);
                BuildWorkerTimeline(current.Frame);
            }
            gcVersion = nextGcVersion;
            workVersion = nextWorkVersion;
            timelineTheme = Theme;
        }
        if (showCallTree && analysis is { } tree && !tree.Frame.Samples.IsEmpty)
        {
            callTree ??= new CpuCallTree(tree, aggregateCalls);
            hierarchy ??= callTree.Sort(sort, descending, markerFilter.Trim());
        }
    }

    void InvalidateCallTree()
    {
        callTree = null;
        hierarchy = null;
    }

    void BuildTimeline(CpuFrameAnalysis frame)
    {
        var samples = frame.Frame.Samples.Span;
        spans = new TimelineSpan[samples.Length];
        sampleLabels = new string[samples.Length];
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            var depth = frame.Depth(i);
            var color = (depth % 3) switch { 0 => Theme.Info, 1 => Theme.Success, _ => Theme.Warning };
            spans[i] = new TimelineSpan(CpuFrameAnalysis.Milliseconds(sample.StartTicks),
                CpuFrameAnalysis.Milliseconds(sample.StartTicks + sample.DurationTicks), depth, color);
            sampleLabels[i] = sample.Name;
        }
    }

    void DrawFrame(Gui gui, CpuFrameAnalysis data)
    {
        var frame = data.Frame;
        var loss = frame.DroppedSamples + frame.UnfinishedSamples > 0
            ? $"   ·   Samples omitted {frame.DroppedSamples}, unfinished {frame.UnfinishedSamples}" : "";
        var duration = CpuFrameAnalysis.Milliseconds(frame.DurationTicks);
        Label(gui, FormattableString.Invariant(
            $"Frame {frame.Number}   {duration:0.000} ms   ·   60 Hz budget 16.67 ms{loss}"),
            loss.Length > 0 ? Theme.Warning : Theme.Ink);
        if (showDetails)
        {
            DrawCounters(gui, frame);
        }
        if (showTimeline)
        {
            Label(gui, "Timeline");
            if (frame.Samples.IsEmpty && gcSpans.Length == 0 && workSpans.Length == 0)
            {
                Label(gui, "No CPU markers in this frame.");
            }
            else
            {
                DrawTimeline(gui, data);
            }
        }
        if (showCallTree)
        {
            Label(gui, "Call Tree");
            if (callTree is { } tree && hierarchy is { } visibleRows)
            {
                DrawHierarchy(gui, frame, tree, visibleRows);
            }
            else
            {
                Label(gui, "No CPU markers in this frame.");
            }
        }
        if (showViewport && showGpu)
        {
            Label(gui, "GPU");
            DrawGpuDetails(gui, frame.Number);
        }
    }

    void DrawCounters(Gui gui, CpuProfileFrame frame)
    {
        var managedMebibytes = frame.ManagedBytes / 1048576d;
        var allocated = FormattableString.Invariant($"Thread allocated {frame.AllocatedBytes:N0} B");
        var collections = $"{frame.Gen0Collections}/{frame.Gen1Collections}/{frame.Gen2Collections}";
        var gcPause = FormattableString.Invariant($"Process GC pause counter {frame.GcPause.TotalMilliseconds:0.000} ms");
        var processAllocated = FormattableString.Invariant($"Process alloc. est. {frame.ProcessAllocatedBytesEstimate:N0} B");
        Label(gui, showPlayer ? allocated : $"{allocated}   ·   {processAllocated}");
        var memory = FormattableString.Invariant(
            $"Managed estimate {managedMebibytes:N2} MiB   ·   Process GC {collections} (gen 0/1/2)");
        Label(gui, showPlayer ? memory : $"{memory}   ·   {gcPause}");
        if (gcSummary.HasSpans)
        {
            var gen0 = CpuFrameAnalysis.Milliseconds(gcSummary.Gen0);
            var gen1 = CpuFrameAnalysis.Milliseconds(gcSummary.Gen1);
            var gen2 = CpuFrameAnalysis.Milliseconds(gcSummary.Gen2);
            var unassigned = CpuFrameAnalysis.Milliseconds(gcSummary.Unassigned);
            Label(gui, FormattableString.Invariant(
                $"Observed GC suspension: Gen 0 {gen0:0.000} ms · Gen 1 {gen1:0.000} ms · Gen 2 {gen2:0.000} ms · Unassigned {unassigned:0.000} ms"));
        }
    }

    void DrawTimeline(Gui gui, CpuFrameAnalysis frame)
    {
        var duration = CpuFrameAnalysis.Milliseconds(frame.Frame.DurationTicks);
        var length = Math.Max(duration, workTimelineEnd);
        var start = zoomedSample >= 0 ? spans[zoomedSample].Start : 0d;
        var end = zoomedSample >= 0 ? spans[zoomedSample].End : length;
        var selection = selectedSample;
        using (gui.Node().ExpandWidth().Direction(Axis.Horizontal).Gap(Theme.Gap).Enter())
        {
            if (selection >= 0)
            {
                var sample = frame.Frame.Samples.Span[selection];
                var total = CpuFrameAnalysis.Milliseconds(sample.DurationTicks);
                var self = CpuFrameAnalysis.Milliseconds(frame.SelfTicks(selection));
                var allocations = frame.Frame.HasMarkerAllocations
                    ? FormattableString.Invariant(
                        $"   ·   {sample.AllocatedBytes:N0} B allocated, {frame.SelfAllocated(selection):N0} B self")
                    : "";
                Label(gui, FormattableString.Invariant(
                    $"{sample.Name}   {total:0.000} ms total   ·   {self:0.000} ms self{allocations}"));
                if (zoomedSample != selection && sample.DurationTicks > 0)
                {
                    Button(gui, "Zoom to Marker", "profiler/zoom", false, () => zoomedSample = selection);
                }
            }
            else if (selectedWorker is { } worker)
            {
                Label(gui, DescribeWorker(frame.Frame, worker));
            }
            else
            {
                Label(gui, "Select a bar for timing details.");
            }
            if (zoomedSample >= 0)
            {
                Button(gui, "Reset Zoom", "profiler/zoom-reset", false, () => zoomedSample = -1);
            }
        }
        Label(gui, FormattableString.Invariant($"{start:0.000} ms   →   {end:0.000} ms"));

        var rowHeight = Theme.RowHeight;
        using (gui.Node(-1, -1, "profiler/timeline-scroll").Expand().Direction(Axis.Vertical).Enter())
        {
            gui.ScrollY();
            var rulerHeight = Theme.RowHeight;
            var gcHeight = gcSpans.Length > 0 ? rowHeight : 0;
            var chartHeight = rowHeight * (frame.DepthCount + workRows) + rulerHeight + gcHeight;
            using (gui.Node(-1, chartHeight, "profiler/timeline-chart").ExpandWidth().Enter())
            {
                var input = gui.GetInteractable();
                if (gui.Pass != Pass.Pass2Render)
                {
                    return;
                }
                var area = gui.CurrentNode.Rect;
                gui.DrawRect(area, Theme.Panel);
                var range = new ChartRange(start, end);
                DrawTimeRuler(gui, area, range, rulerHeight);
                if (gcSpans.Length > 0)
                {
                    var gcLane = new Rect(area.X, area.Y + rulerHeight, area.W, gcHeight);
                    DrawIntervals(gui, new TimelinePlot(gcLane, range, rowHeight), gcSpans, gcLabels);
                }
                var top = rulerHeight + gcHeight;
                var lanes = new Rect(area.X, area.Y + top, area.W, frame.DepthCount * rowHeight);
                var plot = new TimelinePlot(lanes, range, rowHeight);
                DrawIntervals(gui, plot, spans, sampleLabels, selection);
                var clicked = input.OnHover() && input.OnClick();
                var workerLanes = new Rect(area.X, lanes.Y + lanes.H, area.W, workRows * rowHeight);
                DrawWorkerLanes(gui, frame.Frame, new TimelinePlot(workerLanes, range, rowHeight), clicked);
                if (clicked && TimelineChart.HitTest(plot, spans, gui.Input.MousePosition)
                    is >= 0 and var hit)
                {
                    SelectSample(gui, frame.Frame, hit);
                }
            }
        }
    }

    void DrawHierarchy(Gui gui, CpuProfileFrame frame, CpuCallTree tree, int[] visibleRows)
    {
        DrawTreeControls(gui);
        using (gui.Node().ExpandWidth().Direction(Axis.Horizontal).Enter())
        {
            SortButton(gui, "Marker", CpuProfileSort.Name, -1);
            SortButton(gui, "Calls", CpuProfileSort.Calls, Theme.LabelWidth * 0.6f);
            SortButton(gui, "Total (ms)", CpuProfileSort.Total, Theme.LabelWidth * 0.875f);
            SortButton(gui, "Self (ms)", CpuProfileSort.Self, Theme.LabelWidth * 0.875f);
            if (frame.HasMarkerAllocations)
            {
                SortButton(gui, "Alloc (B)", CpuProfileSort.Allocated, Theme.RowHeight * 4f);
                SortButton(gui, "Self (B)", CpuProfileSort.SelfAllocated, Theme.RowHeight * 4f);
            }
        }
        if (visibleRows.Length == 0)
        {
            Label(gui, "No markers match the filter.");
        }
        var selectedRow = tree.RowForSample(selectedSample);
        using (gui.Node(-1, -1, "profiler/tree-scroll").Expand().Direction(Axis.Vertical).Enter())
        {
            gui.ScrollY();
            foreach (var index in visibleRows)
            {
                DrawTreeRow(gui, frame, tree[index], index, index == selectedRow);
            }
        }
    }

    void DrawTreeControls(Gui gui)
    {
        using (gui.Node().ExpandWidth().Direction(Axis.Horizontal).Gap(Theme.Gap).Enter())
        {
            Button(gui, "Group Calls", "profiler/group-calls", aggregateCalls, () =>
            {
                aggregateCalls = !aggregateCalls;
                InvalidateCallTree();
            });
            using (gui.Node(0, Theme.HeaderHeight, "profiler/filter-field").ExpandWidth().Enter())
            {
                var filter = gui.TextInput(ref markerFilter, placeholder: "Filter markers", id: "profiler/filter");
                filter.ExpandWidth().Height(Theme.HeaderHeight);
                if (filter.Changed)
                {
                    hierarchy = null;
                    gui.RequestFrame();
                }
            }
            if (selectedSample >= 0)
            {
                Button(gui, "Show on Timeline", "profiler/reveal-marker", false, () =>
                {
                    showTimeline = true;
                    zoomedSample = spans[selectedSample].End > spans[selectedSample].Start ? selectedSample : -1;
                }, Theme.LabelWidth * 1.15f);
            }
        }
    }

    void DrawTreeRow(Gui gui, CpuProfileFrame frame, CpuCallRow row, int index, bool selected)
    {
        using (gui.Node(-1, Theme.RowHeight, $"profiler/call/{index}").ExpandWidth().Direction(Axis.Horizontal).Enter())
        {
            var input = gui.GetInteractable();
            if (gui.Pass == Pass.Pass2Render && (selected || input.OnHover()))
            {
                gui.DrawBackgroundRect(selected ? Theme.Selection : Theme.Hover);
            }
            DrawCell(gui, row.Name, -1, (Math.Min(12, row.Depth) * Theme.RowHeight / 2f) + Theme.Spacing);
            DrawCell(gui, row.Calls.ToString(CultureInfo.InvariantCulture), Theme.LabelWidth * 0.6f);
            DrawCell(gui, CpuFrameAnalysis.Milliseconds(row.TotalTicks).ToString("0.000",
                CultureInfo.InvariantCulture), Theme.LabelWidth * 0.875f);
            DrawCell(gui, CpuFrameAnalysis.Milliseconds(row.SelfTicks).ToString("0.000",
                CultureInfo.InvariantCulture), Theme.LabelWidth * 0.875f);
            if (frame.HasMarkerAllocations)
            {
                DrawCell(gui, row.AllocatedBytes.ToString("N0", CultureInfo.InvariantCulture), Theme.RowHeight * 4f);
                DrawCell(gui, row.SelfAllocatedBytes.ToString("N0", CultureInfo.InvariantCulture), Theme.RowHeight * 4f);
            }
            if (gui.Pass == Pass.Pass2Render && input.OnClick())
            {
                pendingAction = () => SelectSample(gui, frame, row.SlowestSample);
                gui.RequestFrame();
            }
        }
    }

    void SortButton(Gui gui, string title, CpuProfileSort column, float width)
    {
        var marker = sort == column ? descending ? " ↓" : " ↑" : "";
        Button(gui, title + marker, $"profiler/sort/{column}", sort == column, () =>
        {
            descending = sort == column ? !descending : column != CpuProfileSort.Name;
            sort = column;
            hierarchy = null;
        }, width);
    }

    void SelectSample(Gui gui, CpuProfileFrame frame, int index)
    {
        selectedSample = index;
        selectedWorker = null;
        pinnedFrame = frame;
        gui.RequestFrame();
    }

    static void DrawCell(Gui gui, string text, float width, float padding = 4)
    {
        var node = gui.Node(width, -1).ExpandHeight().PaddingLeft(padding);
        if (width < 0)
        {
            node.ExpandWidth();
        }
        using (node.Enter())
        {
            gui.DrawText(text, Theme.FontSizeSmall, Theme.Ink, centerInRect: false);
        }
    }

    static void Label(Gui gui, string text, GuiColor? color = null)
    {
        using (gui.Node(-1, Theme.RowHeight).ExpandWidth().Enter())
        {
            gui.DrawText(text, Theme.FontSizeSmall, color ?? Theme.InkDim, centerInRect: false);
        }
    }

    void Button(Gui gui, string text, string id, bool selected, Action action, float? width = null)
    {
        var button = gui.Button(text, classes: selected ? ["primary"] : null, id: id).Height(Theme.HeaderHeight);
        if (width < 0)
        {
            button.ExpandWidth();
        }
        else
        {
            button.Width(width ?? Theme.LabelWidth);
        }
        if (gui.Pass == Pass.Pass2Render && button.Clicked)
        {
            pendingAction = action;
            refreshAt = 0;
            gui.RequestFrame();
        }
    }

    /// <inheritdoc />
    public void Dispose() => player.Disconnect();
}
