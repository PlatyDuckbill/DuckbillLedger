using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private WeakReference<DashboardSnapshot>? enteringHistory, returningHistory;
    private HistoryOrigin returningOrigin;
    private string? historyReturnTab;
    // The first page and the gil analysis open the same histories.
    private string moneyOrigin = "Dashboard";

    // Commit the tab change and the editable inputs together, only after the
    // requested view has been published. Cancellation and failure leave both alone.
    private void ApplyHistoryNavigation(LedgerBrowserState s)
    {
        if (s.Busy || enteringHistory is null && returningHistory is null) return;
        var entering = enteringHistory?.TryGetTarget(out var fromView) == true &&
            ReferenceEquals(s.HistoryReturn?.Dashboard, fromView);
        var returning = returningHistory?.TryGetTarget(out var toView) == true &&
            s.HistoryReturn is null && ReferenceEquals(s.Dashboard, toView);
        enteringHistory = returningHistory = null;
        if (!entering && !returning) return;
        SetFilterInputs(s.Filter); SetDates(s.Filter.Range);
        defaultPeriodDraft = s.UsesDefaultPeriod; periodDraftDirty = false;
        filterError = null; selectedCommit = selectedActivity = 0;
        openHistory = entering;
        historyReturnTab = returning ? returningOrigin switch
        {
            HistoryOrigin.Assets => "Assets",
            HistoryOrigin.Locations => "Locations",
            HistoryOrigin.FinancialStatistics or HistoryOrigin.QuantityStatistics => "Statistics",
            _ => moneyOrigin
        } : null;
        if (historyReturnTab != "Statistics") return;
        statisticsData = returningOrigin == HistoryOrigin.QuantityStatistics ? 1 : 0;
        var period = statisticsData == 1 ? s.QuantityStatistics?.Period : s.Statistics?.Period;
        if (period.HasValue) statisticsPeriod = (int)period.Value;
    }

    private TextKey ReturnLabel => moneyOrigin switch
    { "Money" or "Sources" or "Places" or "Compare" or "Balance" or "Items" => TextKey.ReturnMoney, "Owned" => TextKey.ReturnOwned, _ => TextKey.ReturnDashboard };

    private bool DrawHistoryReturn(LedgerBrowserState s)
    {
        if (s.HistoryReturn is not { } back) return false;
        var label = back.PeriodComparison is not null ? TextKey.ReturnComparison : back.Origin switch
        {
            HistoryOrigin.Assets => TextKey.ReturnAssets,
            HistoryOrigin.Locations => TextKey.ReturnLocations,
            HistoryOrigin.FinancialStatistics => TextKey.ReturnFinancialStatistics,
            HistoryOrigin.QuantityStatistics => TextKey.ReturnQuantityStatistics,
            _ => ReturnLabel
        };
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try
        {
            if (Button(label, "ReturnHistory") && browser.TryReturnFromHistory(s))
            {
                returningHistory = new(back.Dashboard);
                returningOrigin = back.Origin;
                return true;
            }
        }
        finally { ImGui.EndDisabled(); }
        ViewParagraph(string.Format(CultureInfo.CurrentCulture, T(TextKey.HistoryFrozenNotice), back.Dashboard.Fence));
        return false;
    }

    private void DrawHistoryView(LedgerBrowserState s)
    {
        if (DrawHistoryReturn(s) || ShowGilReview(s)) return;
        DrawOriginalLookupControls(s);
        if (s.Filter.StatisticsFlow is not null) ViewParagraph(T(TextKey.StatisticsEvidenceNotice));
        if (IsMoneySource(s.Filter))
            ViewParagraph(T(TextKey.MoneySourceEvidenceNotice));
        var walletNote = s.Filter.MoneyScope switch
        {
            MoneyHistoryScope.WalletEvidence when s.Filter.GapsOnly => TextKey.WalletRecordGapNote,
            MoneyHistoryScope.WalletUnapplied => TextKey.WalletRecordUnappliedNote,
            MoneyHistoryScope.WalletUnknownUnit => TextKey.WalletRecordUnknownUnitNote,
            MoneyHistoryScope.WalletBaselines => TextKey.WalletRecordBaselineNote,
            MoneyHistoryScope.WalletCompared => TextKey.WalletRecordComparedNote,
            _ => (TextKey?)null
        };
        if (walletNote is { } notice) ViewParagraph(T(notice));
        ViewHelp(s.Filter.UnresolvedMoneyOnly?TextKey.MoneyUnresolvedHistoryNotice:TextKey.GroupedHistoryNotice);
        ViewSameLine(TextKey.RawHistory); ImGui.Checkbox(T(TextKey.RawHistory)+"###RawHistory",ref rawHistory);
        if(!rawHistory)
        {
            ViewSameLine(TextKey.ExportGroupedHistory); ImGui.BeginDisabled(s.Busy||s.ActivitiesPage is null);
            try {if(Button(TextKey.ExportGroupedHistory,"ExportGroupedHistory")) browser.ExportActivities(Path.Combine(configRoot,"exports",Stamp()+"-grouped-history.csv"));}
            finally{ImGui.EndDisabled();}
        }
        if(s.ViewError is not null) ImGui.TextWrapped(T(TextKey.OperationFailed)+" "+s.ViewError);
        var count=rawHistory?s.Rows.Length:s.Activities.Length;
        var next=rawHistory?s.Page?.Next:s.ActivitiesPage?.Next;
        var offset=rawHistory?s.RawHistoryOffset:s.ActivityHistoryOffset;
        ImGui.TextDisabled($"{T(TextKey.HistoryVisibleRange)} {(count==0?0:offset+1):N0}–{offset+count:N0}");
        ImGui.BeginDisabled(s.Busy||offset==0&&count<=200);
        try{if(Button(TextKey.FirstHistoryPage,"FirstHistoryPage")){browser.FirstHistoryPage(rawHistory);return;}}
        finally{ImGui.EndDisabled();}
        var newWindow=count>=LedgerBrowser.MaximumHistoryRows;
        ViewSameLine(newWindow?TextKey.NextHistoryWindow:TextKey.MoreRecords);ImGui.BeginDisabled(s.Busy||next is null);
        try{if(Button(newWindow?TextKey.NextHistoryWindow:TextKey.MoreRecords,"MoreRecords")){if(rawHistory)browser.NextPage(newWindow);else browser.NextActivities(newWindow);return;}}
        finally{ImGui.EndDisabled();}
        if(newWindow||offset>0) ImGui.TextWrapped(T(TextKey.HistoryWindowNotice));
        ImGui.Spacing();
        var available=ImGui.GetContentRegionAvail();var wide=available.X>=ImGui.GetFontSize()*70;
        var listWidth=wide?(available.X-ImGui.GetStyle().ItemSpacing.X)*.57f:available.X;
        var areaHeight=Math.Max(ImGui.GetFrameHeight()*8,available.Y-8);
        var listHeight=wide?areaHeight:Math.Clamp(areaHeight*.55f,ImGui.GetFrameHeight()*5,ImGui.GetFrameHeight()*14);
        var visible=BeginViewPanel("HistoryList",new(listWidth,listHeight));
        try{if(visible)DrawHistoryTable(s,count,listHeight);}
        finally{EndViewPanel();}
        if(wide)ImGui.SameLine();else ImGui.Spacing();
        var detailWidth=wide?Math.Max(1,available.X-listWidth-ImGui.GetStyle().ItemSpacing.X):available.X;
        var detailHeight=wide?areaHeight:Math.Max(ImGui.GetFrameHeight()*7,areaHeight-listHeight-ImGui.GetStyle().ItemSpacing.Y);
        visible=BeginViewPanel("HistoryDetails",new(detailWidth,detailHeight));
        try{if(visible)DrawHistorySelection(s);}
        finally{EndViewPanel();}
    }

    private void DrawHistoryTable(LedgerBrowserState s,int count,float height)
    {
        if(count==0){ImGui.TextWrapped(T(TextKey.NoRecords));return;}
        var unresolved = s.Filter.UnresolvedMoneyOnly;
        var source = IsMoneySource(s.Filter);
        var money = unresolved || source;
        var amountHeader = unresolved ? TextKey.UnresolvedAmount : source ? TextKey.MoneySelectedAmount : TextKey.ViewChange;
        var headers = source ? new[]{amountHeader,TextKey.MoneySelectedQuality,TextKey.ViewTime,TextKey.ViewSource}
            : unresolved ? new[]{amountHeader,TextKey.ViewTime,TextKey.ViewSource,TextKey.ViewState}
            : new[]{TextKey.ViewTime,TextKey.ViewSource,amountHeader,TextKey.ViewState};
        var table = source?"SourceHistoryRows":unresolved?"UnresolvedHistoryRows":"HistoryRows";
        // Keep the state beside the amount in a narrow window. All loaded rows are
        // measured, so the columns stay still while scrolling.
        var widths = ViewWidths(table+(rawHistory?"/raw":""),(object?)(rawHistory?s.Page:s.ActivitiesPage)??s,()=>
        {
            var rows = Enumerable.Range(0,count);
            var time = ViewFit(TextKey.ViewTime,11,[ViewDigits(HistoryTime(rawHistory?s.Rows[0].ObservedAt:s.Activities[0].ObservedAt))]);
            if (money)
            {
                var cells = rows.Select(index=>MoneyHistoryCells(s,index)).ToArray();
                var amounts = ViewFit(amountHeader,rawHistory?23:17,cells.Select(cell=>cell.Label));
                return source
                    ? [amounts,ViewFit(TextKey.MoneySelectedQuality,12,cells.Select(cell=>cell.Quality)),time,ViewFit(TextKey.ViewSource,13,cells.Select(cell=>cell.Source))]
                    : [amounts,time,ViewFit(TextKey.ViewSource,10,cells.Select(cell=>cell.Source)),ViewFit(TextKey.ViewState,10,cells.Select(cell=>cell.Quality))];
            }
            return rawHistory
                ? [time,ViewFit(TextKey.ViewSource,12,s.Rows.Select(row=>ViewInline(row.Kind)).Distinct()),
                    ViewFit(amountHeader,21,rows.Select(index=>"#"+s.Rows[index].Commit.ToString(CultureInfo.InvariantCulture))),
                    ViewFit(TextKey.ViewState,9,s.Rows.Select(RawQuality).Distinct())]
                : [time,ViewFit(TextKey.ViewSource,12,s.Activities.Select(ActivityKind).Distinct()),
                    ViewFit(amountHeader,21,s.Activities.Select(row=>ViewInline(ActivitySummary(row,s))).Distinct()),
                    ViewFit(TextKey.ViewState,9,s.Activities.Select(ActivityQuality).Distinct())];
        });
        var inner=widths.Sum()+ImGui.GetStyle().CellPadding.X*8;
        if(!ImGui.BeginTable(table,4,ImGuiTableFlags.RowBg|ImGuiTableFlags.BordersInnerH|ImGuiTableFlags.ScrollX|ImGuiTableFlags.ScrollY,
            new(0,Math.Max(1,height-28)),inner))return;
        try
        {
            ImGui.TableSetupScrollFreeze(0,1);
            for(var i=0;i<4;i++)ImGui.TableSetupColumn(T(headers[i]),ImGuiTableColumnFlags.WidthFixed,widths[i]);
            ImGui.TableHeadersRow();
            var clipper=ImGui.ImGuiListClipper();
            try
            {
                clipper.Begin(count);
                while(clipper.Step()) for(var index=clipper.DisplayStart;index<clipper.DisplayEnd;index++)
                {
                    ImGui.TableNextRow();ImGui.TableNextColumn();
                    if (money) DrawMoneyHistoryRow(s,index);
                    else if(!rawHistory)
                    {
                        var row=s.Activities[index];var selected=selectedActivity==row.RootCommit;
                        if(ImGui.Selectable($"{row.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}###HistoryActivity{row.RootCommit}",selected,ImGuiSelectableFlags.SpanAllColumns))
                            SelectHistoryRecord(row.RootCommit,selected);
                        if(ImGui.IsItemHovered())ImGui.SetTooltip(row.ObservedAt.ToLocalTime().ToString("O"));
                        ImGui.TableNextColumn();ImGui.TextUnformatted(ActivityKind(row));
                        if(!row.Causes.IsDefaultOrEmpty&&row.Causes.Length>1&&ImGui.IsItemHovered())ImGui.SetTooltip(string.Join(" · ",row.Causes.Select(Cause)));
                        ImGui.TableNextColumn();var summary=ActivitySummary(row,s);
                        ImGui.TextUnformatted(ViewInline(summary));if(ImGui.IsItemHovered())ImGui.SetTooltip(summary);
                        var quality=ActivityQuality(row);
                        ImGui.TableNextColumn();if(NeutralObservation(row)&&!row.HasGap&&row.ObservationKind!=QuantityObservationKind.Unknown)ImGui.TextDisabled(quality);else ViewQuality(quality,row.HasGap||row.Confidence!=Confidence.Confirmed);
                        if(ImGui.IsItemHovered())ImGui.SetTooltip(quality);
                    }
                    else
                    {
                        var row=s.Rows[index];var selected=selectedCommit==row.Commit;
                        if(ImGui.Selectable($"{row.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}###HistoryRaw{row.Commit}",selected,ImGuiSelectableFlags.SpanAllColumns))
                            SelectHistoryRecord(row.Commit,selected);
                        if(ImGui.IsItemHovered())ImGui.SetTooltip(row.ObservedAt.ToLocalTime().ToString("O"));
                        ImGui.TableNextColumn();ImGui.TextUnformatted(ViewInline(row.Kind));
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted("#"+row.Commit.ToString(CultureInfo.InvariantCulture));
                        ImGui.TableNextColumn();ViewQuality(RawQuality(row),row.HasGap||row.Confidence!=Confidence.Confirmed);
                    }
                }
            }
            finally{clipper.Destroy();}
        }
        finally{ImGui.EndTable();}
    }

    private static bool IsMoneySource(HistoryFilter filter) =>
        filter.MoneyScope is MoneyHistoryScope.ConfirmedSource or MoneyHistoryScope.SourceWithEstimates;

    private static string HistoryTime(DateTimeOffset at) => $"{at.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
    private string RawQuality(HistoryItem row) => row.HasGap?T(TextKey.CoverageGap):C(row.Confidence);

    // The table measures and draws the same text.
    private (string Label,string Quality,string Source,bool Evidence) MoneyHistoryCells(LedgerBrowserState s,int index)
    {
        var commit = rawHistory ? s.Rows[index].Commit : s.Activities[index].RootCommit;
        var gap = rawHistory ? s.Rows[index].HasGap : s.Activities[index].HasGap;
        var money = rawHistory ? s.Rows[index].SelectedMoney : s.Activities[index].SelectedMoney;
        var unknown = rawHistory ? s.Rows[index].UnresolvedAmount : s.Activities[index].UnresolvedAmount;
        var evidence = rawHistory && !s.Filter.UnresolvedMoneyOnly && money is null;
        var amount = s.Filter.UnresolvedMoneyOnly ? UnresolvedText(unknown,T(TextKey.Unknown)) :
            money is not null ? $"+{money.Income(true):N0} / -{money.Expense(true):N0}" :
            T(evidence ? TextKey.MoneyLinkedEvidence : TextKey.Unknown);
        var label = amount + (rawHistory ? " · #"+commit.ToString(CultureInfo.InvariantCulture) : "");
        if (s.Filter.UnresolvedMoneyOnly)
            return (label,T(gap ? TextKey.CoverageGap : TextKey.QuantityChange),T(TextKey.Unclassified),evidence);
        var quality = money is not null ? SelectedMoneyQuality(money) : "—";
        if (gap) quality += " · " + T(TextKey.UnappliedChanges);
        return (label,quality,money is not null ? Source(money.Cause, money.Group) : T(evidence ? TextKey.MoneyLinkedEvidence : TextKey.Unknown),evidence);
    }

    // A mixed observation can have a different minimum confidence and other
    // causes. Present the selected amount before the full, unchanged evidence.
    private void DrawMoneyHistoryRow(LedgerBrowserState s,int index)
    {
        var commit = rawHistory ? s.Rows[index].Commit : s.Activities[index].RootCommit;
        var at = rawHistory ? s.Rows[index].ObservedAt : s.Activities[index].ObservedAt;
        var gap = rawHistory ? s.Rows[index].HasGap : s.Activities[index].HasGap;
        var selected = (rawHistory ? selectedCommit : selectedActivity) == commit;
        var money = rawHistory ? s.Rows[index].SelectedMoney : s.Activities[index].SelectedMoney;
        var (label,quality,source,evidence) = MoneyHistoryCells(s,index);
        var id = rawHistory ? "HistoryRaw" : "HistoryActivity";
        if (ImGui.Selectable($"{label}###{id}{commit}",selected,ImGuiSelectableFlags.SpanAllColumns))
            SelectHistoryRecord(commit,selected);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(evidence ? T(TextKey.MoneyLinkedEvidenceNote) : label);
        if (s.Filter.UnresolvedMoneyOnly)
        {
            ImGui.TableNextColumn(); ImGui.TextUnformatted(HistoryTime(at));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(source);
            ImGui.TableNextColumn(); ViewQuality(quality,true);
            return;
        }

        ImGui.TableNextColumn();
        if (money is null && !gap) ImGui.TextDisabled(quality);
        else ViewQuality(quality,gap || money is null || money.EstimatedIncome > 0 || money.EstimatedExpense > 0);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(quality);
        ImGui.TableNextColumn(); ImGui.TextUnformatted(HistoryTime(at));
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(source);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(source);
    }

    private void SelectHistoryRecord(long commit,bool selected)
    {
        CloseOriginalLookup();
        selectedCommit = rawHistory && !selected ? commit : 0;
        selectedActivity = !rawHistory && !selected ? commit : 0;
        if (selectedCommit != 0) browser.Expand(selectedCommit);
        if (selectedActivity != 0) browser.ExpandActivity(selectedActivity);
    }

    private void DrawHistorySelection(LedgerBrowserState s)
    {
        if (DrawOriginalLookupSelection(s)) return;
        ImGui.TextColored(LedgerColors.Accent,T(TextKey.ViewRecordDetails));ImGui.Separator();
        if(rawHistory)
        {
            if(selectedCommit==0||!s.Rows.Any(r=>r.Commit==selectedCommit)){ImGui.TextWrapped(T(TextKey.ViewSelectRecord));return;}
            if(s.Detail is not { } detail||detail.Item.Commit!=selectedCommit){ImGui.TextWrapped(T(s.Busy?TextKey.Working:TextKey.ViewNotLoaded));return;}
            var original=s.Rows.First(r=>r.Commit==selectedCommit);
            if (s.Filter.UnresolvedMoneyOnly) DrawUnresolvedAmount(selectedCommit,original.UnresolvedAmount);
            if (IsMoneySource(s.Filter))
            {
                if (original.SelectedMoney is { } selected) DrawSelectedMoney(selected);
                else ViewParagraph(T(TextKey.MoneyLinkedEvidenceNote));
            }
            DrawObservationDetail(detail,s);return;
        }
        var activity=s.Activities.FirstOrDefault(r=>r.RootCommit==selectedActivity);
        if(activity is null){ImGui.TextWrapped(T(TextKey.ViewSelectRecord));return;}
        if(s.Filter.UnresolvedMoneyOnly) DrawUnresolvedAmount(activity.RootCommit,activity.UnresolvedAmount);
        DrawSelectedMoney(activity);
        ImGui.TextWrapped($"{activity.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {ActivityKind(activity)} · {ActivityState(activity)}");
        if(ActivityNotice(activity) is { } notice)ImGui.TextWrapped(T(notice));
        if(!activity.Causes.IsDefaultOrEmpty&&activity.Causes.Length>1)ImGui.TextWrapped(string.Join(" · ",activity.Causes.Select(Cause)));
        foreach(var amount in activity.Amounts.Take(200))ImGui.TextWrapped(ActivityAmount(amount,s));
        if(activity.HasGap)ImGui.TextWrapped(T(TextKey.UnappliedChanges));
        if(activity.HasAdditionalChanges)ImGui.TextWrapped(T(TextKey.AdditionalChanges));
        ImGui.TextDisabled($"{T(TextKey.ActivityEvidence)} {activity.EvidenceCount}");
        if(s.ActivityDetail is not { } evidence||evidence.RootCommit!=activity.RootCommit)
        {ImGui.TextWrapped(T(s.Busy?TextKey.Working:TextKey.ViewNotLoaded));return;}
        DrawActivityRecords(activity,evidence,s);
    }

    private void DrawActivityRecords(LedgerActivity activity,ActivityDetail evidence,LedgerBrowserState s)
    {
        foreach(var record in evidence.Records)
        {
            var role=record.Item.Id.Source==CauseLogContracts.LogSource?TextKey.CauseLogEvidence:record.Item.Id.Source==CauseLogContracts.FlowSource?TextKey.CauseMatching:TextKey.QuantityChange;
            if(GameThemeChrome.Disclosure($"{T(role)} · #{record.Item.Commit}###HistoryEvidence{activity.RootCommit}_{record.Item.Commit}"))DrawObservationDetail(record,s);
        }
    }
}
