using Guinevere.Charts;

namespace Turian.Editor.Profiling;

sealed partial class ProfilerPanel
{
    GpuProfileEntry[] gpuDetails = [];
    long gpuDetailsFrame;
    int gpuDetailsVersion;

    void DrawGpuDetails(Gui gui, long frameNumber)
    {
        var history = capture.Viewport.Gpu;
        var version = history.Version;
        if (gui.Pass == Pass.Pass1Build && (frameNumber != gpuDetailsFrame || version != gpuDetailsVersion))
        {
            gpuDetails = history.GetFrame(frameNumber);
            gpuDetailsFrame = frameNumber;
            gpuDetailsVersion = version;
        }

        using (gui.Node(-1, -1, "profiler/gpu-details").Expand().Direction(Axis.Vertical).Gap(Theme.Scale(4)).Enter())
        {
            gui.ScrollY();
            if (gpuDetails.Length == 0)
            {
                Label(gui, "Enable Track GPU and record with the Game panel visible to capture timings.");
                return;
            }

            Label(gui, "GPU time is relative to each submission. Its clock is uncalibrated against CPU time.");
            foreach (var entry in gpuDetails)
            {
                DrawGpuSubmission(gui, entry.Submission);
            }
        }
    }

    static void DrawGpuSubmission(Gui gui, GpuSubmission submission)
    {
        var title = submission.Status switch
        {
            GpuSubmissionStatus.Complete => $"Submission {submission.SubmissionId}",
            GpuSubmissionStatus.TimestampUnsupported => $"Submission {submission.SubmissionId} · Timestamps unsupported",
            _ => $"Submission {submission.SubmissionId} · Timing unavailable",
        };
        Label(gui, title);
        var passes = submission.Passes.Span;
        if (!passes.IsEmpty)
        {
            DrawGpuTimeline(gui, submission.SubmissionId, passes);
            foreach (var pass in passes)
            {
                Label(gui, FormattableString.Invariant($"{pass.Name}   {pass.DurationMilliseconds:0.000} ms"));
            }
        }

        if (!submission.Memory.IsEmpty)
        {
            Label(gui, "Tracked graphics allocations");
            foreach (var memory in submission.Memory.Span)
            {
                Label(gui, FormattableString.Invariant($"{memory.Name}   {memory.Bytes:N0} B"));
            }
        }
    }

    static void DrawGpuTimeline(Gui gui, long submissionId, ReadOnlySpan<GpuPassTiming> passes)
    {
        var rulerHeight = Theme.Scale(17);
        var rowHeight = Theme.Scale(20);
        using (gui.Node(-1, rulerHeight + rowHeight, $"profiler/gpu-chart/{submissionId}").ExpandWidth().Enter())
        {
            if (gui.Pass != Pass.Pass2Render)
            {
                return;
            }
            var end = 0d;
            foreach (var pass in passes)
            {
                end = Math.Max(end, pass.StartMilliseconds + pass.DurationMilliseconds);
            }
            var area = gui.CurrentNode.Rect;
            gui.DrawRect(area, Theme.Panel);
            var range = new ChartRange(0, Math.Max(0.001, end));
            DrawTimeRuler(gui, area, range, rulerHeight);
            var plot = new TimelinePlot(new Rect(area.X, area.Y + rulerHeight, area.W, rowHeight), range, rowHeight);
            for (var i = 0; i < passes.Length; i++)
            {
                var pass = passes[i];
                var color = (i % 3) switch { 0 => Theme.Info, 1 => Theme.Success, _ => Theme.Warning };
                TimelineChart.DrawInterval(gui, plot,
                    new TimelineSpan(pass.StartMilliseconds, pass.StartMilliseconds + pass.DurationMilliseconds,
                        0, color), out _);
            }
        }
    }
}
