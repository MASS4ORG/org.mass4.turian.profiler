using Guinevere.Charts;

namespace Turian.Editor.Profiling;

sealed partial class ProfilerPanel
{
    CpuWorkInterval[] workers = [];
    TimelineSpan[] workSpans = [];
    string[] workLabels = [];
    CpuWorkInterval? selectedWorker;
    int workRows;
    int workVersion;
    double workTimelineEnd;

    void BuildWorkerTimeline(CpuProfileFrame frame)
    {
        workers = Source.Work.Snapshot(frame.Number);
        workSpans = new TimelineSpan[workers.Length];
        workLabels = new string[workers.Length];
        workTimelineEnd = 0;
        workRows = 0;
        if (workers.Length == 0)
        {
            selectedWorker = null;
            return;
        }

        var rowsByThread = new Dictionary<int, int>();
        for (var index = 0; index < workers.Length; index++)
        {
            var worker = workers[index];
            if (!rowsByThread.TryGetValue(worker.ThreadId, out var row))
            {
                row = workRows++;
                rowsByThread.Add(worker.ThreadId, row);
            }
            var start = CpuFrameAnalysis.Milliseconds(worker.StartedAt - frame.StartTimestamp);
            var end = CpuFrameAnalysis.Milliseconds(worker.EndedAt - frame.StartTimestamp);
            workTimelineEnd = Math.Max(workTimelineEnd, end);
            workSpans[index] = new TimelineSpan(start, end, row, Theme.Info);
            workLabels[index] = $"{worker.Name} (T{worker.ThreadId})";
        }
        if (selectedWorker is { } selection && Array.IndexOf(workers, selection) < 0)
        {
            selectedWorker = null;
        }
    }

    void DrawWorkerLanes(Gui gui, CpuProfileFrame frame, TimelinePlot plot, bool clicked)
    {
        if (workRows == 0)
        {
            return;
        }
        var selection = selectedWorker is { } worker ? Array.IndexOf(workers, worker) : -1;
        DrawIntervals(gui, plot, workSpans, workLabels, selection);
        if (clicked && TimelineChart.HitTest(plot, workSpans, gui.Input.MousePosition)
            is >= 0 and var hit)
        {
            selectedWorker = workers[hit];
            selectedSample = -1;
            zoomedSample = -1;
            pinnedFrame = frame;
            gui.RequestFrame();
        }
    }

    static string DescribeWorker(CpuProfileFrame frame, CpuWorkInterval worker)
    {
        var queued = CpuFrameAnalysis.Milliseconds(worker.StartedAt - worker.ScheduledAt);
        var elapsed = CpuFrameAnalysis.Milliseconds(worker.EndedAt - worker.StartedAt);
        var by = worker.ParentSampleIndex >= 0 ? frame.Samples.Span[worker.ParentSampleIndex].Name : "frame";
        var details = FormattableString.Invariant($"{queued:0.000} ms queued · {elapsed:0.000} ms running");
        return $"{worker.Name} · Worker {worker.ThreadId} · {details} · From {by}";
    }

    static CpuWorkInterval[] ExportWork(CpuWorkHistory work, CpuProfileFrame[] frames)
    {
        var frameNumbers = frames.Select(static frame => frame.Number).ToHashSet();
        return [.. work.Snapshot().Where(interval => frameNumbers.Contains(interval.FrameNumber))];
    }
}
