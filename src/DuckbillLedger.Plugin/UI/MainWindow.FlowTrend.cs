using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private int flowTrendMetric, flowTrendConfidence;

    private long TrendValue(FlowTrendPoint point)
    {
        var amount = flowTrendConfidence == 0 ? point.Values.Confirmed : point.Values.Estimated;
        return flowTrendMetric switch { 0 => amount.Acquired, 1 => amount.Expended, 2 => amount.ConversionIn, _ => amount.ConversionOut };
    }

    private void DrawFlowTrend(LedgerBrowserState s, StatisticsPage displayed)
    {
        if (s.FlowTrend is not { } trend || trend.Filter != s.Filter || trend.Source.Dataset != displayed.Dataset ||
            trend.Source.Revision != displayed.Revision || trend.Source.Fence != displayed.Fence || trend.Source.Period != displayed.Period ||
            trend.Source.WindowFromUtc != displayed.WindowFromUtc || trend.Source.WindowToUtc != displayed.WindowToUtc ||
            trend.Source.CalendarRules != displayed.CalendarRules) return;
        ImGui.Separator();
        ImGui.TextWrapped($"{T(TextKey.ShowFlowTrend)} · {AssetCaption(trend.Asset, trend.Name, s)} · {Cause(trend.Cause)} · {T(trend.IsCurrency ? TextKey.TrendCurrency : TextKey.TrendItems)}");
        ViewHelp(TextKey.FlowTrendNotice);
        var metrics = new[] { T(TextKey.Acquired), T(TextKey.Expended), T(TextKey.TrendConversionIn), T(TextKey.TrendConversionOut) };
        var confidences = new[] { T(TextKey.Confirmed), T(TextKey.Estimated) };
        ViewCombo(TextKey.TrendMetric,"TrendMetric",ref flowTrendMetric,metrics);
        ViewCombo(TextKey.CauseConfidence,"TrendConfidence",ref flowTrendConfidence,confidences);
        var maximum = trend.Points.Max(TrendValue);
        ImGui.TextWrapped($"{confidences[flowTrendConfidence]} · {metrics[flowTrendMetric]} · 0 ~ {maximum:N0}");
        var origin = ImGui.GetCursorScreenPos(); var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), Math.Max(120,ImGui.GetFontSize()*9) + CalendarPlot.LabelSpace);
        ImGui.InvisibleButton("###FlowTrendPlot", size);
        var draw = ImGui.GetWindowDrawList();
        var plot = new CalendarPlot(origin, size, ImGui.GetFontSize());
        var bar = ImGui.GetColorU32(ImGuiCol.PlotHistogram);
        var empty = ImGui.GetColorU32(ImGuiCol.TextDisabled);
        var mouse = ImGui.GetMousePos();
        var active = ImGui.IsItemHovered() && plot.InDataArea(mouse.Y);
        FlowTrendPoint? hovered = null;
        var tiny = false;
        plot.Axis(trend.Points, static p => p.Values.FromLocal, trend.Points[^1].Values.ToLocal);
        foreach (var point in trend.Points)
        {
            var row = point.Values;
            var value = TrendValue(point);
            var x = plot.TimeX(row.FromUtc, displayed.WindowFromUtc, displayed.WindowToUtc);
            var finish = plot.TimeX(row.ToUtc, displayed.WindowFromUtc, displayed.WindowToUtc);
            var y = plot.Bottom - plot.BarHeight(value, maximum, out var minimum);
            // Match the actual half-open interval, including unequal partial days.
            if (active && mouse.X >= x && mouse.X < finish)
            {
                plot.Highlight(x, finish);
                hovered = point;
                tiny = minimum;
            }
            var middle = (x + finish) / 2;
            if (value > 0)
            {
                var width = Math.Max(1,Math.Min(finish-x-1,ImGui.GetFontSize()*1.2f));
                draw.AddRectFilled(new(middle-width/2,y),new(middle+width/2,plot.Bottom),bar);
            }
            else draw.AddCircleFilled(new(middle, y), Math.Clamp((finish-x)*.42f, 1, 2), point.HasRecords ? bar : empty);
        }
        if (hovered is { } selected)
        {
            var row = selected.Values;
            var clicked = ImGui.IsItemClicked();
            ImGui.BeginTooltip();
            try
            {
                ImGui.TextUnformatted($"{row.FromLocal:yyyy-MM-dd HH:mm zzz} ~ {row.ToLocal:yyyy-MM-dd HH:mm zzz}");
                ImGui.TextUnformatted($"{confidences[flowTrendConfidence]} · {metrics[flowTrendMetric]} {TrendValue(selected):N0}");
                ImGui.TextUnformatted($"{T(TextKey.StatisticsUnresolved)} {row.UnresolvedLegs:N0} · {T(TextKey.StatisticsTransfers)} {row.TransferLegs:N0}");
                if (tiny) ImGui.TextWrapped(T(TextKey.TrendSmallBar));
                if (!selected.HasRecords) ImGui.TextWrapped(T(TextKey.NoTrendRecords));
                if (selected.HasRecords) ImGui.TextWrapped(T(TextKey.TrendClickHistory));
            }
            finally { ImGui.EndTooltip(); }
            if (!s.Busy && s.Restore is null && clicked && selected.HasRecords)
                OpenRelatedHistory(s, s.Filter.ForStatistics(row), HistoryOrigin.FinancialStatistics);
        }
        ImGui.TextWrapped($"{trend.Points[0].Values.FromLocal:yyyy-MM-dd HH:mm zzz} ~ {trend.Points[^1].Values.ToLocal:yyyy-MM-dd HH:mm zzz}");
    }
}
