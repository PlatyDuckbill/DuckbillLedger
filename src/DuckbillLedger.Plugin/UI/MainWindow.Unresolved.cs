using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private WeakReference<IGilReview>? reviewSelection;
    private bool reviewOut;

    private static string UnresolvedText(UnresolvedGil? amount, string missing) =>
        amount is { } a ? $"+{a.Increase:N0} / -{a.Decrease:N0}" : missing;

    private void DrawUnresolvedAmount(long commit, UnresolvedGil? amount)
    {
        if (amount is not { } a) return;
        ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.UnresolvedReviewRow),commit,a.Increase,a.Decrease));
        ImGui.TextDisabled(T(TextKey.MoneyOriginalAmounts));
    }

    private bool ShowGilReview(LedgerBrowserState s)
    {
        var source = IsMoneySource(s.Filter);
        if ((!source && !s.Filter.UnresolvedMoneyOnly) || s.Dashboard is not { } view) return false;
        var blocked = s.Busy || s.Restore is not null;
        var notice = source ? TextKey.SourceReviewNotice : TextKey.UnresolvedReviewNotice;
        ImGui.BeginDisabled(blocked);
        try
        {
            if (s.GilReview is not { } review)
            {
                var label = source ? TextKey.SourceReview : TextKey.UnresolvedReview;
                if (Button(label,source ? "LargestSource" : "LargestUnresolved") && browser.TryLoadGilReview(s)) return true;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(notice));
                return false;
            }
            if (Button(TextKey.UnresolvedReviewClose,"CloseLargest") && browser.TryCloseGilReview(s)) return true;
            if (!review.Matches(view,s.Filter)) { ViewParagraph(T(TextKey.ViewNotLoaded)); return true; }
            if (s.ReviewOriginal is not null)
            {
                ViewSameLine(TextKey.UnresolvedReviewList);
                if (Button(TextKey.UnresolvedReviewList,"BackToLargest") && browser.TryCloseGilOriginal(s)) return true;
            }
        }
        finally { ImGui.EndDisabled(); }
        var page = s.GilReview!;
        if (s.ReviewOriginal is { } lookup)
        {
            var original = page.LargestIncreases.Concat(page.LargestDecreases).FirstOrDefault(r=>r.Commit==lookup.Commit);
            if (original is null || lookup.Dataset != page.Dataset || lookup.Revision != page.Revision || lookup.Fence != page.Fence)
            { ViewParagraph(T(TextKey.ViewNotLoaded)); return true; }
            ViewParagraph(original.ObservedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.CurrentCulture));
            if (original is SourceGilRecord classified)
            {
                ViewParagraph(ReviewCaption(original));
                DrawSelectedMoney(classified.Amount);
            }
            else if (original is UnresolvedGilRecord unknown) DrawUnresolvedAmount(lookup.Commit,unknown.Amount);
            if (lookup.Detail is { } detail && detail.Item.Commit==lookup.Commit)
                DrawObservationDetail(detail,s with{NearbyCauseLogs=lookup.Logs});
            else ViewParagraph(T(TextKey.OriginalNumberMissing));
            return true;
        }

        ViewSameLine(TextKey.ViewHelp);
        ViewHelp(notice);
        if (page is SourceGilReview report)
        {
            var total=report.Total;
            var estimates=report.Filter.MoneyScope==MoneyHistoryScope.SourceWithEstimates;
            ViewParagraph($"{Cause(total.Cause)} · {T(estimates ? TextKey.MoneySourceWithEstimates : TextKey.MoneyConfirmedSource)}");
            if (report.Records == 0) { ViewParagraph(T(TextKey.SourceReviewEmpty)); return true; }
            ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.SourceReviewTotal),
                report.Records,total.Income(true),total.Expense(true)));
            ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.SourceReviewBreakdown),
                T(TextKey.Confirmed),total.ConfirmedIncome,total.ConfirmedExpense));
            if (estimates)
                ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.SourceReviewBreakdown),
                    T(TextKey.Estimated),total.EstimatedIncome,total.EstimatedExpense));
        }
        else if (page is UnresolvedGilReview unresolved)
        {
            ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.UnresolvedReviewTotal),page.Records,
                unresolved.Total.Increase,unresolved.Total.Decrease));
            if (page.Records == 0) { ViewParagraph(T(TextKey.NoRecords)); return true; }
        }

        if (reviewSelection?.TryGetTarget(out var previous)!=true || !ReferenceEquals(previous,page))
        {
            reviewSelection = new(page);
            reviewOut = page.LargestIncreases.Count==0;
        }
        ImGui.BeginDisabled(blocked);
        try
        {
            void Choice(TextKey label,bool decrease,long count)
            {
                ImGui.BeginDisabled(count == 0);
                try
                {
                    if (ImGui.RadioButton(T(label)+"###Review"+label,reviewOut==decrease)) reviewOut=decrease;
                }
                finally { ImGui.EndDisabled(); }
            }
            var incoming=source ? TextKey.SourceReviewIn : TextKey.UnresolvedReviewIn;
            var outgoing=source ? TextKey.SourceReviewOut : TextKey.UnresolvedReviewOut;
            Choice(incoming,false,page.Increases);
            ImGui.SameLine();
            Choice(outgoing,true,page.Decreases);
            var values = reviewOut ? page.LargestDecreases : page.LargestIncreases;
            var caption = T(reviewOut ? outgoing : incoming);
            ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.UnresolvedReviewShowing),
                caption,values.Count,reviewOut ? page.Decreases : page.Increases));
            ViewParagraph(T(TextKey.UnresolvedReviewOpen));
            DrawRankedRows(s,values,source);
        }
        finally { ImGui.EndDisabled(); }
        return true;
    }

    private string ReviewCaption(IRankedGilRecord row) =>
        row is SourceGilRecord known
            ? string.Format(CultureInfo.CurrentCulture,T(TextKey.SourceReviewRow),
                row.Commit,Cause(known.Amount.Cause),row.Increase,row.Decrease)
            : string.Format(CultureInfo.CurrentCulture,T(TextKey.UnresolvedReviewRow),
                row.Commit,row.Increase,row.Decrease);

    private void DrawRankedRows(LedgerBrowserState s,IReadOnlyList<IRankedGilRecord> values,bool source)
    {
        if (values.Count == 0) return;
        string Amount(IRankedGilRecord row) => reviewOut ? $"-{row.Decrease:N0}" : $"+{row.Increase:N0}";
        string Quality(IRankedGilRecord row) => row is SourceGilRecord known ? SelectedMoneyQuality(known.Amount,reviewOut) : "";
        string Time(IRankedGilRecord row) => row.ObservedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.CurrentCulture);
        float Width(TextKey header,Func<IRankedGilRecord,string> cell) =>
            Math.Max(ImGui.CalcTextSize(T(header)).X,values.Max(row=>ImGui.CalcTextSize(cell(row)).X))+ImGui.GetStyle().ItemSpacing.X;
        var header = source ? TextKey.MoneySelectedAmount : TextKey.UnresolvedAmount;
        var amount = Width(header,Amount);
        var quality = source ? Width(TextKey.MoneySelectedQuality,Quality) : 0;
        var number = Width(TextKey.OriginalNumber,r=>"#"+r.Commit.ToString(CultureInfo.InvariantCulture));
        var date = Width(TextKey.ViewTime,Time);
        var columns = source ? 4 : 3;
        var total = amount+quality+number+date+ImGui.GetStyle().CellPadding.X*columns*2+ImGui.GetStyle().ScrollbarSize;
        var available = ImGui.GetContentRegionAvail().X;
        var name = source ? "RankedSource" : "Largest";
        var id = source ? "SourceRecord" : "UnresolvedRecord";
        if (!ImGui.BeginTable(name+(reviewOut?"Down":"Up"),columns,
            ImGuiTableFlags.RowBg|ImGuiTableFlags.ScrollX|ImGuiTableFlags.ScrollY,
            new Vector2(0,ViewTableHeight(values.Count,10)),total)) return;
        try
        {
            ImGui.TableSetupScrollFreeze(amount + ImGui.GetFontSize()*8 < available ? 1 : 0,1);
            ImGui.TableSetupColumn(T(header),ImGuiTableColumnFlags.WidthFixed,amount);
            if (source) ImGui.TableSetupColumn(T(TextKey.MoneySelectedQuality),ImGuiTableColumnFlags.WidthFixed,quality);
            ImGui.TableSetupColumn(T(TextKey.OriginalNumber),ImGuiTableColumnFlags.WidthFixed,number);
            ImGui.TableSetupColumn(T(TextKey.ViewTime),ImGuiTableColumnFlags.WidthFixed,date);
            ImGui.TableHeadersRow();
            foreach (var row in values)
            {
                ImGui.TableNextRow(); ImGui.TableNextColumn();
                if (ImGui.Selectable($"{Amount(row)}###{id}{row.Commit}",false,ImGuiSelectableFlags.SpanAllColumns) &&
                    browser.TryOpenGilOriginal(s,row)) return;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(ReviewCaption(row));
                if (source) { ImGui.TableNextColumn(); ImGui.TextUnformatted(Quality(row)); }
                ImGui.TableNextColumn(); ImGui.TextUnformatted("#"+row.Commit.ToString(CultureInfo.InvariantCulture));
                ImGui.TableNextColumn(); ImGui.TextUnformatted(Time(row));
            }
        }
        finally { ImGui.EndTable(); }
    }
}
