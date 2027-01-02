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

// The first page: how much gil there is, where it came from and where it went in one period.
// Every amount leads to its own records. Settings of the chart and exports are on the analysis page.
internal sealed partial class MainWindow
{
    private static readonly MoneyPeriodPreset[] HomePeriods = [MoneyPeriodPreset.Today, MoneyPeriodPreset.ThisWeek, MoneyPeriodPreset.ThisMonth, MoneyPeriodPreset.PreviousMonth];
    private static readonly MoneyPeriodPreset[] SessionPeriods = [MoneyPeriodPreset.Today, MoneyPeriodPreset.ThisSession, MoneyPeriodPreset.ThisWeek, MoneyPeriodPreset.ThisMonth, MoneyPeriodPreset.PreviousMonth];
    private static readonly MoneyPeriodPreset[] OtherPeriods = [MoneyPeriodPreset.Last7Days, MoneyPeriodPreset.Last30Days, MoneyPeriodPreset.DefaultRecent, MoneyPeriodPreset.AllTime];
    private readonly HashSet<(MoneySourceGroup Group, bool Income)> openGroups = [];
    // A click during an automatic update waits for it, instead of being lost.
    private Action<LedgerBrowserState>? homeRequest;
    private MoneyPeriodPreset? wantedPeriod;
    private WeakReference<MoneyFlowSnapshot>? homeChartAttempt;
    private StatisticsPeriod homeChartPeriod;
    private bool customPeriod, customPeriodFailed;
    private string customFrom = "", customTo = "";
    private double busySince = -1;

    private bool Korean => text.LanguageCode != "en";

    // The recorder knows a change before the ledger is read again. Another ledger file, for example a backup, uses only what is saved beside it.
    private RetainerBook Retainers(LedgerBrowserState s) => preferences.IncludeRetainers ? KnownRetainers(s) : RetainerBook.Empty;
    private RetainerBook KnownRetainers(LedgerBrowserState s) => s.Purpose != LedgerPurpose.Character ? RetainerBook.Empty :
        capture.Status.Holdings is { } live && string.Equals(live.DatabasePath, s.Path, StringComparison.OrdinalIgnoreCase) ? live.Book : s.Retainers;


