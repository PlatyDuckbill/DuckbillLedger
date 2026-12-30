using System.Globalization;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private void DrawStatisticsView(LedgerBrowserState s)
    {
        if (statisticsData != 2) { DrawStatisticsContent(s); return; }
        // Space for the outer scrollbar when an original opens. A normal
        // non-scrolling column keeps the parent as the only page scroll owner.
        if (!ImGui.BeginTable("BalanceContent", 1, ImGuiTableFlags.NoPadOuterX,
            new(-ImGui.GetStyle().ScrollbarSize-2,0))) return;
        try { ImGui.TableNextColumn(); DrawStatisticsContent(s); }
        finally { ImGui.EndTable(); }
    }

    private void DrawStatisticsContent(LedgerBrowserState s)
    {
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try
        {
            if(ViewCombo(TextKey.StatisticsData,"StatisticsData",ref statisticsData,[T(TextKey.FlowStatistics),T(TextKey.QuantityStatistics),T(TextKey.HistoricalBalances)]))
            {statisticsAttemptedSnapshot=quantityAttemptedSnapshot=null;return;}
        }
        finally{ImGui.EndDisabled();}
        if(statisticsData==2){DrawHistoricalBalances(s);return;}
        if(statisticsData==1){DrawQuantityStatisticsView(s);return;}
        ViewHelp(TextKey.StatisticsNotice);
        var period=(StatisticsPeriod)statisticsPeriod;
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try
        {
            if(ViewCombo(TextKey.StatisticsPeriod,"StatisticsPeriod",ref statisticsPeriod,[T(TextKey.StatisticsDay),T(TextKey.StatisticsWeek),T(TextKey.StatisticsMonth)]))
            {RequestStatistics(s,(StatisticsPeriod)statisticsPeriod,false);return;}
            if(Button(TextKey.Refresh,"RefreshStatistics")){RequestStatistics(s,period,false,true);return;}
        }
        finally{ImGui.EndDisabled();}
        if(s.Statistics is not { } page||page.Period!=period)
        {
            if(!s.Busy&&s.Error is null&&s.Dashboard is not null&&(!MatchesRequestSnapshot(statisticsAttemptedSnapshot,s.Dashboard)||statisticsAttemptedPeriod!=period))RequestStatistics(s,period,false);
            else if(!s.Busy)ImGui.TextWrapped(T(TextKey.ViewNotLoaded));
            return;
        }
        if (DrawStatisticsPages(s, false, page.Trail.Number, page.WindowFromLocal, page.WindowToLocal,
            page.TimeZone, page.Fence, page.Next is not null, page.OlderWindowToUtc.HasValue)) return;
        DrawFlowTrend(s,page);
        if(page.Rows.IsEmpty){ImGui.TextWrapped(T(TextKey.NoStatistics));return;}
        string Source(PeriodFlowRow row) => $"{Cause(row.Cause)}\n{T(row.IsCurrency ? TextKey.TrendCurrency : TextKey.TrendItems)}";
        string Amounts(PeriodAmounts amount) => $"+{amount.Acquired:N0} / -{amount.Expended:N0}\n{T(TextKey.Conversion)} +{amount.ConversionIn:N0}/-{amount.ConversionOut:N0}";
        string Checks(PeriodFlowRow row) => $"{T(TextKey.StatisticsUnresolved)} {row.UnresolvedLegs:N0}\n{T(TextKey.StatisticsTransfers)} {row.TransferLegs:N0}";
        var widths=ViewWidths("Financial",page,()=>new[]
        {
            ViewFit(TextKey.RelatedHistory,14,[T(TextKey.StatisticsHistory),T(TextKey.ShowFlowTrend)],button:true),
            ViewFit(TextKey.StatisticsPeriod,20,page.Rows.Select(row=>StatisticsInterval(row.FromLocal,row.ToLocal))),
            ViewFit(TextKey.Assets,16,page.Rows.Select(row=>AssetCaption(row.Asset,row.Name,s))),
            ViewFit(TextKey.ViewSource,12,page.Rows.Select(Source)),
            ViewFit(TextKey.Confirmed,15,page.Rows.Select(row=>Amounts(row.Confirmed))),
            ViewFit(TextKey.Estimated,15,page.Rows.Select(row=>Amounts(row.Estimated))),
            ViewFit(TextKey.ViewChecks,15,page.Rows.Select(Checks)),
        });
        if(!ImGui.BeginTable("FinancialStatistics",7,ImGuiTableFlags.ScrollX|ImGuiTableFlags.ScrollY|ImGuiTableFlags.RowBg|ImGuiTableFlags.BordersInnerH,
            new(0,ViewTableHeight(page.Rows.Length,12)),widths.Sum()+ImGui.GetStyle().CellPadding.X*14))return;
        try
        {
            var headers=new[]{TextKey.RelatedHistory,TextKey.StatisticsPeriod,TextKey.Assets,TextKey.ViewSource,TextKey.Confirmed,TextKey.Estimated,TextKey.ViewChecks};
            ImGui.TableSetupScrollFreeze(1,1);for(var i=0;i<7;i++)ImGui.TableSetupColumn(T(headers[i]),ImGuiTableColumnFlags.WidthFixed,widths[i]);ImGui.TableHeadersRow();
            var visible=ViewRows("Financial",widths,page.Rows.Length);
            // Act after the last row. Leaving early dropped the rows below for a frame and moved the scroll position.
            PeriodFlowRow? history=null,trend=null;
            for(var index=0;index<page.Rows.Length;index++)
            {
                if(!visible.Next(index))continue;
                var row=page.Rows[index];
                ImGui.PushID($"{row.FromUtc.UtcTicks}/{LedgerKeys.Asset(row.Asset)}/{row.IsCurrency}/{row.Cause}");
                try
                {
                    ImGui.BeginDisabled(s.Busy || s.Restore is not null);
                    try
                    {
                        if(Button(TextKey.StatisticsHistory,"StatisticsHistory"))history=row;
                        if(Button(TextKey.ShowFlowTrend,"ShowFlowTrend"))trend=row;
                    }
                    finally{ImGui.EndDisabled();}
                    ImGui.TableNextColumn();ImGui.TextUnformatted(StatisticsInterval(row.FromLocal,row.ToLocal));
                    ImGui.TableNextColumn();ImGui.TextUnformatted(AssetCaption(row.Asset,row.Name,s));if(ImGui.IsItemHovered())ImGui.SetTooltip(AssetCaption(row.Asset,row.Name,s));
                    ImGui.TableNextColumn();ImGui.TextUnformatted(Source(row));
                    ImGui.TableNextColumn();ImGui.TextUnformatted(Amounts(row.Confirmed));ImGui.TableNextColumn();ImGui.TextUnformatted(Amounts(row.Estimated));
                    ImGui.TableNextColumn();ImGui.TextUnformatted(Checks(row));
                }
                finally{ImGui.PopID();}
            }
            if(history is not null)OpenRelatedHistory(s,s.Filter.ForStatistics(history),HistoryOrigin.FinancialStatistics);
            else if(trend is not null)browser.TryLoadFlowTrend(s,trend);
        }
        finally{ImGui.EndTable();}
    }

    private static string StatisticsInterval(DateTimeOffset from,DateTimeOffset to) => $"{from:yyyy-MM-dd HH:mm}\n~ {to:yyyy-MM-dd HH:mm}";

    private void RequestStatistics(LedgerBrowserState s,StatisticsPeriod period,bool quantities,bool refresh=false)
    {
        if(s.Dashboard is not { } expected||!browser.TryLoadStatistics(expected,period,quantities,refresh))return;
        if(quantities){quantityAttemptedSnapshot=CaptureRequestSnapshot(expected);quantityAttemptedPeriod=period;}
        else{statisticsAttemptedSnapshot=CaptureRequestSnapshot(expected);statisticsAttemptedPeriod=period;}
    }

    private bool DrawStatisticsPages(LedgerBrowserState s, bool quantities, int number, DateTimeOffset start,
        DateTimeOffset end, string zone, long fence, bool next, bool older)
    {
        var label = string.Format(CultureInfo.CurrentCulture,T(TextKey.StatisticsPageNumber),number);
        ImGui.TextWrapped($"{start:yyyy-MM-dd HH:mm} ~ {end:yyyy-MM-dd HH:mm} · {label}");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{zone} · {T(TextKey.ViewCommit)} #{fence}");
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try
        {
            if (Button(TextKey.FirstStatistics, quantities ? "FirstQuantityStatistics" : "FirstStatistics"))
            { browser.TryMoveStatistics(s, quantities, StatisticsMove.First); return true; }
            if (number > 1)
            {
                ViewSameLine(TextKey.PreviousStatistics);
                if (Button(TextKey.PreviousStatistics, quantities ? "PreviousQuantityStatistics" : "PreviousStatistics"))
                { browser.TryMoveStatistics(s, quantities, StatisticsMove.Previous); return true; }
            }
            var forward = next ? TextKey.NextStatistics : TextKey.OlderStatistics;
            ViewSameLine(forward);
            ImGui.BeginDisabled(!next && !older);
            try
            {
                if (Button(forward, quantities ? "NextQuantityStatistics" : "NextStatistics"))
                { browser.TryMoveStatistics(s, quantities, StatisticsMove.Next); return true; }
            }
            finally { ImGui.EndDisabled(); }
            var export = quantities ? TextKey.ExportQuantityStatistics : TextKey.ExportStatistics;
            ViewSameLine(export);
            if (Button(export, quantities ? "ExportQuantityStatistics" : "ExportStatistics"))
            {
                var suffix = quantities ? "-quantities.csv" : "-statistics.csv";
                browser.TryExportStatistics(s, quantities, Path.Combine(configRoot, "exports", Stamp() + suffix));
                return true;
            }
            return false;
        }
        finally { ImGui.EndDisabled(); }
    }

    private void DrawQuantityStatisticsView(LedgerBrowserState s)
    {
        ViewHelp(TextKey.QuantityStatisticsNotice);var period=(StatisticsPeriod)statisticsPeriod;
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try
        {
            if(ViewCombo(TextKey.StatisticsPeriod,"QuantityPeriod",ref statisticsPeriod,[T(TextKey.StatisticsDay),T(TextKey.StatisticsWeek),T(TextKey.StatisticsMonth)]))
            {RequestStatistics(s,(StatisticsPeriod)statisticsPeriod,true);return;}
            if(Button(TextKey.Refresh,"RefreshQuantityStatistics")){RequestStatistics(s,period,true,true);return;}
        }
        finally{ImGui.EndDisabled();}
        if(s.QuantityStatistics is not { } page||page.Period!=period)
        {
            if(!s.Busy&&s.Error is null&&s.Dashboard is not null&&(!MatchesRequestSnapshot(quantityAttemptedSnapshot,s.Dashboard)||quantityAttemptedPeriod!=period))RequestStatistics(s,period,true);
            else if(!s.Busy)ImGui.TextWrapped(T(TextKey.ViewNotLoaded));return;
        }
        if (DrawStatisticsPages(s, true, page.Trail.Number, page.WindowFromLocal, page.WindowToLocal,
            page.TimeZone, page.Fence, page.Next is not null, page.OlderWindowToUtc.HasValue)) return;
        if(page.Rows.IsEmpty){ImGui.TextWrapped(T(TextKey.NoQuantityStatistics));return;}
        if(page.Rows.Any(row=>row.SeparateUnits is not null))ViewParagraph(T(TextKey.SeparateQuantityNotice));
        if(page.Rows.Any(row=>row.IsCurrency is null&&row.SeparateUnits is null))ViewParagraph(T(TextKey.QuantityUnitUnknown));
        string Net(long value) => value.ToString("+#,0;-#,0;±0",CultureInfo.CurrentCulture);
        string Checks(QuantityPeriodRow row) => $"{T(TextKey.ComparedValues)} {row.ComparedValues:N0} · {T(TextKey.BaselineValues)} {row.BaselineValues:N0}\n{T(TextKey.UnappliedValues)} {row.UnappliedValues:N0} · {T(TextKey.PeriodGapRecords)} {row.GapRecords:N0} · {T(TextKey.MissingQuantityLabels)} {row.MissingLabels:N0}";
        bool Partial(QuantityPeriodRow row) => row.BaselineValues>0||row.UnappliedValues>0||row.GapRecords>0||row.MissingLabels>0;
        // ViewParagraph leaves a small inset before wrapping, so allow for it here.
        IEnumerable<string> Changes(QuantityPeriodRow row) => row.SeparateUnits is { } units
            ? new (bool? Currency,long? Value)[]{(true,units.Currency),(false,units.Items),(null,units.Unlabeled)}
                .Where(part=>part.Value.HasValue).Select(part=>UnitLabel(part.Currency)+" "+Net(part.Value!.Value)+"  ")
            : [row.ObservedNet is { } net?Net(net):T(TextKey.Unknown),UnitLabel(row.IsCurrency)];
        var widths=ViewWidths("Quantities",page,()=>new[]
        {
            ViewFit(TextKey.RelatedHistory,9,[T(TextKey.StatisticsHistory)],button:true),
            ViewFit(TextKey.StatisticsPeriod,20,page.Rows.Select(row=>StatisticsInterval(row.FromLocal,row.ToLocal))),
            ViewFit(TextKey.Assets,17,page.Rows.Select(row=>AssetCaption(row.Asset,row.Name,s))),
            ViewFit(TextKey.ObservedNet,17,page.Rows.SelectMany(row=>Partial(row)?Changes(row).Append(T(TextKey.ViewPartial)):Changes(row))),
            ViewFit(TextKey.ViewChecks,28,page.Rows.Select(Checks)),
        });
        if(!ImGui.BeginTable("QuantityStatisticsRows",5,ImGuiTableFlags.ScrollX|ImGuiTableFlags.ScrollY|ImGuiTableFlags.RowBg|ImGuiTableFlags.BordersInnerH,
            new(0,ViewTableHeight(page.Rows.Length,12)),widths.Sum()+ImGui.GetStyle().CellPadding.X*10))return;
        try
        {
            var headers=new[]{TextKey.RelatedHistory,TextKey.StatisticsPeriod,TextKey.Assets,TextKey.ObservedNet,TextKey.ViewChecks};ImGui.TableSetupScrollFreeze(1,1);
            for(var i=0;i<5;i++)ImGui.TableSetupColumn(T(headers[i]),ImGuiTableColumnFlags.WidthFixed,widths[i]);ImGui.TableHeadersRow();
            var visible=ViewRows("Quantities",widths,page.Rows.Length);
            QuantityPeriodRow? history=null;
            for(var index=0;index<page.Rows.Length;index++)
            {
                if(!visible.Next(index))continue;
                var row=page.Rows[index];
                ImGui.PushID($"Quantity/{row.FromUtc.UtcTicks}/{LedgerKeys.Asset(row.Asset)}");
                try
                {
                    ImGui.BeginDisabled(s.Busy || s.Restore is not null);
                    try{if(Button(TextKey.StatisticsHistory,"QuantityHistory"))history=row;}finally{ImGui.EndDisabled();}
                    ImGui.TableNextColumn();ImGui.TextUnformatted(StatisticsInterval(row.FromLocal,row.ToLocal));
                    ImGui.TableNextColumn();ImGui.TextUnformatted(AssetCaption(row.Asset,row.Name,s));
                    if(ImGui.IsItemHovered())ImGui.SetTooltip(AssetCaption(row.Asset,row.Name,s));
                    ImGui.TableNextColumn();
                    if(row.SeparateUnits is { } amounts)
                    {
                        void UnitAmount(bool? currency, long? value)
                        {
                            if(value is { } net)ViewParagraph(UnitLabel(currency)+" "+Net(net));
                        }
                        UnitAmount(true,amounts.Currency);
                        UnitAmount(false,amounts.Items);
                        UnitAmount(null,amounts.Unlabeled);
                    }
                    else
                    {
                        ImGui.TextUnformatted(row.ObservedNet?.ToString("+#,0;-#,0;±0",CultureInfo.CurrentCulture)??T(TextKey.Unknown));
                        ImGui.TextDisabled(UnitLabel(row.IsCurrency));
                        if(row.IsCurrency is null&&ImGui.IsItemHovered())ImGui.SetTooltip(T(TextKey.QuantityUnitUnknown));
                    }
                    if(Partial(row))ViewQuality(T(TextKey.ViewPartial),true);
                    ImGui.TableNextColumn();ImGui.TextUnformatted(Checks(row));
                    if(ImGui.IsItemHovered())ImGui.SetTooltip($"{T(TextKey.ObservedDomains)} {row.Domains:N0}\n{T(TextKey.QuantityPartial)}"+(row.IsCurrency is null?"\n"+T(TextKey.QuantityUnitUnknown):""));
                }
                finally{ImGui.PopID();}
            }
            if(history is not null)OpenRelatedHistory(s,s.Filter.ForQuantities(history),HistoryOrigin.QuantityStatistics);
        }
        finally{ImGui.EndTable();}
    }
}
