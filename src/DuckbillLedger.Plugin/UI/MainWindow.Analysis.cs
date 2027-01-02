using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

// The analysis pages: every source over time, two periods side by side, the balance, and items.
// Confirmed and estimated parts, evidence and numeric tables stay in the advanced views.
internal sealed partial class MainWindow
{
    private readonly record struct FlowPick(FlowCause? Cause, MoneySourceGroup? Group, bool Unknown);
    private FlowPick flowPick;
    private bool sourcesByExpense, compareExpense;
    private StatisticsPeriod? flowUnit;
    private WeakReference<MoneyFlowSnapshot>? comparisonAttempt, balanceAttempt;
    private WeakReference<DashboardSnapshot>? itemsAttempt;
    private string changeSearch = "";
    private ImmutableArray<AssetChange> changeRowsOf;
    private string? changeRowsSearch;
    private AssetChange[] changeRows = [];

    private static string Num(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    /// <summary>These pages describe a whole period. Conditions and readings of other pages end here.</summary>
    private LedgerBrowserState WholePeriod(LedgerBrowserState s, bool comparison = false, bool balance = false)
    {
        var request = TakePageRequest(s);
        if (s.Busy || s.Restore is not null || s.Dashboard is null) return s;
        if (s.HistoryReturn is null && s.GilReview is null && s.Error is null)
        {
            if (s.PeriodComparison is not null && !comparison && browser.TryCloseMoneyComparison(s)) s = browser.State;
            if (s.WalletBalances is not null && !balance && browser.TryCloseWalletBalances(s)) s = browser.State;
        }
        var reading = s.PeriodComparison is not null && comparison || s.WalletBalances is not null && balance;
        if (s.Error is null && (s.HistoryReturn is not null || s.InspectingMoney && !reading || s.GilReview is not null || s.Filter != new HistoryFilter(s.Filter.Range)))
            return browser.TryShowWholePeriod(s) ? s with { Busy = true } : s;
        request?.Invoke(s);
        return s;
    }

    private void DrawAnalysis(LedgerBrowserState s, Action<LedgerBrowserState> body, bool comparison = false, bool balance = false)
    {
        if (s.Purpose == LedgerPurpose.Offline) DrawViewContext(s, false);
        s = WholePeriod(s, comparison, balance);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(MathF.Round(ImGui.GetFontSize() * .5f)));
        ImGui.BeginDisabled(s.Restore is not null);
        try
        {
            DrawAnalysisMenu();
            DrawHomePeriod(s);
            if (s.MoneyFlow is null || s.Dashboard is null)
            { ImGui.TextDisabled(T(s.Busy ? TextKey.HomeLoading : s.ViewError is null ? TextKey.ViewNotLoaded : TextKey.ViewFailed)); if (s.ViewError is { } error && ImGui.IsItemHovered()) ImGui.SetTooltip(error); if (!s.Busy) DrawReload(); }
            else body(s);
        }
        finally { ImGui.EndDisabled(); ImGui.PopStyleVar(); }
        if (homeRequest is null && !s.InspectingMoney && ReferenceEquals(browser.State, s))
            browser.RefreshMoneyDashboard(capture.Status.Recording, true, !ViewCanRefresh() || customPeriod);
    }

