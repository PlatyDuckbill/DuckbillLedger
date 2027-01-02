using System.Globalization;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private WeakReference<DashboardSnapshot>? comparisonSource;
    private float comparisonReturnScroll;
    private bool comparisonOpening;
    private int comparisonMetric = (int)MoneyComparisonMetric.Net;
    private MoneyComparison? displayedComparison;
    private bool comparisonEstimates;
    private MoneyComparisonMetric displayedMetric;
    private MoneyComparisonLine[] comparisonLines = [];

    private void DrawComparisonButton(LedgerBrowserState s, MoneyFlowSnapshot money)
    {
        var available = MoneyComparisonPeriods.From(money.Range, s.MoneyPeriod, TimeZoneInfo.Local) is not null;
        ImGui.BeginDisabled(!available || s.Busy || s.Restore is not null);
        try
        {
            if (Button(TextKey.CompareGil, "CompareMoney") && s.Dashboard is { } owner && browser.TryLoadMoneyComparison(s))
            {
                comparisonSource = new(owner);
                comparisonReturnScroll = ImGui.GetScrollY();
                comparisonOpening = true;
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(T(available ? TextKey.CompareGilNotice :
                    s.MoneyPeriod == MoneyPeriodPreset.AllTime ? TextKey.CompareAllTime : s.MoneyPeriod == MoneyPeriodPreset.ThisSession ? TextKey.CompareSession : TextKey.CompareNoPrior));
        }
        finally { ImGui.EndDisabled(); }
    }

    private bool ShowMoneyComparison(LedgerBrowserState s)
    {
        var sameView = comparisonSource is { } reference && reference.TryGetTarget(out var owner) &&
            ReferenceEquals(owner, s.Dashboard);
        if (s.PeriodComparison is not { } comparison)
        {
            if (!s.Busy && comparisonSource is not null && s.HistoryReturn?.PeriodComparison is null)
            {
                if (sameView && !comparisonOpening) ImGui.SetScrollY(comparisonReturnScroll);
                comparisonOpening = false;
                comparisonSource = null;
                displayedComparison = null;
                comparisonLines = [];
            }
            return false;
        }
        if (s.Dashboard is not { } view || !ReferenceEquals(s.MoneyFlow, comparison.Current) ||
            view.Dataset != comparison.Current.Dataset || view.Revision != comparison.Current.Revision ||
            view.Fence != comparison.Current.Fence || comparison.Current.Range != s.Filter.Range ||
            comparison.Current.Wallet != new LedgerDomain("character", s.Character.ContentId, 2000))
        { ViewParagraph(T(TextKey.ViewNotLoaded)); return true; }
        if (comparisonOpening && sameView) { ImGui.SetScrollY(0); comparisonOpening = false; }
        if (!ImGui.BeginTable("ComparisonBody",1,ImGuiTableFlags.NoPadOuterX,new(-ImGui.GetStyle().ScrollbarSize-2,0))) return true;
        try
        {
            ImGui.TableNextColumn();
            var blocked = s.Busy || s.Restore is not null;
            ImGui.BeginDisabled(blocked);
            try
            {
                if (Button(TextKey.ReturnDashboard,"BackFromCompare")) { browser.TryCloseMoneyComparison(s); return true; }
                ViewSameLine(TextKey.CompareGil);
                ViewParagraph($"{T(TextKey.CompareGil)} · #{view.Fence}");
                ImGui.Checkbox(T(TextKey.MoneyIncludeEstimates)+"###CompareEstimates",ref moneyEstimates);
                DrawMoneyExport(s, MoneyCsvKind.Comparison);
            }
            finally { ImGui.EndDisabled(); }
            var rule = comparison.Periods.Basis switch
            {
                MoneyComparisonBasis.PreviousDay => TextKey.CompareDay,
                MoneyComparisonBasis.PreviousWeek => TextKey.CompareWeek,
                MoneyComparisonBasis.MonthToDate => TextKey.CompareMonth,
                MoneyComparisonBasis.ShorterMonth => TextKey.CompareShortMonth,
                MoneyComparisonBasis.FullMonth => TextKey.CompareWholeMonth,
                _ => TextKey.CompareDuration
            };
            ViewParagraph(T(rule) + " · " + T(TextKey.CompareGilNotice));
            var wide = ImGui.GetContentRegionAvail().X >= ImGui.GetFontSize()*54;
            if (ImGui.BeginTable("ComparisonDates",wide ? 2 : 1,ImGuiTableFlags.NoPadOuterX))
            {
                try
                {
                    ImGui.TableNextColumn();
                    if (DrawComparedPeriod(s, comparison, false)) return true;
                    ImGui.TableNextColumn();
                    if (DrawComparedPeriod(s, comparison, true)) return true;
                }
                finally { ImGui.EndTable(); }
            }
            ImGui.Separator();
            var labels = new[] {T(TextKey.MoneyPeriodIncome),T(TextKey.MoneyPeriodExpense),T(TextKey.MoneyClassifiedNet)};
            var totals = new MoneyComparisonAmounts[labels.Length];
            for (var i=0; i<labels.Length; i++) totals[i] = comparison.Total((MoneyComparisonMetric)i, moneyEstimates);
            DrawComparedLines(s, comparison, labels, totals, null);
            ViewParagraph(T(comparison.CanCalculateChange ? TextKey.CompareChangeRule : TextKey.ComparePartial));
            ImGui.Separator();
            ImGui.BeginDisabled(blocked);
            try { ViewCombo(TextKey.CompareMetric, "CompareMetric", ref comparisonMetric, labels); }
            finally { ImGui.EndDisabled(); }
            var metric = (MoneyComparisonMetric)comparisonMetric;
            if (!ReferenceEquals(displayedComparison,comparison) || comparisonEstimates != moneyEstimates || displayedMetric != metric)
            {
                comparisonLines = comparison.Lines(metric,moneyEstimates).ToArray();
                displayedComparison = comparison;
                comparisonEstimates = moneyEstimates;
                displayedMetric = metric;
            }
            if (comparisonLines.Length == 0)
            {
                var hidden = !moneyEstimates && comparison.Lines(metric,true).Length != 0;
                ViewParagraph(T(hidden ? TextKey.CompareHidden : TextKey.CompareNoAmount));
                return true;
            }
            ViewParagraph(T(TextKey.CompareSourceNotice));
            DrawComparedLines(s, comparison, comparisonLines.Select(line=>Cause(line.Cause)).ToArray(),
                comparisonLines.Select(line=>line.Amounts).ToArray(), comparisonLines);
        }
        finally { ImGui.EndTable(); }
        return true;
    }

    private bool DrawComparedPeriod(LedgerBrowserState s, MoneyComparison comparison, bool selected)
    {
        var period = selected ? comparison.Current : comparison.Previous;
        var title = selected ? TextKey.CompareSelected : TextKey.CompareEarlier;
        var from = TimeZoneInfo.ConvertTime(period.Range.FromUtc, comparison.Periods.Calendar);
        var to = TimeZoneInfo.ConvertTime(period.Range.ToUtc, comparison.Periods.Calendar);
        ViewParagraph($"{T(title)} · {from:yyyy-MM-dd HH:mm:ss zzz} ~ {to:yyyy-MM-dd HH:mm:ss zzz}");
        var status = MoneyComparison.Incomplete(period) ? TextKey.MoneyTrendIncompleteEvidence :
            MoneyComparison.HasActivity(period) ? TextKey.CompareRecorded :
            period.BaselineValues > 0 ? TextKey.BaselineObservation : TextKey.CompareNoActivity;
        ViewParagraph(period.ObservedNet is { } observed
            ? $"{T(status)} · {T(TextKey.ObservedNet)} {observed:+#,0;-#,0;±0}"
            : T(status));
        if (period.UnresolvedIn > 0 || period.UnresolvedOut > 0)
            ViewParagraph($"{T(TextKey.MoneyUnresolved)} +{period.UnresolvedIn:N0} / -{period.UnresolvedOut:N0}");
        if (MoneyComparison.Incomplete(period))
        {
            ViewParagraph($"{T(TextKey.PeriodGapRecords)} {period.GapRecords:N0} · {T(TextKey.UnappliedValues)} {period.UnappliedValues:N0}");
            if (period.UnprovenQuantityValues > 0)
                ViewParagraph(string.Format(CultureInfo.CurrentCulture, T(TextKey.MoneyUnprovenQuantityValues), period.UnprovenQuantityValues));
        }
        ImGui.PushID(selected ? "SelectedPeriod" : "EarlierPeriod");
        try
        {
            var all = period.History();
            ImGui.BeginDisabled(s.Busy || s.Restore is not null || !comparison.OffersHistory(all));
            try
            {
                if (Button(TextKey.MoneyAllHistory,selected ? "SelectedWallet" : "EarlierWallet"))
                { OpenRelatedHistory(s,all); return true; }
            }
            finally { ImGui.EndDisabled(); }
            if (period.UnresolvedIn > 0 || period.UnresolvedOut > 0)
            {
                ViewSameLine(TextKey.MoneyUnresolvedHistory);
                ImGui.BeginDisabled(s.Busy || s.Restore is not null);
                try
                {
                    if (Button(TextKey.MoneyUnresolvedHistory,selected ? "SelectedUnknown" : "EarlierUnknown"))
                    { OpenRelatedHistory(s,period.UnresolvedHistory()); return true; }
                }
                finally { ImGui.EndDisabled(); }
            }
            if (DrawWalletRecords(s, period.Records(), selected ? "SelectedRecords" : "EarlierRecords")) return true;
        }
        finally { ImGui.PopID(); }
        return false;
    }

    private void DrawComparedLines(LedgerBrowserState s, MoneyComparison comparison, string[] labels,
        MoneyComparisonAmounts[] amounts, MoneyComparisonLine[]? sources)
    {
        var unknown = T(TextKey.Unknown);
        var headings = new[]{sources is null ? TextKey.CompareMetric : TextKey.MoneySource,TextKey.CompareEarlier,
            TextKey.CompareSelected,TextKey.CompareDifference,TextKey.ComparePreviousHistory,TextKey.CompareSelectedHistory};
        var cells = amounts.Select((row,i) => new[]{labels[i],row.Previous?.ToString("N0") ?? unknown,
            row.Current?.ToString("N0") ?? unknown, row.Change?.ToString("+#,0;-#,0;±0",CultureInfo.CurrentCulture) ?? unknown}).ToArray();
        var columns = sources is null ? 4 : 6;
        var widths = new float[columns];
        for (var i = 0; i < columns; i++)
        {
            widths[i] = ImGui.CalcTextSize(T(headings[i])).X;
            if (i < 4)
                foreach (var row in cells) widths[i] = Math.Max(widths[i], ImGui.CalcTextSize(row[i]).X);
            else widths[i] += ImGui.GetStyle().FramePadding.X * 2;
        }
        var required = widths.Sum()+columns*(ImGui.GetStyle().CellPadding.X*2+ImGui.GetStyle().ItemSpacing.X);
        if (required > ImGui.GetContentRegionAvail().X)
        {
            for (var i = 0; i < cells.Length; i++)
            {
                var row = cells[i];
                ImGui.Spacing();
                ViewParagraph($"{row[0]} · {T(TextKey.CompareDifference)} {row[3]}");
                ViewParagraph($"{T(TextKey.CompareEarlier)} {row[1]} · {T(TextKey.CompareSelected)} {row[2]}");
                if (sources is null) continue;
                if (DrawComparisonHistory(s,comparison,sources[i],false)) return;
                ViewSameLine(TextKey.CompareSelectedHistory);
                if (DrawComparisonHistory(s,comparison,sources[i],true)) return;
            }
            return;
        }
        if (!ImGui.BeginTable(sources is null ? "CompareTotals" : "CompareSources",columns,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit)) return;
        try
        {
            for (var i=0;i<columns;i++) ImGui.TableSetupColumn(T(headings[i]),ImGuiTableColumnFlags.WidthFixed,widths[i]+2);
            ImGui.TableHeadersRow();
            for (var i=0;i<cells.Length;i++)
            {
                ImGui.TableNextRow();
                foreach (var value in cells[i]) { ImGui.TableNextColumn(); ImGui.TextUnformatted(value); }
                if (sources is null) continue;
                ImGui.TableNextColumn();
                if (DrawComparisonHistory(s,comparison,sources[i],false)) return;
                ImGui.TableNextColumn();
                if (DrawComparisonHistory(s,comparison,sources[i],true)) return;
            }
        }
        finally { ImGui.EndTable(); }
    }

    private bool DrawComparisonHistory(LedgerBrowserState s, MoneyComparison comparison, MoneyComparisonLine line, bool selected)
    {
        var period = selected ? comparison.Current : comparison.Previous;
        var available = selected ? line.HasCurrent : line.HasPrevious;
        var action = selected ? TextKey.CompareSelectedHistory : TextKey.ComparePreviousHistory;
        ImGui.BeginDisabled(s.Busy || s.Restore is not null || !available);
        try
        {
            if (!Button(action,(selected ? "SelectedCause/" : "EarlierCause/")+(int)line.Cause)) return false;
            OpenRelatedHistory(s,period.History(line.Cause,moneyEstimates));
            return true;
        }
        finally { ImGui.EndDisabled(); }
    }
}
