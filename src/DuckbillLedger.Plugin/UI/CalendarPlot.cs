using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace DuckbillLedger.Plugin.UI;

/// <summary>Shared drawing coordinates. The gil chart compares equal-width
/// buckets. Balances and individual asset trends preserve elapsed time.</summary>
internal readonly struct CalendarPlot(Vector2 origin, Vector2 size, float fontSize)
{
    public static float LabelSpace => ImGui.GetFontSize() + 2;

    public float Left => origin.X + 8;
    public float Right => Left + Width;
    public float Width => Math.Max(0, size.X - 16);
    public float Top => origin.Y + 8;
    public float Height => Math.Max(1, size.Y - fontSize - 22);
    public float Bottom => Top + Height;
    public bool InDataArea(float y) => y >= origin.Y && y <= Bottom + 5;

    public float TimeX(DateTimeOffset value, DateTimeOffset from, DateTimeOffset to)
    {
        var ticks = to.UtcTicks - from.UtcTicks;
        if (ticks <= 0) return Left;
        return Left + (float)((value.UtcTicks - from.UtcTicks) / (decimal)ticks) * Width;
    }

    public int Column(float x, int count) =>
        count > 0 && x >= Left && x < Right ? Math.Min(count - 1, (int)((x - Left) / (Width / count))) : -1;

    public float BarHeight(long amount, long maximum, out bool minimum)
    {
        // Keep a positive amount visible next to a much larger payment.
        // Tooltips and tables always use the exact recorded amount.
        var actual = amount > 0 && maximum > 0 ? (float)((decimal)amount / maximum) * Height : 0;
        var marker = Math.Min(Height, Math.Max(2, fontSize * .15f));
        minimum = actual > 0 && actual < marker;
        return minimum ? marker : actual;
    }

    public void Highlight(float start, float finish)
    {
        var draw = ImGui.GetWindowDrawList();
        if (finish > start)
            draw.AddRectFilled(new(start, Top), new(finish, Bottom), ImGui.GetColorU32(ImGuiCol.Text, .10f));
        var x = (start + finish) / 2;
        draw.AddLine(new(x, Top), new(x, Bottom), ImGui.GetColorU32(ImGuiCol.Text, .52f));
    }

    // Use the original offset-bearing local boundaries, including clipped ends.
    // Do not use today's clock or infer date labels from elapsed 24-hour spans.
    public void Axis<T>(ImmutableArray<T> points, Func<T, DateTimeOffset> local, DateTimeOffset end, bool equalSlots = false)
    {
        if (points.IsDefaultOrEmpty || Width < 1) return;
        var draw = ImGui.GetWindowDrawList();
        draw.AddLine(new(Left, Bottom), new(Right, Bottom), ImGui.GetColorU32(ImGuiCol.Border));
        foreach (var mark in Marks(points, local, end, equalSlots, static label => ImGui.CalcTextSize(label).X))
        {
            draw.AddLine(new(mark.X, Top), new(mark.X, Bottom), ImGui.GetColorU32(ImGuiCol.Text, .09f));
            draw.AddLine(new(mark.X, Bottom), new(mark.X, Bottom + 4), ImGui.GetColorU32(ImGuiCol.Text, .52f));
            draw.AddText(ImGui.GetFont(), fontSize, new(mark.TextX, Bottom + 7), ImGui.GetColorU32(ImGuiCol.Text, .84f), mark.Label, 0);
        }
    }

    internal readonly record struct Mark(int Index, float X, float TextX, string Label);

    internal List<Mark> Marks<T>(ImmutableArray<T> points, Func<T, DateTimeOffset> local, DateTimeOffset end, bool equalSlots, Func<string, float> measure)
    {
        var result = new List<Mark>(6);
        var start = local(points[0]);
        var intervals = points.Length - (local(points[^1]) == end ? 1 : 0);
        if (intervals < 1 || start >= end) return result;
        var format = start.Date == end.Date
            ? (start.Offset != end.Offset ? "HH:mm zzz" : end - start < TimeSpan.FromMinutes(2) ? "HH:mm:ss" : "HH:mm")
            : start.Year != end.Year ? "yyyy-MM-dd" : end - start < TimeSpan.FromDays(2) ? "MM-dd HH:mm" : "MM-dd";
        string Text(DateTimeOffset value) => value.ToString(format, CultureInfo.InvariantCulture);
        var first = Text(start);
        var last = Text(end);
        var firstWidth = measure(first);
        var lastWidth = measure(last);
        var gap = Math.Max(6, fontSize * .8f);
        if (firstWidth > Width) return result;
        result.Add(new(0, Left, Left, first));
        if (firstWidth + lastWidth + gap > Width || first == last) return result;
        var rightLimit = Right - lastWidth;
        var capacity = Math.Clamp((int)((Width + gap) / (Math.Max(firstWidth, lastWidth) + gap)), 2, 6);
        var step = Math.Max(1, (intervals + capacity - 2) / (capacity - 1));
        // Keep one calendar step for all marks. When a label would touch the one
        // before it, widen every step instead of leaving an uneven hole.
        for (; step < intervals; step++)
        {
            var previous = Left + firstWidth;
            var fits = true;
            for (var index = step; index < intervals; index += step)
            {
                var value = local(points[index]);
                var x = equalSlots ? Left + Width / intervals * index : TimeX(value, start, end);
                var label = Text(value);
                var width = measure(label);
                var left = x - width / 2;
                if (label == last || left + width + gap > rightLimit) break;
                if (left < previous + gap || label == first) { fits = false; break; }
                result.Add(new(index, x, left, label));
                previous = left + width;
            }
            if (fits) break;
            result.RemoveRange(1, result.Count - 1);
        }
        result.Add(new(intervals, Right, rightLimit, last));
        return result;
    }
}
