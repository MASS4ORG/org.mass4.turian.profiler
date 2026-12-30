using System.Numerics;
using Guinevere.Charts;

namespace Turian.Editor.Profiling;

sealed partial class ProfilerPanel
{
    void BuildGcTimeline(CpuProfileFrame frame)
    {
        var start = frame.StartTimestamp;
        var end = FrameEnd(frame);
        var intervals = capture.GcPauses.Snapshot(start, end);
        gcSummary = GcPauseSummary.Create(intervals, start, end);
        gcSpans = new TimelineSpan[intervals.Length];
        gcLabels = new string[intervals.Length];
        for (var index = 0; index < intervals.Length; index++)
        {
            var pause = intervals[index];
            gcLabels[index] = pause.Generation is { } generation ? $"GC Gen {generation}" : "GC Suspension";
            gcSpans[index] = new TimelineSpan(CpuFrameAnalysis.Milliseconds(Math.Max(pause.Start, start) - start),
                CpuFrameAnalysis.Milliseconds(Math.Min(pause.End, end) - start), 0, Theme.Warning);
        }
    }

    static readonly CpuHistoryMetric[] PlayerMetrics =
        [CpuHistoryMetric.CpuTime, CpuHistoryMetric.ThreadAllocated, CpuHistoryMetric.ManagedHeap];
    static readonly CpuHistoryMetric[] StudioMetrics = [.. PlayerMetrics[..2],
        CpuHistoryMetric.ProcessAllocated, CpuHistoryMetric.GcPauses, CpuHistoryMetric.ManagedHeap];
    static readonly Content[] PlayerMetricLabels = ["CPU Time", "Thread Alloc.", "Managed Heap"];
    static readonly Content[] StudioMetricLabels =
        ["CPU Time", "Thread Alloc.", "Process Alloc.", "GC Pauses", "Managed Heap"];

    void DrawHistoryControls(Gui gui)
    {
        using (gui.Node().ExpandWidth().Direction(Axis.Horizontal).Gap(Theme.Gap).Enter())
        {
            var metrics = showPlayer ? PlayerMetrics : StudioMetrics;
            var labels = showPlayer ? PlayerMetricLabels : StudioMetricLabels;
            var current = Array.IndexOf(metrics, historyMetric);
            var next = current;
            gui.Dropdown(labels, ref next, id: "profiler/history/metric")
                .Width(Theme.FieldWidth * 0.75f).Height(Theme.HeaderHeight);
            if (gui.Pass == Pass.Pass1Build && next >= 0 && next != current)
            {
                var metric = metrics[next];
                pendingAction = () => historyMetric = metric;
                refreshAt = 0;
                gui.RequestFrame();
            }
            if (frames.Length > 1 && history.PeakIndex >= 0)
            {
                var label = historyMetric == CpuHistoryMetric.CpuTime ? "Slowest Frame" : "Peak Frame";
                Button(gui, label, "profiler/peak-frame", false, () => pinnedFrame = frames[history.PeakIndex]);
            }
            if (frames.Length > 0)
            {
                Label(gui, FormattableString.Invariant($"Scale {history.Maximum:0.###} {history.Unit}"));
            }
        }
    }

    void DrawHistory(Gui gui)
    {
        using (gui.Node(-1, Theme.HeaderHeight * 3f, "profiler/history").ExpandWidth().Enter())
        {
            var input = gui.GetInteractable();
            if (gui.Pass != Pass.Pass2Render)
            {
                return;
            }
            var area = gui.CurrentNode.Rect;
            gui.DrawRect(area, Theme.Panel);
            var band = new BarBand(area, frames.Length);
            var selected = Array.IndexOf(frames, analysis?.Frame);
            var values = history.Values;
            for (var i = 0; i < values.Length; i++)
            {
                band.DrawBar(gui, i, values[i], history.Maximum, Theme.Info, out _);
            }
            if (selected >= 0)
            {
                gui.DrawRectBorder(band.Slot(selected), Theme.Ink, 1);
            }
            if (!values.IsEmpty && history.Budget >= 0 && history.Budget <= history.Maximum)
            {
                var y = area.Y + area.H * (1 - history.Budget / history.Maximum);
                gui.DrawLine(new Vector2(area.X, y), new Vector2(area.X + area.W, y),
                    Theme.Warning);
            }
            if (input.OnHover() && input.OnClick()
                && band.HitTest(gui.Input.MousePosition) is >= 0 and var index)
            {
                pinnedFrame = frames[index];
                gui.RequestFrame();
            }
        }
    }
}
