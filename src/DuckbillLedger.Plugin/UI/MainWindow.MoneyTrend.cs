using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private int moneyTrendPeriod;
    private bool unresolvedTrend;
    private WeakReference<MoneyFlowSnapshot>? moneyTrendAttempt;
    private StatisticsPeriod? moneyTrendAttemptPeriod;

    private FlowCause? moneyTrendSource;
    private Guid? trendDataset, trendRevision;
    private MoneyTrendSnapshot? sourceChartInput, sourceChart;
    private long sourceWindowIn, sourceWindowOut, sourceWindowLegs;
    private bool hiddenEstimateWindow;

    private MoneyTrendSnapshot SelectChartSource(LedgerBrowserState s, MoneyFlowSnapshot money, MoneyTrendSnapshot chart)
    {
        // A source is an explicit choice, independent of the sort order of the dashboard table.
        // Switching the estimate toggle may intentionally leave a chart with no eligible legs.
        if (trendDataset != chart.Dataset || trendRevision != chart.Revision)
        {
            moneyTrendSource = null;
            unresolvedTrend = false;
            trendDataset = chart.Dataset;
            trendRevision = chart.Revision;
        }
        if (money.Sources.IsDefaultOrEmpty)
        {
            moneyTrendSource = null;
            sourceChart = sourceChartInput = null;
            return chart;
        }
        var selected = 0;
        var choices = new string[money.Sources.Length + 1];
        choices[0] = T(TextKey.MoneyTrendAllSources);
        for (var i = 0; i < money.Sources.Length; i++)
        {
            var row = money.Sources[i];
            choices[i + 1] = Cause(row.Cause);
            if (row.Cause == moneyTrendSource) selected = i + 1;
        }
        ImGui.TextDisabled(T(TextKey.MoneyTrendSource));
        ImGui.SetNextItemWidth(Math.Max(1,Math.Min(ImGui.GetContentRegionAvail().X,ImGui.GetFontSize()*24)));
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try { GameThemeChrome.Combo("###MoneyTrendSource", ref selected, choices, choices.Length); }
        finally { ImGui.EndDisabled(); }
        moneyTrendSource = selected > 0 ? money.Sources[selected-1].Cause : null;
        if (moneyTrendSource is not { } cause)
        {
            sourceChart = sourceChartInput = null;
            return chart;
        }
        if (!ReferenceEquals(chart, sourceChartInput) || sourceChart?.SelectedSource != cause || sourceChart.IncludesEstimates != moneyEstimates)
        {
            sourceChart = chart.ForSource(cause, moneyEstimates);
            sourceChartInput = chart;
            sourceWindowIn = sourceChart.Points.Sum(p => p.Amounts.Income(moneyEstimates));
            sourceWindowOut = sourceChart.Points.Sum(p => p.Amounts.Expense(moneyEstimates));
            sourceWindowLegs = sourceChart.Points.Sum(p => p.FlowLegs);
            hiddenEstimateWindow = !moneyEstimates && sourceWindowLegs == 0 &&
                chart.Sources.Any(row => row.Cause == cause && row.EstimatedLegs > 0);
        }
        ViewParagraph($"{T(TextKey.MoneyTrendWindow)} · {Cause(cause)} · {T(TextKey.MoneyTrendSourceLegs)} {sourceWindowLegs:N0}");
        ViewParagraph($"{T(TextKey.MoneyPeriodIncome)} {sourceWindowIn:N0} · {T(TextKey.MoneyPeriodExpense)} {sourceWindowOut:N0} · {T(TextKey.MoneyClassifiedNet)} {(sourceWindowIn-sourceWindowOut).ToString("+#,0;-#,0;±0",CultureInfo.CurrentCulture)}");
        if (hiddenEstimateWindow) ViewParagraph(T(TextKey.MoneyTrendHiddenEstimates));
        return sourceChart;
    }

    private void RequestMoneyTrend(MoneyFlowSnapshot money)
    {
        if (!browser.TryLoadMoneyTrend(money, (StatisticsPeriod)moneyTrendPeriod)) return;
        moneyTrendAttempt = new(money); moneyTrendAttemptPeriod = (StatisticsPeriod)moneyTrendPeriod;
    }

    private void DrawMoneyTrend(LedgerBrowserState s, MoneyFlowSnapshot money)
    {
        ImGui.Separator(); ImGui.TextUnformatted(T(TextKey.MoneyTrendTitle));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.MoneyTrendNotice));
        var labels = new[] { T(TextKey.StatisticsDay), T(TextKey.StatisticsWeek), T(TextKey.StatisticsMonth) };
        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        ImGui.TextDisabled(T(TextKey.StatisticsPeriod));
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try
        {
            var refreshWidth = ImGui.CalcTextSize(T(TextKey.Refresh)).X + ImGui.GetStyle().FramePadding.X*2;
            ImGui.SetNextItemWidth(Math.Max(ImGui.GetFontSize()*4,Math.Min(ImGui.GetFontSize()*14,
                ImGui.GetContentRegionAvail().X-refreshWidth-ImGui.GetStyle().ItemSpacing.X)));
            if (GameThemeChrome.Combo("###MoneyTrendPeriod", ref moneyTrendPeriod, labels, labels.Length))
            { RequestMoneyTrend(money); return; }
            MoneyTrendSameLine(TextKey.Refresh,right,true);
            if (Button(TextKey.Refresh, "MoneyTrendReload")) { RequestMoneyTrend(money); return; }
        }
        finally { ImGui.EndDisabled(); }
        if (s.MoneyTrend is not { } trend || !trend.Matches(money) || trend.Period != (StatisticsPeriod)moneyTrendPeriod)
        {
            var attempted = moneyTrendAttempt is not null && moneyTrendAttempt.TryGetTarget(out var previous) &&
                ReferenceEquals(previous, money) && moneyTrendAttemptPeriod == (StatisticsPeriod)moneyTrendPeriod;
            if (!s.Busy && s.Restore is null && !attempted) RequestMoneyTrend(money);
            ImGui.TextWrapped(T(TextKey.ViewNotLoaded)); return;
        }
        trend = SelectChartSource(s, money, trend);
        var filtered = trend.SelectedSource.HasValue;
        if (filtered) unresolvedTrend = false;
        else
        {
            ImGui.BeginDisabled(s.Busy || s.Restore is not null);
            try { ImGui.Checkbox(T(TextKey.MoneyTrendUnresolved)+"###UnresolvedTrend",ref unresolvedTrend); }
            finally { ImGui.EndDisabled(); }
        }
        var increase = unresolvedTrend ? TextKey.UnresolvedReviewIn : TextKey.MoneyPeriodIncome;
        var decrease = unresolvedTrend ? TextKey.UnresolvedReviewOut : TextKey.MoneyPeriodExpense;
        long Up(MoneyTrendPoint p) => unresolvedTrend ? p.UnresolvedIn : p.Amounts.Income(moneyEstimates);
        long Down(MoneyTrendPoint p) => unresolvedTrend ? p.UnresolvedOut : p.Amounts.Expense(moneyEstimates);
        bool CanOpen(MoneyTrendPoint p) => unresolvedTrend ? p.HasUnresolvedGil() : p.HasEvidence;
        HistoryFilter? Target(MoneyTrendPoint p) => unresolvedTrend ? trend.UnresolvedHistory(p) : trend.History(p);
        string Value(MoneyTrendPoint p, long value) =>
            unresolvedTrend && !p.HasUnresolvedGil() ? "—" : value.ToString("N0",CultureInfo.CurrentCulture);
        if (unresolvedTrend)
            ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.MoneyTrendUnresolvedWindow),
                trend.Points.Sum(p=>p.UnresolvedIn),trend.Points.Sum(p=>p.UnresolvedOut)));
        ViewParagraph($"{trend.Points[0].FromLocal:yyyy-MM-dd HH:mm zzz} ~ {trend.Points[^1].ToLocal:yyyy-MM-dd HH:mm zzz}");
        ImGui.BeginDisabled(s.Busy || s.Restore is not null || trend.OlderWindowToUtc is null);
        try { if (Button(TextKey.OlderStatistics, "MoneyTrendOlder")) { browser.TryNextMoneyTrend(s); return; } }
        finally { ImGui.EndDisabled(); }
        if (!trend.NewerWindowEnds.IsEmpty)
        {
            MoneyTrendSameLine(TextKey.NewerWindow, right, true);
            ImGui.BeginDisabled(s.Busy || s.Restore is not null);
            try { if (Button(TextKey.NewerWindow, "MoneyTrendNewer")) { browser.TryNextMoneyTrend(s, newer: true); return; } }
            finally { ImGui.EndDisabled(); }
        }
        MoneyTrendSameLine(TextKey.MoneyTrendLatest,right,true); ImGui.BeginDisabled(s.Busy || s.Restore is not null || trend.WindowToUtc == trend.Range.ToUtc);
        try { if (Button(TextKey.MoneyTrendLatest, "MoneyTrendLatest")) { browser.TryNextMoneyTrend(s, first: true); return; } }
        finally { ImGui.EndDisabled(); }
        DrawMoneyExport(s, MoneyCsvKind.Trend, trend);
        var income = ImGui.GetColorU32(unresolvedTrend ? LedgerColors.Information : LedgerColors.Income);
        var expense = ImGui.GetColorU32(unresolvedTrend ? LedgerColors.Accent : LedgerColors.Expense);
        ImGui.TextColored(income,T(increase)); MoneyTrendSameLine(decrease,right,false);
        ImGui.TextColored(expense,T(decrease));
        ViewParagraph(T(unresolvedTrend ? TextKey.MoneyTrendUnresolvedLegend :
            filtered ? TextKey.MoneyTrendSourceLegend : TextKey.MoneyTrendEvidenceLegend));
        var maximum = trend.Points.Max(point => Math.Max(Up(point),Down(point)));
        ImGui.TextUnformatted($"0 ~ {maximum:N0}");
        var origin = ImGui.GetCursorScreenPos(); var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), Math.Max(120,ImGui.GetFontSize()*9) + CalendarPlot.LabelSpace);
        ImGui.InvisibleButton("###MoneyTrendPlot", size);
        var clicked = ImGui.IsItemClicked();
        var draw = ImGui.GetWindowDrawList();
        var plot = new CalendarPlot(origin, size, ImGui.GetFontSize());
        var stride = plot.Width / trend.Points.Length;
        var mouse = ImGui.GetMousePos();
        var index = ImGui.IsItemHovered() && plot.InDataArea(mouse.Y) ? plot.Column(mouse.X, trend.Points.Length) : -1;
        var tiny = false;
        draw.PushClipRect(origin, origin + size, true);
        try
        {
            plot.Axis(trend.Points, static p => p.FromLocal, trend.Points[^1].ToLocal, equalSlots: true);
            if (index >= 0) plot.Highlight(plot.Left + index * stride, plot.Left + (index+1) * stride);
            for (var i = 0; i < trend.Points.Length && stride > 0; i++)
            {
                var point = trend.Points[i];
                var middle = plot.Left + (i + .5f) * stride;
                void Bar(long value, bool down, uint color)
                {
                    if (value <= 0 || maximum == 0) return;
                    var barHeight = plot.BarHeight(value, maximum, out var minimum);
                    if (minimum && index == i) tiny = true;
                    var width = Math.Min(stride * .45f, Math.Max(1, Math.Min(stride * .36f, ImGui.GetFontSize()*1.2f)));
                    var gap = Math.Min(2, stride * .08f);
                    var x = middle + (down ? gap / 2 : -width - gap / 2);
                    draw.AddRectFilled(new(x, plot.Bottom - barHeight), new(x + width, plot.Bottom), color);
                }
                var up = Up(point);
                var down = Down(point);
                Bar(up, false, income); Bar(down, true, expense);
                if (up == 0 && down == 0)
                {
                    var evidence = unresolvedTrend ? point.HasUnresolvedGil() : point.HasEvidence;
                    draw.AddCircleFilled(new(middle, plot.Bottom), evidence ? Math.Clamp(stride * .42f, 1, 2) : 1,
                        ImGui.GetColorU32(evidence ? ImGuiCol.Text : ImGuiCol.TextDisabled));
                }
            }
        }
        finally { draw.PopClipRect(); }
        if (index >= 0)
        {
            var point = trend.Points[index];
            ImGui.BeginTooltip();
            try
            {
                DrawMoneyTrendPoint(point);
                if (tiny) ImGui.TextWrapped(T(TextKey.TrendSmallBar));
                if (CanOpen(point)) ImGui.TextWrapped(T(unresolvedTrend ? TextKey.MoneyTrendSelectUnresolved :
                    filtered ? TextKey.MoneyTrendSelectSource : TextKey.MoneyTrendSelectWallet));
            }
            finally { ImGui.EndTooltip(); }
            if (clicked && !s.Busy && s.Restore is null && CanOpen(point) && Target(point) is { } target)
            {
                OpenRelatedHistory(s,target);
                return;
            }
        }
        if (!GameThemeChrome.Disclosure(T(TextKey.MoneyTrendValues) + "###MoneyTrendValues")) return;
        var valuesHeight = (Math.Min(trend.Points.Length,8)+1)*(ImGui.GetFrameHeight()+ImGui.GetStyle().CellPadding.Y*2)+ImGui.GetStyle().ScrollbarSize;
        string Interval(MoneyTrendPoint point) => $"{point.FromLocal:yyyy-MM-dd HH:mm} ~ {point.ToLocal:MM-dd HH:mm}";
        float Width(TextKey header,IEnumerable<string> cells) => Math.Max(ImGui.CalcTextSize(T(header)).X,cells.Select(cell=>ImGui.CalcTextSize(cell).X).DefaultIfEmpty(0).Max());
        var netLabel = unresolvedTrend ? TextKey.MoneyTrendUnresolvedNet : filtered ? TextKey.MoneyClassifiedNet : TextKey.ObservedNet;
        string NetAmount(MoneyTrendPoint point) => unresolvedTrend ? UnresolvedNet(point) :
            (filtered ? point.Amounts.Net(moneyEstimates) : point.ObservedNet)?.ToString("+#,0;-#,0;±0",CultureInfo.CurrentCulture) ?? T(TextKey.Unknown);
        var valueColumns = new[] {
            Width(TextKey.StatisticsPeriod,trend.Points.Select(Interval)),
            Width(increase,trend.Points.Select(p=>Value(p,Up(p)))),
            Width(decrease,trend.Points.Select(p=>Value(p,Down(p)))),
            Width(netLabel,trend.Points.Select(NetAmount)),
            Width(TextKey.ViewState, trend.Points.Select(MoneyTrendEvidence)),
            ImGui.CalcTextSize(T(TextKey.RelatedHistory)).X+ImGui.GetStyle().FramePadding.X*2 };
        if (!filtered && !unresolvedTrend && trend.Points.Any(p => trend.Records(p).Any))
            valueColumns[5] += ImGui.CalcTextSize(T(TextKey.WalletRecordMenu)).X + ImGui.GetStyle().FramePadding.X*2 + ImGui.GetStyle().ItemSpacing.X;
        var valuesWidth=valueColumns.Sum()+ImGui.GetStyle().CellPadding.X*12;
        var valuesViewport = ImGui.GetContentRegionAvail().X;
        // Digits line up when every amount ends at the same edge.
        void Number(string value)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(value).X));
            ImGui.TextUnformatted(value);
        }
        if (ImGui.BeginTable(unresolvedTrend ? "UnresolvedTrendValues" : "MoneyTrendValues", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
                new Vector2(0, valuesHeight), valuesWidth))
        {
            try
            {
                ImGui.TableSetupScrollFreeze(valueColumns[0] + ImGui.GetFontSize() * 8 < valuesViewport ? 1 : 0,1);
                ImGui.TableSetupColumn(T(TextKey.StatisticsPeriod),ImGuiTableColumnFlags.WidthFixed,valueColumns[0]);
                ImGui.TableSetupColumn(T(increase),ImGuiTableColumnFlags.WidthFixed,valueColumns[1]);
                ImGui.TableSetupColumn(T(decrease),ImGuiTableColumnFlags.WidthFixed,valueColumns[2]);
                ImGui.TableSetupColumn(T(netLabel),ImGuiTableColumnFlags.WidthFixed,valueColumns[3]);
                ImGui.TableSetupColumn(T(TextKey.ViewState),ImGuiTableColumnFlags.WidthFixed,valueColumns[4]);
                ImGui.TableSetupColumn(T(TextKey.RelatedHistory),ImGuiTableColumnFlags.WidthFixed,valueColumns[5]); ImGui.TableHeadersRow();
                // Act after the last row. Leaving early dropped the rows below for a frame and moved the scroll position.
                HistoryFilter? history = null; var opened = false;
                foreach (var point in trend.Points)
                {
                    ImGui.PushID(point.FromUtc.UtcTicks.ToString(CultureInfo.InvariantCulture));
                    try
                    {
                        ImGui.TableNextRow(); ImGui.TableNextColumn();
                        ImGui.TextUnformatted(Interval(point));
                        if (ImGui.IsItemHovered()) { ImGui.BeginTooltip(); try { DrawMoneyTrendPoint(point); } finally { ImGui.EndTooltip(); } }
                        ImGui.TableNextColumn(); Number(Value(point,Up(point)));
                        ImGui.TableNextColumn(); Number(Value(point,Down(point)));
                        ImGui.TableNextColumn(); Number(NetAmount(point));
                        ImGui.TableNextColumn(); ImGui.TextUnformatted(MoneyTrendEvidence(point));
                        if (ImGui.IsItemHovered()) { ImGui.BeginTooltip(); try { DrawMoneyTrendPoint(point); } finally { ImGui.EndTooltip(); } }
                        ImGui.TableNextColumn(); ImGui.BeginDisabled(s.Busy || s.Restore is not null || !CanOpen(point));
                        try
                        {
                            if (Button(TextKey.RelatedHistory, "MoneyTrendHistory")) history = Target(point);
                        }
                        finally { ImGui.EndDisabled(); }
                        if (!filtered && !unresolvedTrend && DrawWalletRecords(s, trend.Records(point), "IntervalRecords", true)) opened = true;
                    }
                    finally { ImGui.PopID(); }
                }
                if (history is not null && !opened) OpenRelatedHistory(s,history);
            }
            finally { ImGui.EndTable(); }
        }
    }

    private void MoneyTrendSameLine(TextKey key, float right, bool button)
    {
        var width=ImGui.CalcTextSize(T(key)).X+(button?ImGui.GetStyle().FramePadding.X*2:0);
        if(ImGui.GetItemRectMax().X+ImGui.GetStyle().ItemSpacing.X+width<=right) ImGui.SameLine();
    }

    private string MoneyTrendEvidence(MoneyTrendPoint point) => T(
        moneyTrendSource is not null ? point.HasEvidence ? TextKey.MoneyTrendSourceRecords : TextKey.MoneyTrendNoSource :
        !point.HasEvidence ? TextKey.MoneyTrendNoEvidence :
        point.GapRecords > 0 || point.UnappliedValues > 0 || point.UnprovenQuantityValues > 0 ? TextKey.MoneyTrendIncompleteEvidence :
        point.ComparedValues == 0 && point.FlowLegs == 0 ? TextKey.BaselineObservation : TextKey.MoneyTrendRecordedEvidence);

    private static string UnresolvedNet(MoneyTrendPoint point) => !point.HasUnresolvedGil() ? "—" :
        (point.UnresolvedIn-point.UnresolvedOut).ToString("+#,0;-#,0;±0",CultureInfo.CurrentCulture);

    private void DrawMoneyTrendPoint(MoneyTrendPoint point)
    {
        ImGui.TextUnformatted($"{point.FromLocal:yyyy-MM-dd HH:mm zzz} ~ {point.ToLocal:yyyy-MM-dd HH:mm zzz}");
        if (unresolvedTrend)
        {
            if (point.HasUnresolvedGil())
                ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture,T(TextKey.MoneyTrendUnresolvedRow),
                    point.UnresolvedIn,point.UnresolvedOut,UnresolvedNet(point)));
            else ImGui.TextUnformatted(T(TextKey.MoneyTrendUnresolvedEmpty));
            ImGui.TextUnformatted(MoneyTrendEvidence(point));
            return;
        }
        ImGui.TextUnformatted($"{T(TextKey.MoneyPeriodIncome)} {point.Amounts.Income(moneyEstimates):N0} · {T(TextKey.MoneyPeriodExpense)} {point.Amounts.Expense(moneyEstimates):N0}");
        ImGui.TextUnformatted($"{T(TextKey.Confirmed)} +{point.Amounts.ConfirmedIncome:N0}/-{point.Amounts.ConfirmedExpense:N0} · {T(TextKey.Estimated)} +{point.Amounts.EstimatedIncome:N0}/-{point.Amounts.EstimatedExpense:N0}");
        if (moneyTrendSource is { } cause)
        {
            ImGui.TextUnformatted($"{Cause(cause)} · {T(TextKey.MoneyTrendSourceLegs)} {point.FlowLegs:N0}");
            ImGui.TextUnformatted($"{T(TextKey.MoneyClassifiedNet)} {point.Amounts.Net(moneyEstimates).ToString("+#,0;-#,0;±0",CultureInfo.CurrentCulture)}");
            if (!point.HasEvidence) ImGui.TextUnformatted(T(TextKey.MoneyTrendNoSource));
            return;
        }
        ImGui.TextWrapped($"{T(TextKey.MoneyUnresolved)} +{point.UnresolvedIn:N0}/-{point.UnresolvedOut:N0} · {T(TextKey.PeriodGapRecords)} {point.GapRecords:N0} · {T(TextKey.BaselineValues)} {point.BaselineValues:N0}");
        ImGui.TextWrapped($"{T(TextKey.ObservedNet)} {point.ObservedNet?.ToString("+#,0;-#,0;±0",CultureInfo.CurrentCulture) ?? T(TextKey.Unknown)} · {T(TextKey.MoneyDifference)} {point.Difference(moneyEstimates)?.ToString("+#,0;-#,0;±0",CultureInfo.CurrentCulture) ?? T(TextKey.Unknown)}");
        if (point.MovedIn + point.MovedOut > 0) ImGui.TextWrapped($"{T(TextKey.CauseRetainerTransfer)} +{point.MovedIn:N0} / -{point.MovedOut:N0}");
        if (point.UnprovenQuantityValues > 0)
            ImGui.TextWrapped(string.Format(CultureInfo.CurrentCulture, T(TextKey.MoneyUnprovenQuantityValues), point.UnprovenQuantityValues));
        if (!point.HasEvidence) ImGui.TextWrapped(T(TextKey.NoTrendRecords));
    }

}
