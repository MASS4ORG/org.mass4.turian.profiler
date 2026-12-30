using System.Numerics;
using Guinevere.Charts;

namespace Turian.Editor.Profiling;

sealed partial class ProfilerPanel
{
    static void DrawIntervals(Gui gui, TimelinePlot plot, ReadOnlySpan<TimelineSpan> spans,
        ReadOnlySpan<string> labels, int selected = -1)
    {
        for (var i = 0; i < spans.Length; i++)
        {
            if (!TimelineChart.DrawInterval(gui, plot, spans[i], out var bounds))
            {
                continue;
            }
            if (i == selected)
            {
                gui.DrawRectBorder(bounds, Theme.Ink, 1);
            }
            ChartLabels.Draw(gui, new Rect(bounds.X + 3, bounds.Y, bounds.W - 6, bounds.H),
                labels[i], Theme.InkOnAccent, size: Theme.FontSizeSmall, vertical: ChartLabelAlignment.Center);
        }
    }

    static void DrawTimeRuler(Gui gui, Rect area, ChartRange range, float height)
    {
        Span<double> ticks = stackalloc double[32];
        var size = Theme.FontSizeTiny;
        var count = TimeTicks(range, area.W, size * 7, ticks);
        Span<char> label = stackalloc char[32];
        foreach (var tick in ticks[..count])
        {
            var x = area.X + (float)range.Normalize(tick) * area.W;
            gui.DrawLine(new Vector2(x, area.Y), new Vector2(x, area.Y + area.H),
                Theme.Hover);
            if (tick.TryFormat(label[..^3], out var written, "G6", CultureInfo.InvariantCulture))
            {
                " ms".CopyTo(label[written..]);
                ChartLabels.Draw(gui, new Rect(x + 3, area.Y, area.X + area.W - x - 3, height),
                    label[..(written + 3)], Theme.InkDim, size);
            }
        }
    }

    internal static int TimeTicks(ChartRange range, float width, float spacing, Span<double> ticks)
    {
        if (!float.IsFinite(width) || width <= 0 || !float.IsFinite(spacing) || spacing <= 0 || ticks.Length < 2)
        {
            return 0;
        }
        var intervals = (int)Math.Clamp(width / spacing, 1, ticks.Length - 1);
        return CartesianTransforms.GenerateTicks(range, intervals + 1, ticks);
    }
}
