using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private int moneySourceOrder;

    private void DrawMoneyFlow(LedgerBrowserState s)
    {
        ImGui.TextUnformatted(T(TextKey.MoneyTitle));
        ImGui.SameLine();
        GameThemeChrome.SmallButton(T(TextKey.MoneyReadingGuide) + "###MoneyReadingGuide");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.MoneyNotice) + "\n\n" + T(TextKey.MoneyDifferenceNotice));
        if (s.MoneyFlow is not { } money || s.Dashboard is not { } dashboard ||
            money.Dataset != dashboard.Dataset || money.Revision != dashboard.Revision || money.Fence != dashboard.Fence)
        { ImGui.TextWrapped(T(TextKey.ViewNotLoaded)); return; }
        ImGui.TextWrapped($"{money.Range.FromUtc.ToLocalTime():yyyy-MM-dd HH:mm} ~ {money.Range.ToUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
        ImGui.Checkbox(T(TextKey.MoneyIncludeEstimates) + "###MoneyEstimates", ref moneyEstimates);
        ImGui.Spacing();
        var net = money.ClassifiedNet(moneyEstimates);
        string Breakdown(long confirmed, long estimated) => string.Format(CultureInfo.CurrentCulture,
            T(moneyEstimates ? TextKey.MoneyMetricBreakdown : TextKey.MoneyMetricConfirmedOnly), confirmed, estimated);
        var metrics = new[]
        {
            (TextKey.MoneySavedBalance, money.LastBalance is { } balance && money.BalanceCoverage == DomainCoverage.LastKnown ? balance.ToString("N0") : T(TextKey.Unknown),
                money.BalanceAt is { } savedAt && money.BalanceCoverage == DomainCoverage.LastKnown ? T(TextKey.LastSaved) + " " + savedAt.ToLocalTime().ToString("MM-dd HH:mm:ss") : T(TextKey.MoneyMetricUnknown), LedgerColors.Text),
            (TextKey.MoneyPeriodIncome, money.Income(moneyEstimates).ToString("N0"), Breakdown(money.Income(false), money.Income(true)-money.Income(false)), LedgerColors.Income),
            (TextKey.MoneyPeriodExpense, money.Expense(moneyEstimates).ToString("N0"), Breakdown(money.Expense(false), money.Expense(true)-money.Expense(false)), LedgerColors.Expense),
            (TextKey.MoneyClassifiedNet, net.ToString("+#,0;-#,0;±0", CultureInfo.CurrentCulture), T(TextKey.MoneyMetricNet), net < 0 ? LedgerColors.Expense : LedgerColors.Income),
        };
        var available = ImGui.GetContentRegionAvail().X; var spacing = ImGui.GetStyle().ItemSpacing.X;
        var minimum = Math.Max(ImGui.GetFontSize()*12, metrics.Max(m => ImGui.CalcTextSize(m.Item2).X)*1.45f+32);
        var columns = available >= minimum*4+spacing*3 ? 4 : available >= minimum*2+spacing ? 2 : 1;
        var cardWidth = Math.Max(1,(available-spacing*(columns-1))/columns);
        var footerHeight = metrics.Max(m => ImGui.CalcTextSize(m.Item3,false,Math.Max(1,cardWidth-28)).Y);
        var cardHeight = ImGui.GetFontSize()*4.4f+footerHeight+20;
        for (var i=0;i<metrics.Length;i++)
        {
            if(i%columns!=0) ImGui.SameLine();
            var metric=metrics[i];
            DrawMoneyMetric(metric.Item1,metric.Item2,metric.Item3,metric.Item4,new(cardWidth,cardHeight));
        }
        ImGui.Spacing();
        if (money.BalanceCoverage != DomainCoverage.LastKnown && money.LastBalance is { } previous)
            ImGui.TextWrapped($"{T(TextKey.MoneyPreviousBalance)} {previous:N0} · {Coverage(money.BalanceCoverage ?? DomainCoverage.Unverified)}");
        ImGui.TextWrapped($"{T(TextKey.MoneyUnresolved)} +{money.UnresolvedIn:N0} / -{money.UnresolvedOut:N0}");
        if (money.UnappliedValues > 0 || money.GapRecords > 0)
            ImGui.TextWrapped($"{T(TextKey.UnappliedValues)} {money.UnappliedValues:N0} · {T(TextKey.PeriodGapRecords)} {money.GapRecords:N0}");
        if (money.UnprovenQuantityValues > 0)
            ImGui.TextWrapped(string.Format(CultureInfo.CurrentCulture, T(TextKey.MoneyUnprovenQuantityValues), money.UnprovenQuantityValues));

        ImGui.BeginDisabled(s.Busy || s.Restore is not null || money.UnresolvedIn == 0 && money.UnresolvedOut == 0);
        try
        {
            if (Button(TextKey.MoneyUnresolvedHistory, "MoneyUnresolvedHistory"))
            {
                OpenRelatedHistory(s, money.UnresolvedHistory());
                return;
            }
        }
        finally { ImGui.EndDisabled(); }
        ViewSameLine(TextKey.WalletBalanceHistory);
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try
        {
            if (Button(TextKey.WalletBalanceHistory, "WalletBalanceHistory")) { OpenWalletBalances(s); return; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.WalletBalanceNotice));
        }
        finally { ImGui.EndDisabled(); }
        ViewSameLine(TextKey.CompareGil);
        DrawComparisonButton(s, money);
        if (DrawWalletRecords(s, money.Records(), "SummaryRecords")) return;
        DrawMoneyExport(s, MoneyCsvKind.Sources);
        ImGui.Separator(); ImGui.TextUnformatted(T(TextKey.MoneySources));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.MoneyShareNotice));
        ImGui.TextDisabled(T(TextKey.MoneySourceOrder));
        ImGui.SetNextItemWidth(Math.Max(1, Math.Min(ImGui.GetContentRegionAvail().X, ImGui.GetFontSize() * 22)));
        var sourceOrders = new[] { T(TextKey.MoneySourceIncomeOrder), T(TextKey.MoneySourceExpenseOrder) };
        GameThemeChrome.Combo("###MoneySourceOrder", ref moneySourceOrder, sourceOrders, sourceOrders.Length);
        var sourceRows = money.Sources.Where(row => row.Income(moneyEstimates) != 0 || row.Expense(moneyEstimates) != 0)
            .OrderByDescending(row => moneySourceOrder == 1 ? row.Expense(moneyEstimates) : row.Income(moneyEstimates))
            .ThenBy(row => row.Cause).ToArray();
        // Scrolling tables use a child window: zero height bottom-aligns to the
        // remaining parent space and can collapse below a long dashboard.
        // Reserve rows explicitly, with bounded vertical scrolling and a fixed header.
        var sourceHeight = (Math.Min(sourceRows.Length, 8) + 1) * (ImGui.GetFrameHeight() + ImGui.GetStyle().CellPadding.Y * 2)
            + ImGui.GetStyle().ScrollbarSize;
        float ColumnWidth(TextKey header, IEnumerable<string> cells) => Math.Max(ImGui.CalcTextSize(T(header)).X,
            cells.Select(cell => ImGui.CalcTextSize(cell).X).DefaultIfEmpty(0).Max());
        var sourceColumns = new[] {
            ColumnWidth(TextKey.MoneySource, sourceRows.Select(row => Cause(row.Cause))),
            ColumnWidth(TextKey.MoneyPeriodIncome, sourceRows.Select(row => row.Income(moneyEstimates).ToString("N0"))),
            ColumnWidth(TextKey.MoneyIncomeShare, sourceRows.Select(row => money.IncomeShare(row, moneyEstimates).ToString("P1"))),
            ColumnWidth(TextKey.MoneyPeriodExpense, sourceRows.Select(row => row.Expense(moneyEstimates).ToString("N0"))),
            ColumnWidth(TextKey.MoneyExpenseShare, sourceRows.Select(row => money.ExpenseShare(row, moneyEstimates).ToString("P1"))),
            ImGui.CalcTextSize(T(TextKey.RelatedHistory)).X + ImGui.GetStyle().FramePadding.X * 2 };
        var sourceWidth = sourceColumns.Sum() + ImGui.GetStyle().CellPadding.X * 12;
        var sourceViewport = ImGui.GetContentRegionAvail().X;
        // Digits line up when every amount ends at the same edge.
        void Number(string value)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(value).X));
            ImGui.TextUnformatted(value);
        }
        if (sourceRows.Length > 0 && ImGui.BeginTable("MoneySources", 6,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            new System.Numerics.Vector2(0, sourceHeight), sourceWidth))
        {
            try
            {
                ImGui.TableSetupScrollFreeze(sourceColumns[0] + ImGui.GetFontSize() * 8 < sourceViewport ? 1 : 0, 1);
                ImGui.TableSetupColumn(T(TextKey.MoneySource),ImGuiTableColumnFlags.WidthFixed,sourceColumns[0]);
                ImGui.TableSetupColumn(T(TextKey.MoneyPeriodIncome),ImGuiTableColumnFlags.WidthFixed,sourceColumns[1]);
                ImGui.TableSetupColumn(T(TextKey.MoneyIncomeShare),ImGuiTableColumnFlags.WidthFixed,sourceColumns[2]);
                ImGui.TableSetupColumn(T(TextKey.MoneyPeriodExpense),ImGuiTableColumnFlags.WidthFixed,sourceColumns[3]);
                ImGui.TableSetupColumn(T(TextKey.MoneyExpenseShare),ImGuiTableColumnFlags.WidthFixed,sourceColumns[4]);
                ImGui.TableSetupColumn(T(TextKey.RelatedHistory),ImGuiTableColumnFlags.WidthFixed,sourceColumns[5]); ImGui.TableHeadersRow();
                FlowCause? related = null;
                foreach (var row in sourceRows)
                {
                    ImGui.PushID((int)row.Cause);
                    try
                    {
                        ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted(Cause(row.Cause));
                        ImGui.TableNextColumn(); Number(row.Income(moneyEstimates).ToString("N0"));
                        ImGui.TableNextColumn(); Number(money.IncomeShare(row, moneyEstimates).ToString("P1"));
                        ImGui.TableNextColumn(); Number(row.Expense(moneyEstimates).ToString("N0"));
                        ImGui.TableNextColumn(); Number(money.ExpenseShare(row, moneyEstimates).ToString("P1"));
                        ImGui.TableNextColumn(); ImGui.BeginDisabled(s.Busy || s.Restore is not null);
                        try
                        {
                            if (Button(TextKey.RelatedHistory, "MoneyHistory")) related = row.Cause;
                        }
                        finally { ImGui.EndDisabled(); }
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{T(TextKey.Confirmed)} +{row.ConfirmedIncome:N0}/-{row.ConfirmedExpense:N0}\n{T(TextKey.Estimated)} +{row.EstimatedIncome:N0}/-{row.EstimatedExpense:N0}");
                    }
                    finally { ImGui.PopID(); }
                }
                if (related is { } cause) { OpenRelatedHistory(s, money.History(cause, moneyEstimates)); return; }
            }
            finally { ImGui.EndTable(); }
        }
        if (sourceRows.Length == 0)
            ImGui.TextWrapped(T(!moneyEstimates && money.Sources.Any(row => row.EstimatedIncome != 0 || row.EstimatedExpense != 0)
                ? TextKey.MoneyOnlyEstimatedSources : TextKey.MoneyNoSources));
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try { if (Button(TextKey.MoneyAllHistory, "MoneyAllHistory")) { OpenRelatedHistory(s, money.History()); return; } }
        finally { ImGui.EndDisabled(); }
        ImGui.Spacing();
        if (GameThemeChrome.Disclosure(T(TextKey.MoneyEvidenceDetails) + "###MoneyEvidenceDetails"))
        {
            string Change(long? value) => value?.ToString("+#,0;-#,0;±0", CultureInfo.CurrentCulture) ?? T(TextKey.Unknown);
            ImGui.TextWrapped($"{T(TextKey.ObservedNet)} {Change(money.ObservedNet)} · {T(TextKey.MoneyDifference)} {Change(money.UnexplainedNet(moneyEstimates))}");
            if (money.MovedIn + money.MovedOut > 0) ImGui.TextWrapped($"{T(TextKey.CauseRetainerTransfer)} +{money.MovedIn:N0} / -{money.MovedOut:N0}");
            ImGui.TextWrapped($"{T(TextKey.BaselineValues)} {money.BaselineValues:N0} · {T(TextKey.UnappliedValues)} {money.UnappliedValues:N0} · {T(TextKey.PeriodGapRecords)} {money.GapRecords:N0}");
            ImGui.TextWrapped(T(TextKey.MoneyDifferenceNotice));
        }
        ImGui.Spacing();
        DrawMoneyTrend(s, money);
    }

    private void DrawMoneyMetric(TextKey label, string value, string footer, Vector4 color, Vector2 size)
    {
        ImGui.PushStyleColor(ImGuiCol.ChildBg, LedgerColors.Panel);
        ImGui.PushStyleColor(ImGuiCol.Border, LedgerColors.Border);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 8f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12,10));
        var visible = ImGui.BeginChild("MoneyCard"+label, size, true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        try
        {
            if (!visible) return;
            ImGui.TextDisabled(T(label)); ImGui.Spacing();
            var origin=ImGui.GetCursorScreenPos();
            var factor=Math.Min(1.45f,ImGui.GetContentRegionAvail().X/Math.Max(1,ImGui.CalcTextSize(value).X));
            var fontSize=ImGui.GetFontSize()*Math.Max(.5f,factor);
            ImGui.GetWindowDrawList().AddText(ImGui.GetFont(),fontSize,origin,ImGui.GetColorU32(color),value,0);
            ImGui.Dummy(new Vector2(0,fontSize*1.25f));
            ImGui.TextWrapped(footer);
        }
        finally
        {
            ImGui.EndChild(); ImGui.PopStyleVar(2); ImGui.PopStyleColor(2);
        }
    }
}