    private void DrawHome(LedgerBrowserState s)
    {
        if (s.Purpose == LedgerPurpose.Offline) DrawViewContext(s, false);
        s = WholePeriod(s);
        var f = ImGui.GetFontSize();
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(MathF.Round(f * .5f)));
        ImGui.BeginDisabled(s.Restore is not null);
        try
        {
            DrawHomePeriod(s);
            if (s.MoneyFlow is not { } money || s.Dashboard is null) { ImGui.TextDisabled(T(s.Busy ? TextKey.HomeLoading : TextKey.ViewNotLoaded)); if (!s.Busy) DrawReload(); return; }
            var wide = ImGui.GetContentRegionAvail().X > f * 48;
            DrawHomeSummary(s, money, wide);
            DrawHomeUnknown(money);
            if (money.Sources.Any(row => row.Income(true) != 0 || row.Expense(true) != 0) || money.UnresolvedIn != 0 || money.UnresolvedOut != 0)
            {
                DrawHomeSources(money, wide);
                DrawHomeChart(s, money);
            }
            else HomeEmptyPanel(T(money.LastBalance is null ? TextKey.HomeNoRecords : TextKey.HomeNoFlow));
            DrawHomeRecent(s);
        }
        finally { ImGui.EndDisabled(); ImGui.PopStyleVar(); }
        if (homeRequest is null && ReferenceEquals(browser.State, s))
            browser.RefreshMoneyDashboard(capture.Status.Recording, true, !ViewCanRefresh() || customPeriod);
    }

    private Action<LedgerBrowserState>? TakePageRequest(LedgerBrowserState s)
    {
        busySince = !s.Busy ? -1 : busySince < 0 ? ImGui.GetTime() : busySince;
        if (s.Busy) return null;
        wantedPeriod = null;
        var request = homeRequest; homeRequest = null;
        return s.Restore is null && s.Dashboard is not null ? request : null;
    }

    private void HomeOpen(Func<MoneyFlowSnapshot, HistoryFilter?> filter) => homeRequest = s =>
    { if (s.MoneyFlow is { } money && filter(money) is { } target) OpenRelatedHistory(s, target); };

    // Period -----------------------------------------------------------------------------------

    private void DrawHomePeriod(LedgerBrowserState s, Action? beside = null)
    {
        var chosen = wantedPeriod ?? s.MoneyPeriod ?? (s.UsesDefaultPeriod ? MoneyPeriodPreset.DefaultRecent : (MoneyPeriodPreset?)null);
        if (customPeriod) chosen = null;
        var gap = MathF.Round(ImGui.GetFontSize() * .3f); var compact = Compact;
        // A ledger of a character that is not played has no session to show.
        var near = browser.SessionStart(s) is null ? HomePeriods : SessionPeriods;
        if (!compact) for (var i = 0; i < near.Length; i++)
            if (Choice(MoneyPeriodLabel(near[i]), "HomePeriod" + near[i], chosen == near[i], first: i == 0)) ShowHomePeriod(near[i], s);
        var other = chosen is not { } period ? T(TextKey.CustomPeriod) : !compact && near.Contains(period) ? T(TextKey.OtherPeriod) : MoneyPeriodLabel(period);
        var room = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
        var width = Math.Min(room - ImGui.GetWindowPos().X, ImGui.CalcTextSize(other).X + ImGui.GetFrameHeight() + ImGui.GetStyle().FramePadding.X * 2);
        if (!compact && ImGui.GetItemRectMax().X + gap + width <= room) ImGui.SameLine(0, gap);
        var selected = compact || chosen is null || !near.Contains(chosen.Value);
        ImGui.SetNextItemWidth(width);
        if (selected) ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Accent);
        var open = GameThemeChrome.BeginCombo("###HomePeriodOther", other);
        if (selected) ImGui.PopStyleColor();
        if (open)
        {
            try
            {
                foreach (var item in compact ? near.Concat(OtherPeriods) : OtherPeriods)
                    if (ImGui.Selectable(MoneyPeriodLabel(item) + "###HomePeriod" + item, chosen == item)) ShowHomePeriod(item, s);
                if (ImGui.Selectable(T(TextKey.CustomPeriod) + "###HomePeriodCustom", chosen is null))
                {
                    customPeriod = true; customPeriodFailed = false;
                    customFrom = Local(s.Filter.Range.FromUtc.Year < 2000 ? DateTimeOffset.UtcNow : s.Filter.Range.FromUtc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    customTo = Local(s.Filter.Range.ToUtc.AddTicks(-1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
            }
            finally { ImGui.EndCombo(); }
        }
        else if (selected) ImGui.GetWindowDrawList().AddRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), Paint(LedgerColors.Accent with { W = .8f }), 3);
        beside?.Invoke();
        // A short automatic update should not make words come and go.
        var range = busySince >= 0 && ImGui.GetTime() - busySince > .6 ? T(TextKey.HomeLoading) : s.MoneyPeriod == MoneyPeriodPreset.ThisSession ? HomeTime(s.Filter.Range.FromUtc) + " ~" : HomeRange(s.Filter.Range);
        var length = ImGui.CalcTextSize(range).X;
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + length <= room)
        { ImGui.SameLine(); ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - length); ImGui.AlignTextToFramePadding(); }
        ImGui.TextDisabled(range);
        if (customPeriod) DrawCustomPeriod(s);
    }

    private void ShowHomePeriod(MoneyPeriodPreset period, LedgerBrowserState s)
    {
        customPeriod = false;
        var loading = wantedPeriod is not null;
        wantedPeriod = period;
        if (MoneyPeriods.Follows(period) && period != preferences.HomePeriod) SavePreferences(preferences with { HomePeriod = period });
        browser.SetStartPeriod(preferences.HomePeriod);
        // Another period replaces one that is still loading. An export or a backup is never interrupted.
        // The history keeps its conditions in another period. Home has none.
        void Show(HistoryFilter filter) { selectedActivity = 0; browser.SelectMoneyPeriod(period, page == "History" ? filter : null); }
        if (!s.Busy || loading) Show(s.Filter); else homeRequest = next => { wantedPeriod = period; Show(next.Filter); };
    }

    private void DrawCustomPeriod(LedgerBrowserState s)
    {
        var f = ImGui.GetFontSize();
        var width = Math.Min(f * 7, (ImGui.GetContentRegionAvail().X - f * 1.5f) / 2);
        ImGui.SetNextItemWidth(width); ImGui.InputText("###HomeFrom", ref customFrom, 10);
        ImGui.SameLine(); ImGui.TextUnformatted("~"); ImGui.SameLine();
        ImGui.SetNextItemWidth(width); ImGui.InputText("###HomeTo", ref customTo, 10);
        ViewSameLine(TextKey.HomeShowPeriod);
        if (Button(TextKey.HomeShowPeriod, "HomeShowPeriod"))
        {
            // Both days are included.
            var valid = Day(customFrom, out var first) & Day(customTo, out var last);
            customPeriodFailed = !valid || last < first || last.Year >= 9999;
            if (!customPeriodFailed)
            {
                HistoryRange range = new(MoneyPeriods.LocalBoundary(first, TimeZoneInfo.Local), MoneyPeriods.LocalBoundary(last.AddDays(1), TimeZoneInfo.Local));
                homeRequest = next => { customPeriod = false; selectedActivity = 0; browser.Refresh(page == "History" ? next.Filter with { Range = range } : new(range), useDefaultPeriod: false); };
            }
        }
        ViewSameLine(TextKey.HomeCancelPeriod);
        if (Button(TextKey.HomeCancelPeriod, "HomeCancelPeriod")) customPeriod = false;
        if (customPeriodFailed) ViewParagraph(T(TextKey.HomePeriodInvalid));

        static bool Day(string value, out DateTime day) =>
            DateTime.TryParseExact(value.Trim(), ["yyyy-M-d", "yyyy.M.d", "yyyy/M/d", "yyyyMMdd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out day) && day.Year >= 2000;
    }

    private static DateTimeOffset Local(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, TimeZoneInfo.Local);
    private string HomeDay(DateTimeOffset day, bool year) =>
        day.ToString(Korean ? (year ? "yyyy년 M월 d일" : "M월 d일") : year ? "MMM d, yyyy" : "MMM d", CultureInfo.InvariantCulture);

    private string HomeRange(HistoryRange range)
    {
        var from = Local(range.FromUtc); var to = Local(range.ToUtc.AddTicks(-1));
        var year = to.Year != DateTime.Now.Year || from.Year != to.Year;
        if (from.Year < 2000) return "~ " + HomeDay(to, to.Year != DateTime.Now.Year);
        if (from.Date == to.Date) return HomeDay(to, year);
        return HomeDay(from, year) + " ~ " + (Korean && from.Year == to.Year && from.Month == to.Month ? to.ToString("%d일", CultureInfo.InvariantCulture) : HomeDay(to, year));
    }

    private string HomeTime(DateTimeOffset at)
    {
        var local = Local(at); var days = (DateTime.Now.Date - local.Date).Days;
        var day = days == 0 ? T(TextKey.Today) : days == 1 ? T(TextKey.Yesterday) : HomeDay(local, local.Year != DateTime.Now.Year);
        return day + " " + local.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    // Drawing helpers ----------------------------------------------------------------------------

    private static void Word(Vector2 at, string value, Vector4 color, float size = 1) =>
        ImGui.GetWindowDrawList().AddText(ImGui.GetFont(), ImGui.GetFontSize() * size, Vector2.Round(at), Paint(color), value);
    private static float Wide(string value) => ImGui.CalcTextSize(value).X;
    private static string Fit(string value, float width)
    {
        if (Wide(value) <= width) return value;
        var length = value.Length;
        while (length > 1 && Wide(value[..length] + "...") > width) length--;
        // A number that lost its last digits looks like another number, so a cut never ends in one.
        if (value[..length].TrimEnd() is [.., (>= '0' and <= '9') or ',']) length = value[..length].TrimEnd("0123456789,.+- ".ToCharArray()).Length;
        return length <= 1 ? "" : value[..length].TrimEnd() + "...";
    }
    private static string Signed(long value) => value.ToString("+#,0;-#,0;0", CultureInfo.CurrentCulture);

    private static Vector2 HomePanel(Vector2 size)
    {
        var at = ImGui.GetCursorScreenPos(); var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(at, at + size, Paint(LedgerColors.Panel), 3);
        draw.AddRect(at, at + size, Paint(LedgerColors.Border), 3);
        return at;
    }

    private static bool HomeArea(string id, Vector2 at, Vector2 size)
    {
        ImGui.SetCursorScreenPos(at);
        var clicked = ImGui.InvisibleButton("###" + id, Vector2.Max(size, Vector2.One));
        if (!ImGui.IsItemHovered()) return clicked;
        ImGui.GetWindowDrawList().AddRectFilled(at, at + size, ImGui.GetColorU32(ImGuiCol.HeaderHovered), 2);
        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        return clicked;
    }

    private static void EndPanel(Vector2 at, Vector2 size) { ImGui.SetCursorScreenPos(at); ImGui.Dummy(size); }

    private bool HomeTitle(Vector2 at, float width, string title, string? link = null, string id = "", (Symbol Symbol, Vector4 Color) mark = default)
    {
        var f = ImGui.GetFontSize(); var clicked = false; var icon = mark.Symbol == Symbol.None ? 0 : IconWidth(width); var room = width - f * 1.6f - icon;
        if (link is not null)
        {
            var length = Wide(link + " >"); room -= length + f;
            clicked = HomeArea(id, at + new Vector2(width - length - f * 1.2f, f * .3f), new(length + f * .8f, f * 1.5f));
            Word(at + new Vector2(width - length - f * .8f, f * .55f), link + " >", LedgerColors.Accent);
        }
        if (icon > 0) Mark(at + new Vector2(f * .8f, f * .55f), mark);
        Word(at + new Vector2(f * .8f + icon, f * .55f), Fit(title, room), LedgerColors.Text);
        return clicked;
    }

    private static void HomeEmptyPanel(string value)
    {
        var f = ImGui.GetFontSize(); var width = ImGui.GetContentRegionAvail().X;
        var height = ImGui.CalcTextSize(value, false, width - f * 1.6f).Y + f * 1.8f;
        var at = HomePanel(new(width, height));
        ImGui.SetCursorScreenPos(at + new Vector2(f * .8f, f * .9f));
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width - f * 1.6f);
        ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Muted);
        ImGui.TextWrapped(value);
        ImGui.PopStyleColor(); ImGui.PopTextWrapPos();
        EndPanel(at, new(width, height));
    }

    // Balance and totals ---------------------------------------------------------------------------

    private void DrawHomeSummary(LedgerBrowserState s, MoneyFlowSnapshot money, bool wide)
    {
        var f = ImGui.GetFontSize(); var full = ImGui.GetContentRegionAvail().X; var pad = f * .8f;
        var known = money.BalanceCoverage == DomainCoverage.LastKnown && money.LastBalance is not null;
        var retainers = money.LastBalance is null ? RetainerBook.Empty : Retainers(s);
        var balance = (money.LastBalance + retainers.Gil)?.ToString("N0", CultureInfo.CurrentCulture) ?? T(TextKey.HomeBalanceNone);
        var net = money.ClassifiedNet(true);
        (string Label, string Value, Vector4 Color, Symbol Symbol)[] cells = [(T(TextKey.HomeIncome), money.Income(true).ToString("N0", CultureInfo.CurrentCulture), LedgerColors.Income, Symbol.Plus),
            (T(TextKey.HomeExpense), money.Expense(true).ToString("N0", CultureInfo.CurrentCulture), LedgerColors.Expense, Symbol.Minus), (T(TextKey.HomeNet), Signed(net), LedgerColors.Text, Symbol.Balance)];
        var left = wide ? full * .38f : pad; var each = (full - left - (wide ? 0 : pad)) / 3;
        var size = Math.Min(1.35f, cells.Min(cell => each * .92f / Math.Max(1, Wide(cell.Value))));
        var rows = !wide && size < .95f;
        var height = wide ? f * 4.6f : rows ? f * 9 : f * 7.6f;
        var at = HomePanel(new(full, height)); var draw = ImGui.GetWindowDrawList();
        var line = Paint(LedgerColors.Border);
        if (HomeArea("HomeBalance", at + Vector2.One, new((wide ? left - f * 1.2f : full) - 2, (wide ? height : f * 3.75f) - 2))) HomeOpen(m => m.History());
        // Before the first visit to a retainer the amount is smaller than what the player owns. Say so.
        var unseen = preferences.IncludeRetainers && s.Purpose == LedgerPurpose.Character && retainers.Retainers.Length == 0 && money.LastBalance is not null;
        if (ImGui.IsItemHovered() && money.BalanceAt is { } when) ImGui.SetTooltip(string.Join("\n", (string[])[
            .. retainers.Retainers.Length == 0 ? (string[])[] : [string.Format(CultureInfo.CurrentCulture, T(TextKey.HomeOwnGil), money.LastBalance),
                .. retainers.Retainers.Select(r => string.Format(CultureInfo.CurrentCulture, T(TextKey.HomeRetainerGil), r.Name, r.Gil, HomeTime(r.GilAt)))],
            string.Format(CultureInfo.CurrentCulture, T(retainers.Retainers.Length == 0 ? TextKey.HomeBalanceAt : TextKey.HomeBalanceOwnAt), HomeTime(when)),
            .. unseen ? [T(TextKey.WelcomeRetainers)] : (string[])[]]));
        var title = T(known || money.LastBalance is null ? TextKey.HomeBalance : TextKey.HomeBalanceOld);
        if (retainers.Retainers.Length > 0)
        {
            var part = title + " · " + string.Format(CultureInfo.CurrentCulture, T(TextKey.HomeWithRetainers), retainers.Gil);
            title = Wide(part) <= (wide ? left - f * 1.6f : full) - pad * 2 ? part : T(TextKey.HomeAllGil);
        }
        else if (unseen && Wide(title + " · " + T(TextKey.HomeNoRetainers)) <= (wide ? left - f * 1.6f : full) - pad * 2) title += " · " + T(TextKey.HomeNoRetainers);
        Word(at + new Vector2(pad, pad * .8f), title, LedgerColors.Muted);
        var coin = Roomy(full) ? MathF.Round(f * 2.1f) : 0; if (coin > 0) Picture(at + new Vector2(pad, pad + f * 1.15f), GilItem, 1.35f);
        Word(at + new Vector2(pad + coin, pad + f * 1.1f), balance, known ? LedgerColors.Text : LedgerColors.Muted, Math.Min(1.75f, ((wide ? left - f * 1.6f : full) - pad * 2 - coin) / Math.Max(1, Wide(balance))));
        if (wide) draw.AddLine(at + new Vector2(left - f * 1.2f, pad), at + new Vector2(left - f * 1.2f, height - pad), line);
        else draw.AddLine(at + new Vector2(pad, f * 3.75f), at + new Vector2(full - pad, f * 3.75f), line);
        var icon = cells.Max(cell => Wide(cell.Label)) + f * (IconRoom + .3f) <= (rows ? full * .4f : each) ? MathF.Round(f * IconRoom) : 0;
        for (var i = 0; i < cells.Length; i++)
        {
            var (label, value, color, symbol) = cells[i];
            if (rows)
            {
                var y = f * (4.2f + 1.5f * i);
                Total(i, at + new Vector2(pad * .5f, y - f * .2f), new(full - pad, f * 1.4f));
                if (icon > 0) Mark(at + new Vector2(pad, y), symbol, color);
                Word(at + new Vector2(pad + icon, y), label, LedgerColors.Muted); Word(at + new Vector2(full - pad - Wide(value), y), value, color);
                continue;
            }
            var x = left + each * i; var top = wide ? pad * .8f : f * 4.1f;
            Total(i, at + new Vector2(x - f * .4f, top - f * .2f), new(each - f * .2f, f * 3.1f));
            if (icon > 0) Mark(at + new Vector2(x, top), symbol, color);
            Word(at + new Vector2(x + icon, top), label, LedgerColors.Muted); Word(at + new Vector2(x, top + f * 1.35f), value, color, size);
        }
        EndPanel(at, new(full, height));

        // Income and expense open the records that they add up. The difference has none of its own.
        void Total(int index, Vector2 from, Vector2 area)
        {
            if (index < 2 && (index == 0 ? money.Income(true) : money.Expense(true)) != 0)
            { if (HomeArea(index == 0 ? "HomeIncome" : "HomeExpense", from, area)) HomeOpen(m => m.History(index == 0)); }
            else { ImGui.SetCursorScreenPos(from); ImGui.Dummy(area); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.HomeTotalsNotice));
        }
    }

    // Changes without a known source are never folded into the totals, so they get their own line.
    private void DrawHomeUnknown(MoneyFlowSnapshot money)
    {
        var unknown = money.UnresolvedIn != 0 || money.UnresolvedOut != 0;
        if (!unknown && money.OpenGaps == 0) return;
        var f = ImGui.GetFontSize(); var full = ImGui.GetContentRegionAvail().X; var pad = f * .8f;
        var parts = new List<(string Text, Vector4 Color, Symbol Symbol)>(3); var icon = IconWidth(full);
        if (unknown)
        {
            parts.Add((T(TextKey.HomeUnknown), LedgerColors.Text, Symbol.Unknown));
            parts.Add((string.Join("   ", new[] { money.UnresolvedIn, -money.UnresolvedOut }.Where(v => v != 0).Select(Signed)), LedgerColors.Muted, Symbol.None));
        }
        if (money.OpenGaps > 0) parts.Add((string.Format(CultureInfo.CurrentCulture, T(TextKey.HomeGaps), money.OpenGaps), LedgerColors.Muted, Symbol.Warning));
        float Icon(int part) => parts[part].Symbol == Symbol.None ? 0 : icon;
        var more = full > f * 34 ? T(TextKey.HomeOpenHistory) + " >" : ">";
        var room = full - pad * 2 - Wide(more) - f; var x = 0f; var y = 0; var places = new Vector2[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0 && x + Icon(i) + Wide(parts[i].Text) > room) { x = 0; y++; }
            places[i] = new(x, y); x += Icon(i) + Wide(parts[i].Text) + f * .9f;
        }
        var height = f * (1.9f + 1.4f * y); var at = ImGui.GetCursorScreenPos(); var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(at, at + new Vector2(full, height), Paint(LedgerColors.Accent with { W = .09f }), 3);
        if (HomeArea("HomeUnknown", at, new(full, height))) HomeOpen(m => m.UnresolvedIn != 0 || m.UnresolvedOut != 0 ? m.UnresolvedHistory() : m.Records().Gaps);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(string.Join("\n", (string[])[.. unknown ? [T(TextKey.HomeUnknownNotice)] : (string[])[], .. money.OpenGaps > 0 ? [T(TextKey.HomeGapNotice)] : (string[])[]]));
        draw.AddRectFilled(at, at + new Vector2(3, height), Paint(LedgerColors.Accent), 1);
        for (var i = 0; i < parts.Count; i++)
        {
            var from = at + new Vector2(pad + places[i].X, f * (.45f + 1.4f * places[i].Y)); if (Icon(i) > 0) Mark(from, parts[i].Symbol, LedgerColors.Accent);
            Word(from + new Vector2(Icon(i), 0), Fit(parts[i].Text, room - Icon(i)), parts[i].Color);
        }
        Word(at + new Vector2(full - Wide(more) - pad, (height - f) / 2), more, LedgerColors.Accent);
        EndPanel(at, new(full, height));
    }

    // Sources ------------------------------------------------------------------------------------------

    private readonly record struct HomeSource(MoneySourceRow Row, long Gil, bool Member);

    private void DrawHomeSources(MoneyFlowSnapshot money, bool wide)
    {
        var f = ImGui.GetFontSize(); var count = ImGui.GetWindowHeight() > f * 52 ? 5 : 3;
        var income = HomeRows(money, true, count, out var moreIncome); var expense = HomeRows(money, false, count, out var moreExpense);
        var full = ImGui.GetContentRegionAvail().X; var gap = ImGui.GetStyle().ItemSpacing.X; var half = MathF.Floor((full - gap) / 2);
        float Tall(List<HomeSource> rows) => f * (rows.Count == 0 ? 4.1f : 2.3f + rows.Sum(row => (row.Member ? 1.5f : 1.75f) + (Tight(rows, wide ? half : full) ? 1.25f : 0)));
        var tall = Math.Max(Tall(income), Tall(expense)); var at = ImGui.GetCursorPos();
        DrawHomeSourcePanel(money, income, moreIncome, true, new(wide ? half : full, wide ? tall : Tall(income)));
        if (wide) ImGui.SetCursorPos(at + new Vector2(half + gap, 0));
        DrawHomeSourcePanel(money, expense, moreExpense, false, new(wide ? full - half - gap : full, wide ? tall : Tall(expense)));
    }

    private List<HomeSource> HomeRows(MoneyFlowSnapshot money, bool income, int count, out int more)
    {
        long Gil(MoneySourceRow row) => income ? row.Income(true) : row.Expense(true);
        var sources = money.GroupedSources().Where(row => Gil(row) > 0).OrderByDescending(Gil).ThenBy(row => row.Cause).ToArray();
        more = Math.Max(0, sources.Length - count);
        var rows = new List<HomeSource>();
        foreach (var row in sources.Take(count))
        {
            rows.Add(new(row, Gil(row), false));
            if (row.Group is { } group && openGroups.Contains((group, income)))
                rows.AddRange(money.Sources.Where(member => MoneySourceGroups.Of(member.Cause) == group && Gil(member) > 0).OrderByDescending(Gil).Select(member => new HomeSource(member, Gil(member), true)));
        }
        return rows;
    }

    // A long name and a long amount do not always fit in one line. The amount then goes below the name.
    private bool Tight(List<HomeSource> rows, float width)
    {
        var f = ImGui.GetFontSize(); var sign = rows.Any(row => row.Row.Group is not null) ? f * 1.1f : 0;
        return rows.Any(row => Wide(Source(row.Row.Cause, row.Row.Group)) + Wide(Num(row.Gil)) + (row.Member ? f * .7f : 0) > width - sign - IconWidth(width) - f * 5);
    }

    private void DrawHomeSourcePanel(MoneyFlowSnapshot money, List<HomeSource> rows, int more, bool income, Vector2 size)
    {
        var f = ImGui.GetFontSize(); var pad = f * .8f; var side = income ? "Income" : "Expense"; var at = HomePanel(size); var draw = ImGui.GetWindowDrawList();
        if (HomeTitle(at, size.X, T(income ? TextKey.HomeTopIncome : TextKey.HomeTopExpense),
            more > 0 ? string.Format(CultureInfo.CurrentCulture, T(TextKey.HomeMoreSources), more) : null, "HomeMore" + side, income ? (Symbol.Plus, LedgerColors.Income) : (Symbol.Minus, LedgerColors.Expense))) { sourcesByExpense = !income; GoTo("Sources"); }
        if (rows.Count == 0) Word(at + new Vector2(pad, f * 2.2f), Fit(T(income ? TextKey.HomeNoIncome : TextKey.HomeNoExpense), size.X - pad * 2), LedgerColors.Muted);
        var total = income ? money.Income(true) : money.Expense(true); var y = at.Y + f * 2.1f;
        // Names start at the same edge, with or without the sign that opens a group.
        var sign = rows.Any(row => row.Row.Group is not null) ? f * 1.1f : 0; var below = Tight(rows, size.X) ? f * 1.25f : 0; var icon = IconWidth(size.X);
        foreach (var (row, gil, member) in rows)
        {
            var height = f * (member ? 1.5f : 1.75f) + below; var id = side + (row.Group is { } own ? own.ToString() : row.Cause.ToString());
            var clicked = HomeArea("HomeSource" + id, new(at.X + pad + sign - f * .3f, y - f * .2f), new(size.X - pad * 2 - sign + f * .6f, height - f * .05f));
            if (clicked) HomeOpen(m => row.Group is { } wanted ? m.History(wanted) : m.History(row.Cause));
            if (row.Group is { } group)
            {
                var open = openGroups.Contains((group, income));
                if (HomeArea("HomeGroup" + id, new(at.X + pad - f * .45f, y - f * .2f), new(f * 1.2f, height - below - f * .05f)) && !(open ? openGroups.Remove((group, income)) : openGroups.Add((group, income)))) { }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(open ? TextKey.HomeGroupClose : TextKey.HomeGroupOpen));
                var middle = new Vector2(at.X + pad + f * .15f, y + f * .5f); var r = f * .27f;
                if (open) draw.AddTriangleFilled(middle + new Vector2(-r, -r * .6f), middle + new Vector2(r, -r * .6f), middle + new Vector2(0, r * .8f), Paint(LedgerColors.Muted));
                else draw.AddTriangleFilled(middle + new Vector2(-r * .6f, -r), middle + new Vector2(r * .8f, 0), middle + new Vector2(-r * .6f, r), Paint(LedgerColors.Muted));
            }
            var right = at.X + size.X - pad; var share = total > 0 ? (float)((decimal)gil / total) : 0;
            var percent = share is > 0 and < .01f ? "<1%" : share.ToString("0%", CultureInfo.InvariantCulture);
            var amount = gil.ToString("N0", CultureInfo.CurrentCulture); var x = at.X + pad + sign + (member ? f * .7f : 0);
            var amountX = right - f * 2.9f - Wide(amount); var color = member ? LedgerColors.Muted : LedgerColors.Text;
            if (icon > 0) { Mark(new(x, y), LedgerSymbols.Of(row.Cause, row.Group)); x += icon; }
            Word(new(x, y), Fit(Source(row.Cause, row.Group), below > 0 ? right - x : amountX - x - f * .5f), color); Word(new(amountX, y + below), amount, color);
            Word(new(right - Wide(percent), y + below), percent, LedgerColors.Muted);
            if (!member)
            {
                var bar = new Vector2(at.X + pad + sign, y + below + f * 1.2f); var width = right - bar.X;
                draw.AddRectFilled(bar, bar + new Vector2(width, 3), Paint(LedgerColors.Border), 1);
                draw.AddRectFilled(bar, bar + new Vector2(Math.Max(2, width * share), 3), Paint(income ? LedgerColors.Income : LedgerColors.Expense), 1);
            }
            y += height;
        }
        EndPanel(at, size);
    }

    // Chart ----------------------------------------------------------------------------------------------

    private void DrawHomeChart(LedgerBrowserState s, MoneyFlowSnapshot money)
    {
        var days = (money.Range.ToUtc - money.Range.FromUtc).TotalDays;
        if (days <= 1.05) return; // One column would only repeat the totals above.
        var period = days <= 62 ? StatisticsPeriod.Day : days <= 400 ? StatisticsPeriod.Week : StatisticsPeriod.Month;
        var trend = LoadTrend(s, money, period);
        var f = ImGui.GetFontSize(); var size = new Vector2(ImGui.GetContentRegionAvail().X, f * 9.6f); var at = HomePanel(size); var draw = ImGui.GetWindowDrawList();
        if (HomeTitle(at, size.X, T(period switch { StatisticsPeriod.Day => TextKey.HomeChartDay, StatisticsPeriod.Week => TextKey.HomeChartWeek, _ => TextKey.HomeChartMonth }), T(TextKey.HomeChartMore), "HomeChartMore", (Symbol.Line, LedgerColors.Muted))) GoTo("Sources");
        if (trend is null)
        {
            Word(at + new Vector2(f * .8f, f * 2.2f), T(s.Busy || !ReferenceEquals(browser.State, s) ? TextKey.HomeLoading : TextKey.ViewNotLoaded), LedgerColors.Muted);
            EndPanel(at, size); return;
        }
        if (DrawFlowBars("HomeChart", trend.Points[LeadingEmpty(trend.Points, period)..], at + new Vector2(f * .8f - 8, f * 1.8f), new(size.X - f * 1.6f + 16, size.Y - f * 2.1f)) is { HasEvidence: true } point)
            homeRequest = next => { if (next.MoneyTrend?.Points.FirstOrDefault(p => p.FromUtc == point.FromUtc) is { HasEvidence: true } shown) OpenRelatedHistory(next, next.MoneyTrend.History(shown)); };
        EndPanel(at, size);
    }

    private MoneyTrendSnapshot? LoadTrend(LedgerBrowserState s, MoneyFlowSnapshot money, StatisticsPeriod period)
    {
        if (s.MoneyTrend is { } loaded && loaded.Matches(money) && loaded.Period == period) return loaded;
        if (!s.Busy && s.Restore is null && (homeChartAttempt?.TryGetTarget(out var tried) != true || !ReferenceEquals(tried, money) || homeChartPeriod != period) &&
            browser.TryLoadMoneyTrend(money, period)) { homeChartAttempt = new(money); homeChartPeriod = period; }
        return null;
    }

    // A long period usually starts before the first record. The chart starts at the records.
    private static int LeadingEmpty(ImmutableArray<MoneyTrendPoint> points, StatisticsPeriod period)
    {
        var skip = 0;
        if (period != StatisticsPeriod.Day || points.Length > 62) while (skip < points.Length - 8 && !points[skip].HasEvidence) skip++;
        return skip;
    }

    /// <summary>Income above the line and expense below it, one column for each interval. Returns the pressed one.</summary>
    private MoneyTrendPoint? DrawFlowBars(string id, ImmutableArray<MoneyTrendPoint> points, Vector2 origin, Vector2 area, bool unknown = false)
    {
        var f = ImGui.GetFontSize(); var draw = ImGui.GetWindowDrawList();
        ImGui.SetCursorScreenPos(origin); var clicked = ImGui.InvisibleButton("###" + id, Vector2.Max(area, Vector2.One));
        var (rise, fall) = unknown ? (LedgerColors.Muted, LedgerColors.Muted) : (LedgerColors.Income, LedgerColors.Expense);
        var plot = new CalendarPlot(origin, area, f); var stride = plot.Width / points.Length;
        long up = Math.Max(1, points.Max(p => p.Amounts.Income(true))), down = points.Max(p => p.Amounts.Expense(true));
        var unit = plot.Height / ((float)up + down); var zero = plot.Top + up * unit;
        var mouse = ImGui.GetMousePos(); var index = ImGui.IsItemHovered() && plot.InDataArea(mouse.Y) ? plot.Column(mouse.X, points.Length) : -1;
        plot.Axis(points, static p => p.FromLocal, points[^1].ToLocal, equalSlots: true);
        if (index >= 0) plot.Highlight(plot.Left + index * stride, plot.Left + (index + 1) * stride);
        draw.AddLine(new(plot.Left, zero), new(plot.Right, zero), Paint(LedgerColors.Muted with { W = .55f }));
        for (var i = 0; i < points.Length; i++)
        {
            var middle = plot.Left + (i + .5f) * stride; var half = Math.Clamp(stride * .3f, 1, f * 1.4f);
            var gained = points[i].Amounts.Income(true); var spent = points[i].Amounts.Expense(true);
            if (gained > 0) draw.AddRectFilled(Vector2.Round(new(middle - half, zero - Math.Max(2, gained * unit))), Vector2.Round(new(middle + half, zero)), Paint(rise), 1);
            if (spent > 0) draw.AddRectFilled(Vector2.Round(new(middle - half, zero + 1)), Vector2.Round(new(middle + half, zero + 1 + Math.Max(2, spent * unit))), Paint(fall), 1);
            if (gained == 0 && spent == 0 && points[i].HasEvidence) draw.AddCircleFilled(new(middle, zero), Math.Clamp(stride * .2f, 1.5f, 3), Paint(LedgerColors.Muted));
        }
        if (index < 0) return null;
        {
            var point = points[index];
            var name = HomeRange(new(point.FromUtc, point.ToUtc));
            ImGui.BeginTooltip();
            ImGui.TextUnformatted(name);
            if (unknown) ImGui.TextDisabled($"{T(TextKey.HomeUnknown)} +{point.Amounts.Income(true):N0} / -{point.Amounts.Expense(true):N0}");
            else
            {
                ImGui.TextColored(LedgerColors.Income, $"{T(TextKey.HomeIncome)} {point.Amounts.Income(true):N0}");
                ImGui.TextColored(LedgerColors.Expense, $"{T(TextKey.HomeExpense)} {point.Amounts.Expense(true):N0}");
            }
            if (point.HasUnresolvedGil()) ImGui.TextDisabled($"{T(TextKey.HomeUnknown)} +{point.UnresolvedIn:N0} / -{point.UnresolvedOut:N0}");
            if (!point.HasEvidence) ImGui.TextDisabled(T(TextKey.HomeNoRecordsDay));
            ImGui.EndTooltip();
            return clicked ? point : null;
        }
    }

    // Recent -----------------------------------------------------------------------------------------------

    private static long? GilChange(LedgerActivity row)
    {
        foreach (var amount in row.Amounts) if (amount.Asset == new AssetKey(AssetNamespace.Item, 1)) return amount.Change;
        return null;
    }

    private string HomeKind(LedgerActivity row, bool gil)
    {
        if (gil && OnlyItemsKnown(row)) return T(TextKey.HomeUnknownSource);
        if (row.Cause == FlowCause.Unspecified && BesideItems(row) is { Length: > 1 } gains && MoneySourceGroups.Of(gains) == MoneySourceGroup.Duty) return T(TextKey.DutyIncome);
        return row.Cause == FlowCause.Unspecified && (row.Causes.IsDefaultOrEmpty || row.Causes.Length == 1) && gil ? T(TextKey.HomeUnknownSource) : ActivityKind(row);
    }

    // Moving own things says nothing about earning or spending. The history shows it.
    private static bool Moved(LedgerActivity row) => OwnMove(row) || row.Storage is not null || row.Cause is FlowCause.RetainerItem or FlowCause.SaddlebagItem or FlowCause.MarketListing;

    private void DrawReload()
    {
        ViewSameLine(TextKey.ViewReload);
        if (Button(TextKey.ViewReload, "ViewReload")) browser.Refresh();
    }

    private void DrawHomeRecent(LedgerBrowserState s)
    {
        var f = ImGui.GetFontSize(); var full = ImGui.GetContentRegionAvail().X; var pad = f * .8f; const float Step = 1.6f;
        // Tall windows show more rows. The page does not get longer than the window because of this list.
        var room = (int)((ImGui.GetWindowHeight() - ImGui.GetCursorPosY() - f * 2.7f) / (f * Step));
        var rows = s.Activities.IsDefault ? [] : Folded(s, [.. s.Activities.Where(row => Listable(row, s.Filter) && !Moved(row))]).Take(Math.Clamp(room, 4, 12)).ToArray();
        // Many job changes in a row can fill the first part. The next part is then read as well.
        if (rows.Length < 4 && !s.Busy && s.Error is null && homeRequest is null && s.ActivitiesPage?.Next is not null && s.Activities.Length < LedgerBrowser.MaximumHistoryRows && ReferenceEquals(browser.State, s)) browser.NextActivities();
        var size = new Vector2(full, f * (rows.Length == 0 ? 4 : 2.4f + Step * rows.Length)); var at = HomePanel(size);
        if (HomeTitle(at, full, T(TextKey.HomeRecent), T(TextKey.HomeAll), "HomeAll", (Symbol.Clock, LedgerColors.Muted))) GoTo("History");
        if (rows.Length == 0) Word(at + new Vector2(pad, f * 2.2f), Fit(T(TextKey.HomeNoRecent), full - pad * 2), LedgerColors.Muted);
        // An older day takes the room of the name in the narrowest window. Its date is then enough, and the history has the time.
        var tight = full < f * 22; var today = DateTime.Now.Date;
        var times = rows.Select(entry => tight && Local(entry.Row.ObservedAt).Date is var day && day != today ? HomeDay(day, day.Year != today.Year) : HomeTime(entry.Row.ObservedAt)).ToArray(); var timeWidth = times.Length == 0 ? 0 : times.Max(Wide) + f;
        RecordLine[] lines = [.. rows.Select(entry => new RecordLine(entry.Row, default, entry.Run))]; var columns = Columns(s, lines, full - pad * 2, 0, timeWidth);
        for (var i = 0; i < rows.Length; i++)
        {
            var (row, run) = rows[i]; var y = at.Y + f * (2.1f + Step * i);
            if (HomeArea("HomeRecent" + i, new(at.X + f * .4f, y - f * .25f), new(full - f * .8f, f * (Step - .05f))))
                homeRequest = next =>
                {
                    if (!next.Activities.Any(item => item.RootCommit == row.RootCommit)) return;
                    if (run is not null) { rawHistory = advancedHistory = false; selectedActivity = 0; findRun = KeyOf(run); openRuns.Add(KeyOf(run)); findSelected = true; GoTo("History"); return; }
                    rawHistory = advancedHistory = false; findSelected = true; selectedActivity = row.RootCommit; browser.ExpandActivity(row.RootCommit); GoTo("History");
                };
            if (run is not null) DrawRun(s, run, null, new(at.X + pad, y), full - pad * 2, times[i], columns);
            else DrawChange(s, row, new(at.X + pad, y), full - pad * 2, times[i], columns, LinePlace(s, lines[i]));
        }
        EndPanel(at, size);
    }
}