    private void DrawAdvancedLink(string target, TextKey notice)
    {
        if (!preferences.ShowOriginals) return;
        PlaceNext(Wide(T(TextKey.RecordsAdvanced)) + ImGui.GetStyle().FramePadding.X * 2);
        if (Button(TextKey.RecordsAdvanced, "Advanced" + target)) GoTo(target);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(notice));
    }

    // Two periods and a balance are read at one moment. New records wait for a press, and never change the numbers under the eye.
    private void DrawNewRecords(LedgerBrowserState s)
    {
        if (!s.InspectingMoney || !Follows(s) || !browser.MoneyDashboardStatus(capture.Status.Recording).PendingSavedChanges) return;
        PlaceNext(Wide(T(TextKey.RecordsNew)) + ImGui.GetStyle().FramePadding.X * 2);
        if (Button(TextKey.RecordsNew, "RecordsNew")) homeRequest = next => browser.TryShowWholePeriod(next);
    }

    private void DrawCombine(bool first = false)
    {
        void Pick(bool combined, TextKey label, string id)
        {
            if (Choice(T(label), id, preferences.CombineSources == combined, first: first && combined) && preferences.CombineSources != combined)
            { flowPick = default; SavePreferences(preferences with { CombineSources = combined }); }
        }
        Pick(true, TextKey.HomeGroupClose, "SourcesCombined"); Pick(false, TextKey.HomeGroupOpen, "SourcesDetailed");
    }

    // A list with its own scroll, in the panel that the other pages use.
    private static bool BeginList(string id, Vector2 size, float pad = .5f)
    {
        var f = ImGui.GetFontSize();
        ImGui.PushStyleColor(ImGuiCol.ChildBg, LedgerColors.Panel); ImGui.PushStyleColor(ImGuiCol.Border, LedgerColors.Border);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(MathF.Round(f * pad), MathF.Round(f * .4f)));
        var visible = ImGui.BeginChild(id, size, true);
        ImGui.PopStyleVar(); ImGui.PopStyleColor(2);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 0));
        return visible;
    }

    private static void EndList() { ImGui.PopStyleVar(); ImGui.EndChild(); }

    private static void ListRows(int count, float step, Action<int> draw)
    {
        var clipper = ImGui.ImGuiListClipper();
        try { clipper.Begin(count, step); while (clipper.Step()) for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++) draw(i); }
        finally { clipper.Destroy(); }
    }

    private static void Chosen(Vector2 at, Vector2 size)
    {
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(at, at + size, ImGui.GetColorU32(ImGuiCol.Header), 2); draw.AddRectFilled(at, at + new Vector2(3, size.Y), Paint(LedgerColors.Accent), 1);
    }

    private static void RightWord(float right, float y, string value, Vector4 color) => Word(new(right - Wide(value), y), value, color);

    // Sources ------------------------------------------------------------------------------------------

    private void DrawSources(LedgerBrowserState s)
    {
        var money = s.MoneyFlow!; var days = (money.Range.ToUtc - money.Range.FromUtc).TotalDays;
        // Dates before the first record are not drawn, so only the count of recorded intervals limits a short unit.
        var unit = flowUnit is { } wanted && days <= MostDays(wanted) ? wanted : days <= 62 ? StatisticsPeriod.Day : days <= 400 ? StatisticsPeriod.Week : StatisticsPeriod.Month;
        var trend = LoadTrend(s, money, unit);
        DrawCombine(first: true);
        foreach (var (item, label) in new[] { (StatisticsPeriod.Day, TextKey.AnalysisDay), (StatisticsPeriod.Week, TextKey.AnalysisWeek), (StatisticsPeriod.Month, TextKey.AnalysisMonth) })
            if (days <= MostDays(item) && Choice(T(label), "FlowUnit" + item, unit == item)) flowUnit = item;
        DrawMoneyExport(s, MoneyCsvKind.Sources, estimates: true);
        DrawAdvancedLink("Money", TextKey.SourcesAdvancedNotice);

        var rows = (preferences.CombineSources ? money.GroupedSources() : money.Sources).Where(row => row.Income(true) > 0 || row.Expense(true) > 0)
            .OrderByDescending(row => sourcesByExpense ? row.Expense(true) : row.Income(true)).ThenByDescending(row => row.Income(true) + row.Expense(true)).ThenBy(row => row.Cause).ToArray();
        var unknown = money.UnresolvedIn != 0 || money.UnresolvedOut != 0;
        if (rows.Length == 0 && !unknown) { HomeEmptyPanel(T(money.LastBalance is null ? TextKey.HomeNoRecords : TextKey.HomeNoFlow)); return; }
        // A source that has nothing in this period cannot stay chosen.
        if (flowPick.Unknown ? !unknown : flowPick.Cause is { } old && !rows.Any(row => row.Cause == old && row.Group == flowPick.Group)) flowPick = default;
        DrawSourceChart(money, trend);
        DrawSourceTable(money, rows, unknown);

        static double MostDays(StatisticsPeriod period) => period switch { StatisticsPeriod.Day => 127, StatisticsPeriod.Week => 880, _ => double.MaxValue };
    }

    private HistoryFilter? PickedHistory(MoneyFlowSnapshot money, FlowPick pick) =>
        pick.Unknown ? money.UnresolvedHistory() : pick.Group is { } group ? money.History(group) : money.History(pick.Cause);

    private void DrawSourceChart(MoneyFlowSnapshot money, MoneyTrendSnapshot? trend)
    {
        var f = ImGui.GetFontSize(); var size = new Vector2(ImGui.GetContentRegionAvail().X, f * 10.4f); var at = HomePanel(size); var pick = flowPick;
        var row = pick.Group is { } group ? money.Group(group) : pick.Cause is { } cause ? money.Sources.FirstOrDefault(item => item.Cause == cause) : null;
        var name = pick.Unknown ? T(TextKey.HomeUnknownSource) : row is null ? T(TextKey.RecordAnySource) : Source(row.Cause, row.Group);
        var (gained, spent) = pick.Unknown ? (money.UnresolvedIn, money.UnresolvedOut) : row is null ? (money.Income(true), money.Expense(true)) : (row.Income(true), row.Expense(true));
        var mark = pick.Unknown ? LedgerSymbols.Unknown : row is null ? (Symbol.Coins, LedgerColors.Muted) : LedgerSymbols.Of(row.Cause, row.Group);
        if (HomeTitle(at, size.X, name, T(TextKey.HomeOpenHistory), "SourceHistory", mark)) HomeOpen(m => PickedHistory(m, pick));
        // The totals stand next to the name when they fit, and below it in a narrow window.
        var x = at.X + f * .8f + IconWidth(size.X) + Wide(name) + f * 1.4f; var y = at.Y + f * .55f; var room = at.X + size.X - Wide(T(TextKey.HomeOpenHistory) + " >") - f * 2.4f; var top = f * 1.9f;
        var totals = new List<(string Text, Vector4 Color)>();
        if (gained != 0) totals.Add((pick.Unknown ? Signed(gained) : $"{T(TextKey.HomeIncome)} {Num(gained)}", pick.Unknown ? LedgerColors.Muted : LedgerColors.Income));
        if (spent != 0) totals.Add((pick.Unknown ? Signed(-spent) : $"{T(TextKey.HomeExpense)} {Num(spent)}", pick.Unknown ? LedgerColors.Muted : LedgerColors.Expense));
        if (row is null && !pick.Unknown) totals.Add(($"{T(TextKey.HomeNet)} {Signed(gained - spent)}", LedgerColors.Text));
        if (x + totals.Sum(part => Wide(part.Text) + f) > room + f) { x = at.X + f * .8f; y += f * 1.4f; room = at.X + size.X - f * .8f; top += f * 1.3f; }
        foreach (var (value, color) in totals) { if (x + Wide(value) > room) break; Word(new(x, y), value, color); x += Wide(value) + f; }
        if (trend is null) Word(at + new Vector2(f * .8f, top + f * .5f), T(TextKey.HomeLoading), LedgerColors.Muted);
        else
        {
            var points = pick.Unknown ? [.. trend.Points.Select(point => point with { Amounts = new(point.UnresolvedIn, point.UnresolvedOut, 0, 0), FlowLegs = point.HasUnresolvedGil() ? 1 : 0, ComparedValues = 0,
                    BaselineValues = 0, UnappliedValues = 0, GapRecords = 0, UnprovenQuantityValues = 0, UnresolvedIn = 0, UnresolvedOut = 0 })]
                : pick.Group is { } many ? trend.PointsOf(MoneySourceGroups.Causes(many)) : pick.Cause is { } only ? trend.PointsOf([only]) : trend.Points;
            var skip = LeadingEmpty(trend.Points, trend.Period);
            if (DrawFlowBars("SourceChart", points[skip..], at + new Vector2(f * .8f - 8, top), new(size.X - f * 1.6f + 16, size.Y - top - f * .3f), pick.Unknown) is { HasEvidence: true } chosen)
                homeRequest = next =>
                {
                    if (next.MoneyTrend is not { } chart || chart.Points.FirstOrDefault(p => p.FromUtc == chosen.FromUtc) is not { } point) return;
                    if ((pick.Unknown ? chart.UnresolvedHistory(point) : pick.Group is { } g ? chart.History(point, g) : pick.Cause is { } c ? chart.History(point, c) : chart.History(point)) is { } filter)
                        OpenRelatedHistory(next, filter);
                };
        }
        EndPanel(at, size);
    }

    private void DrawSourceTable(MoneyFlowSnapshot money, MoneySourceRow[] rows, bool unknown)
    {
        var f = ImGui.GetFontSize(); var full = ImGui.GetContentRegionAvail().X; var pad = f * .8f; var gap = f * 1.1f;
        var income = Math.Max(Wide(T(TextKey.HomeIncome)) + f, Wide(Num(Math.Max(money.Income(true), money.UnresolvedIn))));
        var expense = Math.Max(Wide(T(TextKey.HomeExpense)) + f, Wide(Num(Math.Max(money.Expense(true), money.UnresolvedOut))));
        var share = Math.Max(Wide("100%"), Wide(T(TextKey.AnalysisShare)));
        var icon = IconWidth(full); var names = full - pad * 2 - icon - income - expense - gap * 2; var shares = names - share * 2 - gap * 2 >= f * 9; if (shares) names -= share * 2 + gap * 2;
        // Two long amounts leave no room for a name in a small window. They go below it.
        var stacked = names < rows.Select(row => Wide(Source(row.Cause, row.Group))).Append(f * 5).Max(); var step = MathF.Round(f * (stacked ? 3.1f : 1.8f));
        var total = 1 + rows.Length + (unknown ? 1 : 0); var size = new Vector2(full, f * .8f + f * 1.9f + (total - 1) * step); var at = HomePanel(size); var draw = ImGui.GetWindowDrawList();
        var right = at.X + full - pad; var expenseRight = right - (shares ? share + gap : 0); var incomeRight = expenseRight - expense - gap - (shares ? share + gap : 0);
        var y = at.Y + f * .4f;
        Word(new(at.X + pad, y + f * .35f), T(TextKey.AnalysisSources), LedgerColors.Muted);
        void Heading(string id, TextKey label, float end, float width, bool byExpense)
        {
            if (HomeArea(id, new(end - width, y), new(width + f * .3f, f * 1.6f))) sourcesByExpense = byExpense;
            var chosen = sourcesByExpense == byExpense; RightWord(end, y + f * .35f, T(label), chosen ? LedgerColors.Accent : LedgerColors.Muted);
            if (chosen) draw.AddRectFilled(new(end - Wide(T(label)), y + f * 1.5f), new(end, y + f * 1.5f + 2), Paint(LedgerColors.Accent));
        }
        Heading("SortIncome", TextKey.HomeIncome, incomeRight, income, false); Heading("SortExpense", TextKey.HomeExpense, expenseRight, expense, true);
        if (shares) { RightWord(incomeRight + gap + share, y + f * .35f, T(TextKey.AnalysisShare), LedgerColors.Muted); RightWord(right, y + f * .35f, T(TextKey.AnalysisShare), LedgerColors.Muted); }
        y += f * 1.9f;
        foreach (var row in rows)
            Line(new(row.Cause, row.Group, false), Source(row.Cause, row.Group), row.Income(true), row.Expense(true), money.Income(true), money.Expense(true));
        if (unknown) Line(new(null, null, true), T(TextKey.HomeUnknownSource), money.UnresolvedIn, money.UnresolvedOut, 0, 0);
        EndPanel(at, size);

        void Line(FlowPick pick, string name, long gained, long spent, long allGained, long allSpent)
        {
            var from = new Vector2(at.X + f * .3f, y); var area = new Vector2(full - f * .6f, step); var known = !pick.Unknown;
            if (flowPick == pick) Chosen(from, area);
            if (HomeArea("Source" + (pick.Unknown ? "Unknown" : pick.Group?.ToString() ?? pick.Cause.ToString()), from, area)) flowPick = flowPick == pick ? default : pick;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(pick.Unknown ? TextKey.HomeUnknownNotice : TextKey.AnalysisPick));
            var line = y + (stacked ? f * .3f : (step - f) / 2); var numbers = stacked ? line + f * 1.3f : line;
            if (icon > 0) Mark(new(at.X + pad, line), LedgerSymbols.Of(pick.Cause, pick.Group));
            Word(new(at.X + pad + icon, line), Fit(name, stacked ? full - pad * 2 - icon : names), known ? LedgerColors.Text : LedgerColors.Muted);
            void Amount(float end, long value, long all, Vector4 color)
            {
                if (value == 0) return;
                RightWord(end, numbers, Num(value), known ? color : LedgerColors.Muted);
                if (shares && all > 0) RightWord(end + gap + share, numbers, Share(value, all), LedgerColors.Muted);
            }
            Amount(incomeRight, gained, allGained, LedgerColors.Income); Amount(expenseRight, spent, allSpent, LedgerColors.Expense);
            y += step;
        }
    }

    private static string Share(long part, long all) => (double)part / all is > 0 and < .01 ? "<1%" : ((double)part / all).ToString("0%", CultureInfo.InvariantCulture);

    // Two periods ----------------------------------------------------------------------------------------

    private readonly record struct ComparedRow(string Id, string Name, MoneyComparisonAmounts Amounts, HistoryFilter? Before, HistoryFilter? Now, Vector4 Color, bool Signed = false, (Symbol Symbol, Vector4 Color) Mark = default);

    private void DrawComparedPeriods(LedgerBrowserState s)
    {
        var money = s.MoneyFlow!;
        if (MoneyComparisonPeriods.From(money.Range, s.MoneyPeriod, TimeZoneInfo.Local) is null)
        { HomeEmptyPanel(T(s.MoneyPeriod == MoneyPeriodPreset.AllTime ? TextKey.CompareAllTime : s.MoneyPeriod == MoneyPeriodPreset.ThisSession ? TextKey.CompareSession : TextKey.CompareNoPrior)); return; }
        if (s.PeriodComparison is not { } pair || !ReferenceEquals(pair.Current, money))
        {
            if (!s.Busy && s.Error is null && (comparisonAttempt?.TryGetTarget(out var tried) != true || !ReferenceEquals(tried, money)) && browser.TryLoadMoneyComparison(s)) comparisonAttempt = new(money);
            ImGui.TextDisabled(T(TextKey.HomeLoading)); return;
        }
        comparisonAttempt = null;
        if (Choice(T(TextKey.HomeIncome), "CompareIncome", !compareExpense, first: true)) compareExpense = false;
        if (Choice(T(TextKey.HomeExpense), "CompareExpense", compareExpense)) compareExpense = true;
        DrawCombine(); DrawMoneyExport(s, MoneyCsvKind.Comparison, estimates: true); DrawNewRecords(s);
        ViewParagraph($"{T(TextKey.CompareEarlier)}  {HomeRange(pair.Previous.Range)}   {T(TextKey.CompareSelected)}  {HomeRange(pair.Current.Range)}");
        ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Muted);
        if (!pair.CanCalculateChange) ViewParagraph(T(!MoneyComparison.HasActivity(pair.Previous) || !MoneyComparison.HasActivity(pair.Current) ? TextKey.CompareNothing : TextKey.CompareMissing));
        else ViewParagraph(T(pair.Periods.Basis switch
        {
            MoneyComparisonBasis.PreviousDay => TextKey.CompareDay, MoneyComparisonBasis.PreviousWeek => TextKey.CompareWeek, MoneyComparisonBasis.MonthToDate => TextKey.CompareMonth,
            MoneyComparisonBasis.ShorterMonth => TextKey.CompareShortMonth, MoneyComparisonBasis.FullMonth => TextKey.CompareWholeMonth, _ => TextKey.CompareDuration
        }));
        ImGui.PopStyleColor();

        HistoryFilter? Offer(HistoryFilter filter) => pair.OffersHistory(filter) ? filter : null;
        ComparedRow Total(MoneyComparisonMetric metric, TextKey name, Vector4 color) => metric == MoneyComparisonMetric.Net
            ? new("Net", T(name), pair.Total(metric, true), null, null, color, true, (Symbol.Balance, color))
            : new(metric.ToString(), T(name), pair.Total(metric, true), Offer(pair.Previous.History(metric == MoneyComparisonMetric.Income)), Offer(pair.Current.History(metric == MoneyComparisonMetric.Income)), color, Mark: (metric == MoneyComparisonMetric.Income ? Symbol.Plus : Symbol.Minus, color));
        DrawComparedTable("Totals", "", [Total(MoneyComparisonMetric.Income, TextKey.HomeIncome, LedgerColors.Income), Total(MoneyComparisonMetric.Expense, TextKey.HomeExpense, LedgerColors.Expense),
            Total(MoneyComparisonMetric.Net, TextKey.HomeNet, LedgerColors.Text)], bars: false);
        var shown = compareExpense ? MoneyComparisonMetric.Expense : MoneyComparisonMetric.Income; var side = compareExpense ? LedgerColors.Expense : LedgerColors.Income;
        var lines = pair.Lines(shown, true, preferences.CombineSources).Select(line =>
        {
            HistoryFilter History(MoneyFlowSnapshot period) => line.Group is { } group ? period.History(group) : period.History(line.Cause);
            return new ComparedRow(line.Group?.ToString() ?? line.Cause.ToString(), Source(line.Cause, line.Group), line.Amounts, line.HasPrevious ? Offer(History(pair.Previous)) : null, line.HasCurrent ? Offer(History(pair.Current)) : null, side, Mark: LedgerSymbols.Of(line.Cause, line.Group));
        }).ToList();
        long Unknown(MoneyFlowSnapshot period) => compareExpense ? period.UnresolvedOut : period.UnresolvedIn;
        if (Unknown(pair.Previous) != 0 || Unknown(pair.Current) != 0)
            lines.Add(new("Unknown", T(TextKey.HomeUnknownSource), new(Unknown(pair.Previous), Unknown(pair.Current), pair.CanCalculateChange ? (decimal)Unknown(pair.Current) - Unknown(pair.Previous) : null),
                Unknown(pair.Previous) != 0 ? Offer(pair.Previous.UnresolvedHistory()) : null, Unknown(pair.Current) != 0 ? Offer(pair.Current.UnresolvedHistory()) : null, LedgerColors.Muted, Mark: LedgerSymbols.Unknown));
        if (lines.Count == 0) HomeEmptyPanel(T(compareExpense ? TextKey.HomeNoExpense : TextKey.HomeNoIncome));
        else DrawComparedTable("Sources", T(compareExpense ? TextKey.HomeTopExpense : TextKey.HomeTopIncome), lines, bars: true);
    }

    private void DrawComparedTable(string id, string title, IReadOnlyList<ComparedRow> rows, bool bars)
    {
        var f = ImGui.GetFontSize(); var full = ImGui.GetContentRegionAvail().X; var pad = f * .8f; var gap = f * 1.1f;
        string Amount(ComparedRow row, long? value) => value is not { } number ? "-" : row.Signed ? MainWindow.Signed(number) : Num(number);
        string Change(ComparedRow row) => row.Amounts.Change?.ToString("+#,0;-#,0;0", CultureInfo.CurrentCulture) ?? "-";
        float Column(TextKey heading, Func<ComparedRow, string> cell) => Math.Max(Wide(T(heading)), rows.Max(row => Wide(cell(row))));
        var before = Column(TextKey.CompareEarlier, row => Amount(row, row.Amounts.Previous)); var now = Column(TextKey.CompareSelected, row => Amount(row, row.Amounts.Current)); var change = Column(TextKey.CompareChange, Change);
        var icon = IconWidth(full); var names = full - pad * 2 - icon - before - now - change - gap * 3; var stacked = names < rows.Max(row => Wide(row.Name));
        var step = MathF.Round(f * ((stacked ? 3.1f : 1.7f) + (bars ? .7f : 0))); var size = new Vector2(full, f * .9f + (stacked && title.Length == 0 ? 0 : f * 1.7f) + rows.Count * step);
        var at = HomePanel(size); var draw = ImGui.GetWindowDrawList(); var right = at.X + full - pad; var y = at.Y + f * .4f;
        if (title.Length > 0)
        {
            if (icon > 0) Mark(new(at.X + pad, y + f * .3f), compareExpense ? (Symbol.Minus, LedgerColors.Expense) : (Symbol.Plus, LedgerColors.Income));
            Word(new(at.X + pad + icon, y + f * .3f), Fit(title, stacked ? full - pad * 2 - icon : names), LedgerColors.Text);
        }
        if (!stacked)
        {
            RightWord(right, y + f * .3f, T(TextKey.CompareChange), LedgerColors.Muted); RightWord(right - change - gap, y + f * .3f, T(TextKey.CompareSelected), LedgerColors.Muted);
            RightWord(right - change - now - gap * 2, y + f * .3f, T(TextKey.CompareEarlier), LedgerColors.Muted);
        }
        if (!stacked || title.Length > 0) y += f * 1.7f;
        var most = Math.Max(1, rows.Max(row => Math.Max(Math.Abs(row.Amounts.Previous ?? 0), Math.Abs(row.Amounts.Current ?? 0))));
        foreach (var row in rows)
        {
            var line = y + f * .35f;
            void Cell(string side, float end, float top, string value, HistoryFilter? target, Vector4 color)
            {
                var width = Wide(value);
                if (target is not null)
                {
                    if (HomeArea("Compare" + id + side + row.Id, new(end - width - f * .3f, top - f * .2f), new(width + f * .6f, f * 1.4f))) homeRequest = next => OpenRelatedHistory(next, target);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.HomeOpenHistory));
                }
                RightWord(end, top, value, color);
            }
            var old = Amount(row, row.Amounts.Previous); var current = Amount(row, row.Amounts.Current); var changed = Change(row);
            var muted = LedgerColors.Muted; var tone = row.Amounts.Current is null or 0 ? muted : row.Color;
            if (icon > 0) Mark(new(at.X + pad, line), row.Mark);
            Word(new(at.X + pad + icon, line), Fit(row.Name, stacked ? full - pad * 2 - icon - Wide(changed) - f : names), row.Color == muted ? muted : LedgerColors.Text);
            RightWord(right, line, changed, LedgerColors.Text);
            if (stacked)
            {
                // The same words as the line above the tables, so the two amounts cannot be mixed up.
                var second = line + f * 1.35f; var arrow = Wide(">") + f * 1.2f;
                Cell("Now", right, second, current, row.Now, tone); var middle = right - Wide(current) - f * .6f;
                RightWord(middle, second, ">", muted); Cell("Before", middle - arrow + f * .6f, second, old, row.Before, muted);
            }
            else { Cell("Now", right - change - gap, line, current, row.Now, tone); Cell("Before", right - change - now - gap * 2, line, old, row.Before, muted); }
            if (bars)
            {
                var bar = y + step - f * .62f; var width = full - pad * 2;
                void Bar(float top, long? value, Vector4 color) { if (value is > 0) draw.AddRectFilled(new(at.X + pad, top), new(at.X + pad + Math.Max(2, width * (float)((double)value.Value / most)), top + 3), Paint(color), 1); }
                Bar(bar, row.Amounts.Previous, muted with { W = .55f }); Bar(bar + 4, row.Amounts.Current, row.Color);
            }
            y += step;
        }
        EndPanel(at, size);
    }

    // Balance ---------------------------------------------------------------------------------------------

    private void DrawBalance(LedgerBrowserState s)
    {
        var money = s.MoneyFlow!; var days = (money.Range.ToUtc - money.Range.FromUtc).TotalDays;
        var unit = days <= 62 ? StatisticsPeriod.Day : days <= 400 ? StatisticsPeriod.Week : StatisticsPeriod.Month;
        if (s.WalletBalances is not { } page || page.Period != unit || page.WindowToUtc != page.Range.ToUtc || !page.MatchesWallet(money, s.Character))
        {
            if (!s.Busy && s.Error is null && (balanceAttempt?.TryGetTarget(out var tried) != true || !ReferenceEquals(tried, money)) && browser.TryLoadWalletBalances(s, unit)) balanceAttempt = new(money);
            ImGui.TextDisabled(T(TextKey.HomeLoading)); return;
        }
        balanceAttempt = null; var own = page; var book = BalanceBook(s, page);
        if (book.Retainers.Length > 0)
        {
            if (Choice(T(TextKey.BalanceWithRetainers), "BalanceAll", !balanceOwnOnly, first: true)) balanceOwnOnly = false;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.BalanceRetainersNotice));
            if (Choice(T(TextKey.BalanceOwnOnly), "BalanceOwn", balanceOwnOnly)) balanceOwnOnly = true;
            if (!balanceOwnOnly) { if (balanceBook!.Value.Total is { } total) page = total; else ImGui.TextWrapped(T(TextKey.BalanceRetainersUnknown)); }
        }
        var first = FirstKnown(page); var points = page.Points;
        if (first < 0) { HomeEmptyPanel(T(money.LastBalance is null ? TextKey.HomeNoRecords : TextKey.BalanceNone)); return; }
        DrawNewRecords(s);
        var f = ImGui.GetFontSize(); var full = ImGui.GetContentRegionAvail().X;
        var start = points.Skip(first).First(point => point.Quantity is not null); var last = points[^1];
        (string Label, string Value)[] facts = [(T(TextKey.BalanceFirst), Num(start.Quantity!.Value)), (T(TextKey.BalanceLast), last.Quantity is { } end ? Num(end) : T(TextKey.BalanceUnknown)),
            (T(TextKey.CompareChange), last.Quantity is { } now ? Signed(now - start.Quantity.Value) : "-")];
        var top = HomePanel(new(full, f * 3.5f)); var each = (full - f * 1.6f) / 3; var scale = Math.Min(1.25f, facts.Min(fact => each * .92f / Math.Max(1, Wide(fact.Value))));
        for (var i = 0; i < 3; i++) { Word(top + new Vector2(f * .8f + each * i, f * .5f), facts[i].Label, LedgerColors.Muted); Word(top + new Vector2(f * .8f + each * i, f * 1.75f), facts[i].Value, LedgerColors.Text, scale); }
        EndPanel(top, new(full, f * 3.5f));

        var size = new Vector2(full, f * 11); var at = HomePanel(size);
        if (DrawBalanceLine("BalanceChart", page, ReferenceEquals(own, page) ? null : own, first, at + new Vector2(f * .8f - 8, f * .5f), new(size.X - f * 1.6f + 16, size.Y - f * .8f)) is { } pressed) Open(pressed);
        EndPanel(at, size);

        var step = MathF.Round(f * 1.7f); var count = points.Length - 1 - first; if (count < 1) return;
        var visible = BeginList("BalanceList", new(full, Math.Max(f * 8, ImGui.GetContentRegionAvail().Y - 2)));
        try
        {
            if (!visible) return;
            ListRows(count, step, row =>
            {
                var i = points.Length - 1 - row; var width = ImGui.GetContentRegionAvail().X; var from = ImGui.GetCursorScreenPos(); var y = from.Y + (step - f) / 2; var right = from.X + width - f * .3f;
                if (HomeArea("BalanceRow" + i, from, new(width, step))) Open(i);
                var name = HomeRange(new(points[i - 1].AsOfUtc, points[i].AsOfUtc)); Word(new(from.X + f * .3f, y), name, LedgerColors.Muted); var left = from.X + f * 1.3f + Wide(name);
                var value = points[i].Quantity is { } amount ? Num(amount) : T(TextKey.BalanceUnknown); value = Fit(value, right - left);
                RightWord(right, y, value, points[i].Quantity is null ? LedgerColors.Muted : LedgerColors.Text); right -= Math.Max(Wide(value), Wide(Num(points[^1].Quantity ?? money.LastBalance ?? 0))) + f;
                if (points[i].Quantity - points[i - 1].Quantity is { } change && change != 0 && right - Wide(Signed(change)) > left) RightWord(right, y, Signed(change), change > 0 ? LedgerColors.Income : LedgerColors.Expense);
                EndPanel(from, new(width, step));
            });
        }
        finally { EndList(); }

        void Open(int point) { if (point > 0) { var wanted = page.WalletHistory(point); homeRequest = next => OpenRelatedHistory(next, wanted); } }
    }

    // What the retainers had when the balance was read. Both stay as they are until the next reading, so that a later visit to a retainer is never in only one of them.
    private (HistoricalBalancePage Page, RetainerBook Book, HistoricalBalancePage? Total)? balanceBook;
    private bool balanceOwnOnly;
    private RetainerBook BalanceBook(LedgerBrowserState s, HistoricalBalancePage page)
    {
        var book = Retainers(s); if (book.Retainers.IsEmpty) { balanceBook = null; return book; }
        if (balanceBook is not { } kept || !ReferenceEquals(kept.Page, page))
            balanceBook = kept = (page, book, page.WithRetainers(book.Gil, book.Sales.Notified, book.Retainers.Min(r => r.GilAt)));
        return kept.Book;
    }

    // The point before the first known one gives that interval its start. Earlier empty dates are left out.
    private static int FirstKnown(HistoricalBalancePage page)
    {
        for (var i = 0; i < page.Points.Length; i++) if (page.Points[i].Quantity is not null) return Math.Max(0, Math.Min(i - 1, page.Points.Length - 2));
        return -1;
    }

    /// <summary>One known quantity at the end of each interval. The scale is written at its top and bottom, because it does not start at zero.</summary>
    private int? DrawBalanceLine(string id, HistoricalBalancePage page, HistoricalBalancePage? own, int first, Vector2 origin, Vector2 area)
    {
        var f = ImGui.GetFontSize(); var points = page.Points[first..]; var draw = ImGui.GetWindowDrawList();
        ImGui.SetCursorScreenPos(origin); var clicked = ImGui.InvisibleButton("###" + id, Vector2.Max(area, Vector2.One)); var hovered = ImGui.IsItemHovered();
        var known = points.Where(point => point.Quantity is not null).Select(point => point.Quantity!.Value).ToArray(); if (known.Length == 0) return null;
        long low = known.Min(), high = known.Max(); var spread = Math.Max(1, (double)high - low);
        var plot = new CalendarPlot(origin, area, f); plot.Axis(points, static point => point.AsOfLocal, points[^1].AsOfLocal);
        var top = plot.Top + f * 1.3f; var height = Math.Max(1, plot.Bottom - top - f * 1.4f);
        Vector2 Place(int i) => new(plot.TimeX(points[i].AsOfUtc, points[0].AsOfUtc, points[^1].AsOfUtc), low == high ? top + height / 2 : top + (float)((high - (double)points[i].Quantity!.Value) / spread) * height);
        var color = Paint(LedgerColors.Information); var size = Math.Clamp(plot.Width / points.Length * .3f, 1.5f, 3.5f); Vector2? before = null;
        for (var i = 0; i < points.Length; i++)
        {
            if (points[i].Quantity is null) { before = null; continue; }
            var at = Place(i); if (before is { } from) draw.AddLine(from, at, color, 2); draw.AddCircleFilled(at, size, color); before = at;
        }
        Word(new(plot.Left, plot.Top - f * .1f), Num(high), LedgerColors.Muted); if (low != high) Word(new(plot.Left, plot.Bottom - f * 1.2f), Num(low), LedgerColors.Muted);
        if (!hovered || !plot.InDataArea(ImGui.GetMousePos().Y)) return null;
        var mouse = ImGui.GetMousePos().X; var near = Enumerable.Range(0, points.Length).MinBy(i => Math.Abs(plot.TimeX(points[i].AsOfUtc, points[0].AsOfUtc, points[^1].AsOfUtc) - mouse));
        var x = plot.TimeX(points[near].AsOfUtc, points[0].AsOfUtc, points[^1].AsOfUtc); plot.Highlight(x, x); if (points[near].Quantity is not null) draw.AddCircle(Place(near), size + 3, Paint(LedgerColors.Text));
        ImGui.BeginTooltip();
        ImGui.TextUnformatted(near == 0 ? T(TextKey.BalanceFirst) : HomeRange(new(points[near - 1].AsOfUtc, points[near].AsOfUtc)));
        ImGui.TextUnformatted(points[near].Quantity is { } shown ? Num(shown) : T(TextKey.BalanceUnknown));
        if (own?.Points[near + first].Quantity is { } mine) ImGui.TextUnformatted(points[near].Quantity is { } whole ? string.Format(CultureInfo.CurrentCulture, T(TextKey.BalanceParts), mine, whole - mine) : string.Format(CultureInfo.CurrentCulture, T(TextKey.HomeOwnGil), mine));
        ImGui.EndTooltip();
        return clicked ? near + first : null;
    }

    // Items ------------------------------------------------------------------------------------------------

    private void DrawItemChanges(LedgerBrowserState s)
    {
        var f = ImGui.GetFontSize(); var view = s.Dashboard!;
        if (s.AssetChanges is null && !s.Busy && s.Error is null && !MatchesRequestSnapshot(itemsAttempt, view) && browser.TryLoadAssetChanges(s)) itemsAttempt = CaptureRequestSnapshot(view);
        SearchBox("ItemSearch", ref changeSearch, first: true);
        DrawAdvancedLink("Statistics", TextKey.ItemsAdvancedNotice);
        if (s.AssetChanges is not { } page) { ImGui.TextDisabled(T(TextKey.HomeLoading)); return; }
        var search = changeSearch.Trim();
        if (changeRowsOf != page.Rows || changeRowsSearch != search)
        {
            changeRowsOf = page.Rows; changeRowsSearch = search; var gil = new AssetKey(AssetNamespace.Item, 1);
            changeRows = [.. page.Rows.Where(row => row.Asset != gil && (search.Length == 0 || row.Name.Contains(search, StringComparison.OrdinalIgnoreCase)))];
        }
        var rows = changeRows;
        if (rows.Length == 0) { HomeEmptyPanel(T(search.Length > 0 ? TextKey.ItemsNoMatch : TextKey.ItemsNone)); return; }
        var full = ImGui.GetContentRegionAvail().X; var step = MathF.Round(f * 1.7f);
        var visible = BeginList("ItemList", new(full, Math.Max(f * 8, ImGui.GetContentRegionAvail().Y - 2)));
        try
        {
            if (!visible) return;
            var width = ImGui.GetContentRegionAvail().X - f * .6f; float Column(TextKey heading, Func<AssetChange, string> cell) => Math.Max(Wide(T(heading)), rows.Max(row => Wide(cell(row))));
            var net = Column(TextKey.CompareChange, row => Signed(row.Net)); var gained = Column(TextKey.ItemsGained, row => Num(row.Gained)); var lost = Column(TextKey.ItemsLost, row => Num(row.Lost)); var gap = f * 1.2f;
            var time = Wide(HomeTime(DateTimeOffset.Now.AddDays(-200))); var both = width - net - gained - lost - gap * 3 >= f * 9; var when = both && width - net - gained - lost - time - gap * 4 >= f * 12;
            var head = ImGui.GetCursorScreenPos(); var right = head.X + width + f * .3f; var y = head.Y + f * .3f;
            Word(new(head.X + f * .3f, y), string.Format(CultureInfo.CurrentCulture, T(TextKey.OwnedKinds), rows.Length), LedgerColors.Muted); RightWord(right, y, T(TextKey.CompareChange), LedgerColors.Muted);
            if (both) { RightWord(right - net - gap, y, T(TextKey.ItemsLost), LedgerColors.Muted); RightWord(right - net - lost - gap * 2, y, T(TextKey.ItemsGained), LedgerColors.Muted); }
            ImGui.Dummy(new(width, step)); if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.ItemsNotice));
            ListRows(rows.Length, step, i =>
            {
                var row = rows[i]; var at = ImGui.GetCursorScreenPos(); var size = new Vector2(width + f * .6f, step); var line = at.Y + (step - f) / 2; var end = at.X + width + f * .3f;
                if (HomeArea("Item" + LedgerKeys.Asset(row.Asset), at, size)) { var wanted = page.History(row); homeRequest = next => OpenRelatedHistory(next, wanted); }
                RightWord(end, line, Signed(row.Net), LedgerColors.Text); end -= net + gap;
                if (both) { if (row.Lost > 0) RightWord(end, line, Num(row.Lost), LedgerColors.Muted); end -= lost + gap; if (row.Gained > 0) RightWord(end, line, Num(row.Gained), LedgerColors.Muted); end -= gained + gap; }
                if (when) { RightWord(end, line, HomeTime(row.LastAt), LedgerColors.Muted); end -= time + gap; }
                var icon = IconWidth(width); if (icon > 0) Picture(new(at.X + f * .3f, line), row.Asset);
                Word(new(at.X + f * .3f + icon, line), Fit(FormatAssetName(row.Asset, row.Name), end - at.X - f * .3f - icon), LedgerColors.Text);
                EndPanel(at, size);
            });
        }
        finally { EndList(); }
    }

    /// <summary>Finds while typing. Only for lists that are already read.</summary>
    private bool SearchBox(string id, ref string value, bool first = false)
    {
        var hint = T(TextKey.RecordSearch); var width = Math.Min(ImGui.GetContentRegionAvail().X, Math.Max(ImGui.GetFontSize() * 12, Wide(hint) + ImGui.GetStyle().FramePadding.X * 2));
        if (!first) PlaceNext(width); ImGui.SetNextItemWidth(width);
        var changed = ImGui.InputText("###" + id, ref value, 120);
        if (value.Length == 0 && !ImGui.IsItemActive()) SearchHint(hint, width);
        return changed;
    }

    // In the empty box that was drawn last.
    private void SearchHint(string hint, float width)
    {
        var from = ImGui.GetItemRectMin() + ImGui.GetStyle().FramePadding; var icon = MathF.Round(ImGui.GetFontSize() * IconRoom);
        if (width >= Wide(hint) + icon + ImGui.GetStyle().FramePadding.X * 2) { Mark(from, Symbol.Search, LedgerColors.Muted); from.X += icon; }
        Word(from, hint, LedgerColors.Muted);
    }
}
