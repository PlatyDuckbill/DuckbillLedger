using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

// The history page: what changed, day by day, and the detail of one change.
// The complete stored records, their numbers and their conditions stay in the advanced view.
internal sealed partial class MainWindow
{
    private enum RecordKind { All, Gil, Income, Expense, Unknown }
    private readonly record struct RecordLine(LedgerActivity? Row, DateTime Day, DutyRun? Run = null, bool Inside = false, ActivityAmount? Only = null, int Part = 0);
    private bool advancedHistory, findSelected;
    private float recordsScroll;
    private string nameSearch = "";
    private string? shownSearch;
    private ImmutableArray<LedgerActivity> recordLinesOf;
    private bool recordLinesAll, recordLinesHide;
    private List<RecordLine> recordLines = [];

    private void DrawHistoryPage(LedgerBrowserState s)
    {
        if (!advancedHistory) { DrawRecords(s); return; }
        if (Button(TextKey.RecordsSimple, "RecordsSimple")) { advancedHistory = false; CloseOriginalLookup(); }
        DrawPageTools(s, period: true);
        DrawHistory(s);
    }

    private void DrawRecords(LedgerBrowserState s)
    {
        if (s.Purpose == LedgerPurpose.Offline) DrawViewContext(s, false);
        TakePageRequest(s)?.Invoke(s);
        var f = ImGui.GetFontSize();
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(MathF.Round(f * .5f)));
        ImGui.BeginDisabled(s.Restore is not null);
        try
        {
            var row = ChosenRecord(s);
            var wide = ImGui.GetContentRegionAvail().X >= f * 54;
            // A narrow window shows one of the two. The list keeps its place behind the detail.
            if (!wide && row is not null)
            {
                if (Button(TextKey.RecordsBack, "RecordsBack")) { selectedActivity = 0; return; }
                DrawRecordDetail(s, row, new(ImGui.GetContentRegionAvail().X, Math.Max(f * 8, ImGui.GetContentRegionAvail().Y - 2)), false);
                return;
            }
            DrawRecordConditions(s);
            if (s.Dashboard is null || s.ActivitiesPage is null)
            { ImGui.TextDisabled(T(s.Busy ? TextKey.HomeLoading : s.ViewError is null ? TextKey.ViewNotLoaded : TextKey.ViewFailed)); if (s.ViewError is { } error && ImGui.IsItemHovered()) ImGui.SetTooltip(error); if (!s.Busy) DrawReload(); return; }
            var room = ImGui.GetContentRegionAvail(); var height = Math.Max(f * 8, room.Y - 2); var gap = ImGui.GetStyle().ItemSpacing.X;
            // The list has the whole width until a record is chosen.
            var list = row is not null ? MathF.Floor((room.X - gap) * .58f) : room.X;
            DrawRecordList(s, new(list, height));
            if (row is not null) { ImGui.SameLine(0, gap); DrawRecordDetail(s, row, new(room.X - list - gap, height), true); }
        }
        finally { ImGui.EndDisabled(); ImGui.PopStyleVar(); }
        // New records appear by themselves, but never move a list that is being read.
        if (homeRequest is null && Follows(s) && !Reading(s) && !customPeriod && ReferenceEquals(browser.State, s) && ViewCanRefresh()) browser.RefreshLiveView(capture.Status.Recording);
    }

    private static bool Follows(LedgerBrowserState s) => s.UsesDefaultPeriod || s.MoneyPeriod is { } period && MoneyPeriods.Follows(period);
    // A chosen record that the conditions no longer show is not being read.
    private LedgerActivity? ChosenRecord(LedgerBrowserState s) => selectedActivity == 0 || s.Activities.IsDefault ? null : s.Activities.FirstOrDefault(item => item.RootCommit == selectedActivity);
    private bool Reading(LedgerBrowserState s) => ChosenRecord(s) is not null || recordsScroll > 0 || s.ActivityHistoryOffset > 0 || s.Activities.Length > 200 && RecordLines(s).Count > 60;

    // Conditions ---------------------------------------------------------------------------------------

    private void ShowRecords(Func<LedgerBrowserState, HistoryFilter?> filter) => homeRequest = s =>
    {
        if (filter(s) is not { } target || !browser.TryShowHistory(s, target)) return;
        customPeriod = false; selectedActivity = 0;
        openConditions = false; // In a small window the list comes back with the chosen condition.
    };

    private static RecordKind? KindOf(HistoryFilter filter) => filter switch
    {
        { StatisticsFlow: not null } or { QuantityRecordsOnly: true } or { GapsOnly: true } or { Confidence: not null } or { Cause: not null } => null,
        { UnresolvedMoneyOnly: true } => RecordKind.Unknown,
        { MoneyScope: MoneyHistoryScope.Income } => RecordKind.Income,
        { MoneyScope: MoneyHistoryScope.Expense } => RecordKind.Expense,
        { MoneyScope: MoneyHistoryScope.WalletEvidence } => RecordKind.Gil,
        { MoneyScope: null, ItemId: null, ExactAsset: null, Domain: null } => RecordKind.All,
        _ => null
    };

    private static HistoryFilter? KindFilter(LedgerBrowserState s, RecordKind kind) =>
        (kind == RecordKind.All ? new(s.Filter.Range) : s.MoneyFlow is not { } money ? null : kind switch
        {
            RecordKind.Gil => money.History(), RecordKind.Income => money.History(true),
            RecordKind.Expense => money.History(false), _ => money.UnresolvedHistory()
        })is { } filter ? Keep(filter, s) : null;

    // Another kind or source keeps the searched name and the order.
    private static HistoryFilter Keep(HistoryFilter filter, LedgerBrowserState s) => filter with { Named = s.Filter.Named, Largest = s.Filter.Largest };

    private static bool SimpleSource(HistoryFilter filter) => filter is { Cause: not null, MoneyScope: MoneyHistoryScope.SourceWithEstimates or MoneyHistoryScope.ConfirmedSource,
        StatisticsFlow: null, QuantityRecordsOnly: false, GapsOnly: false, Confidence: null };

    private void DrawRecordConditions(LedgerBrowserState s)
    {
        var f = ImGui.GetFontSize();
        if (s.HistoryReturn is { } back)
        {
            var label = back.PeriodComparison is not null ? TextKey.ReturnComparison : back.Origin switch
            {
                HistoryOrigin.Assets => TextKey.ReturnAssets, HistoryOrigin.Locations => TextKey.ReturnLocations,
                HistoryOrigin.FinancialStatistics => TextKey.ReturnFinancialStatistics, HistoryOrigin.QuantityStatistics => TextKey.ReturnQuantityStatistics,
                _ => ReturnLabel
            };
            if (Button(label, "ReturnHistory"))
                homeRequest = next => { if (next.HistoryReturn is { } to && browser.TryReturnFromHistory(next)) { returningHistory = new(to.Dashboard); returningOrigin = to.Origin; } };
        }
        var kind = KindOf(s.Filter); var first = true; var compact = Compact; var toggled = false;
        DrawHomePeriod(s, compact ? () => toggled = DrawConditionToggle(s, kind) : null);
        // A small window is for the list. Its conditions are behind one button.
        if (toggled) openConditions = !openConditions;
        if (compact && !openConditions) { DrawNewRecordsButton(s); return; }
        foreach (var (item, label) in new[] { (RecordKind.All, TextKey.Any), (RecordKind.Gil, TextKey.RecordKindGil), (RecordKind.Income, TextKey.HomeIncome), (RecordKind.Expense, TextKey.HomeExpense), (RecordKind.Unknown, TextKey.HomeUnknownSource) })
        {
            if (Choice(T(label), "RecordKind" + item, kind == item, first)) ShowRecords(next => KindFilter(next, item));
            first = false;
        }
        DrawRecordSources(s);
        DrawRecordSearch(s);
        if (s.Filter.ExactAsset is null || s.Filter.ExactAsset == new AssetKey(AssetNamespace.Item, 1))
        {
            PlaceNext(Wide(T(TextKey.RecordsLargest)) + ImGui.GetStyle().FramePadding.X * 2);
            if (Choice(T(TextKey.RecordsLargest), "RecordsLargest", s.Filter.Largest, first: true)) ShowRecords(next => { recordsScroll = 0; toTop = true; return next.Filter with { Largest = !next.Filter.Largest }; });
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(string.Format(CultureInfo.CurrentCulture, T(TextKey.RecordsLargestNotice), 200));
        }
        if (CanHideMoves(s.Filter))
        {
            PlaceNext(Wide(T(TextKey.RecordsHideMoves)) + ImGui.GetStyle().FramePadding.X * 2);
            if (Choice(T(TextKey.RecordsHideMoves), "RecordsHideMoves", preferences.HideMoves, first: true))
                homeRequest = _ => { SavePreferences(preferences with { HideMoves = !preferences.HideMoves }); selectedActivity = 0; recordsScroll = 0; toTop = true; };
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.RecordsHideMovesNotice));
        }
        if (preferences.ShowOriginals)
        {
            PlaceNext(Wide(T(TextKey.RecordsAdvanced)) + ImGui.GetStyle().FramePadding.X * 2);
            // The advanced view has its own list of large amounts, and is always sorted by date.
            if (Button(TextKey.RecordsAdvanced, "RecordsAdvanced")) { advancedHistory = true; if (s.Filter.Largest) ShowRecords(next => next.Filter with { Largest = false }); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.RecordsAdvancedNotice));
        }
        DrawNewRecordsButton(s);
        if (kind is not null || SimpleSource(s.Filter)) return;
        // Conditions that another page chose. They are named, and can be left with one press.
        var conditions = FilterConditions(s);
        ViewParagraph(T(TextKey.ActiveFilters) + ": " + string.Join(" · ", conditions));
        PlaceNext(Wide(T(TextKey.RecordsClear)) + ImGui.GetStyle().FramePadding.X * 2);
        if (Button(TextKey.RecordsClear, "RecordsClear")) ShowRecords(next => new(next.Filter.Range) { Named = next.Filter.Named });
    }

    private void DrawNewRecordsButton(LedgerBrowserState s)
    {
        if (!Follows(s) || !Reading(s) && s.HistoryReturn is null || !browser.MoneyDashboardStatus(capture.Status.Recording).PendingSavedChanges) return;
        PlaceNext(Wide(T(TextKey.RecordsNew)) + ImGui.GetStyle().FramePadding.X * 2);
        if (Button(TextKey.RecordsNew, "RecordsNew")) ShowRecords(next => { recordsScroll = 0; toTop = true; return next.Filter; });
    }

    private bool openConditions, toTop;

    /// <summary>A window with room for only a few words in a line. Conditions then take less space.</summary>
    private static bool Compact => ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X < ImGui.GetFontSize() * 24;

    // The closed button names the conditions, so a short list is never a surprise.
    private bool DrawConditionToggle(LedgerBrowserState s, RecordKind? kind)
    {
        var active = new List<string>();
        if (SimpleSource(s.Filter)) active.Add(Source(s.Filter.Cause!.Value, s.Filter.Group));
        else if (kind is not RecordKind.All) active.Add(kind switch { RecordKind.Gil => T(TextKey.RecordKindGil), RecordKind.Income => T(TextKey.HomeIncome), RecordKind.Expense => T(TextKey.HomeExpense), RecordKind.Unknown => T(TextKey.HomeUnknownSource), _ => string.Join(" · ", FilterConditions(s)) });
        if (s.Filter.Named is { } named && kind is not null) active.Add(named.Text);
        if (s.Filter.Largest) active.Add(T(TextKey.RecordsLargest));
        if (preferences.HideMoves && CanHideMoves(s.Filter)) active.Add(T(TextKey.RecordsHideMoves));
        var name = active.Count == 0 || openConditions ? T(TextKey.RecordConditions) : string.Join(" · ", active);
        name = Fit(name, ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X - ImGui.GetStyle().FramePadding.X * 2);
        PlaceNext(Wide(name) + ImGui.GetStyle().FramePadding.X * 2);
        var pressed = Choice(name, "RecordConditions", openConditions || active.Count > 0, first: true);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.RecordConditions));
        return pressed;
    }

    // Keeps the next control on this line while it fits.
    private static void PlaceNext(float width)
    {
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + width <= ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X) ImGui.SameLine();
    }

    private void DrawRecordSources(LedgerBrowserState s)
    {
        var f = ImGui.GetFontSize(); var chosen = s.Filter.Cause;
        var preview = chosen is { } cause ? Source(cause, s.Filter.Group) : T(TextKey.RecordAnySource);
        var width = Math.Min(ImGui.GetContentRegionAvail().X, Math.Max(f * 9, Wide(preview) + ImGui.GetFrameHeight() + ImGui.GetStyle().FramePadding.X * 2));
        PlaceNext(width); ImGui.SetNextItemWidth(width);
        if (chosen is not null) ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Accent);
        var open = GameThemeChrome.BeginCombo("###RecordSource", preview);
        if (chosen is not null) ImGui.PopStyleColor();
        if (!open) return;
        try
        {
            if (ImGui.Selectable(T(TextKey.RecordAnySource) + "###RecordSourceAny", chosen is null)) ShowRecords(next => KindFilter(next, RecordKind.All));
            if (s.MoneyFlow is not { } money) return;
            static long Size(MoneySourceRow row) => Math.Max(row.Income(true), row.Expense(true));
            void Item(MoneySourceRow row, bool member)
            {
                var name = (member ? "    " : "") + Source(row.Cause, row.Group);
                if (ImGui.Selectable($"{name}###RecordSource{(row.Group is { } own ? own.ToString() : row.Cause.ToString())}", chosen == row.Cause && s.Filter.Group == row.Group))
                    ShowRecords(next => next.MoneyFlow is { } flow ? (row.Group is { } group ? flow.History(group) : flow.History(row.Cause)) is var target ? Keep(target, next) : null : null);
            }
            foreach (var row in money.GroupedSources().Where(row => Size(row) > 0).OrderByDescending(Size).ThenBy(row => row.Cause))
            {
                Item(row, false);
                if (row.Group is { } group) foreach (var member in money.Sources.Where(part => MoneySourceGroups.Of(part.Cause) == group && Size(part) > 0).OrderByDescending(Size)) Item(member, true);
            }
        }
        finally { ImGui.EndCombo(); }
    }

    private void DrawRecordSearch(LedgerBrowserState s)
    {
        var f = ImGui.GetFontSize(); var applied = s.Filter.Named?.Text ?? "";
        // Another page or button can end the search. The box then shows that.
        if (shownSearch != applied && !s.Busy) { nameSearch = applied; shownSearch = applied; }
        var hint = T(TextKey.RecordSearch); var width = Math.Min(ImGui.GetContentRegionAvail().X, Math.Max(f * 10, Wide(hint) + ImGui.GetStyle().FramePadding.X * 2));
        PlaceNext(width); ImGui.SetNextItemWidth(width);
        ImGui.InputText("###RecordSearch", ref nameSearch, AssetNameFilter.MaximumLength * 3);
        var finished = ImGui.IsItemDeactivatedAfterEdit();
        if (nameSearch.Length == 0 && !ImGui.IsItemActive()) SearchHint(hint, width);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.RecordSearchNotice));
        if (finished && AssetNameFilter.For(nameSearch)?.Text != s.Filter.Named?.Text)
        { var named = AssetNameFilter.For(nameSearch); ShowRecords(next => next.Filter with { Named = named }); }
        if (applied.Length == 0) return;
        PlaceNext(Wide(T(TextKey.RecordSearchClear)) + ImGui.GetStyle().FramePadding.X * 2);
        if (Button(TextKey.RecordSearchClear, "RecordSearchClear")) ShowRecords(next => next.Filter with { Named = null });
    }

    // List ---------------------------------------------------------------------------------------------

    private static bool Changed(LedgerActivity row) => row.SelectedMoney is not null || row.UnresolvedAmount is not null || !row.MovedOnly && row.Amounts.Any(amount => amount.Change is not (null or 0));

    // Starting quantities, unchanged checks and moves between own places are not a gain or a loss. A condition that asks for them shows them.
    private static bool ShowsEverything(HistoryFilter filter) => KindOf(filter) is null && !SimpleSource(filter) && filter is not { MoneyScope: null, StatisticsFlow: null, QuantityRecordsOnly: false, GapsOnly: false, Confidence: null };

    /// <summary>Moves are only among all changes and all changes of gil. Someone who looks for one item wants to know where it went.</summary>
    private static bool CanHideMoves(HistoryFilter filter) => KindOf(filter) is RecordKind.All or RecordKind.Gil && !OneItem(filter);

    private List<RecordLine> RecordLines(LedgerBrowserState s)
    {
        var all = ShowsEverything(s.Filter); var hide = preferences.HideMoves && CanHideMoves(s.Filter);
        if (recordLinesOf == s.Activities && recordLinesAll == all && recordLinesHide == hide && !findSelected) return recordLines;
        var lines = new List<RecordLine>(s.Activities.Length + 32); var day = DateTime.MinValue;
        // A record that is looked for from another page must not stay hidden in its closed duty.
        if (findSelected && selectedActivity != 0 && s.Activities.FirstOrDefault(row => row.RootCommit == selectedActivity) is { } wanted && RunOf(wanted) is { } closed) openRuns.Add(closed);
        foreach (var (row, run) in Repeated(s, Folded(s, all ? s.Activities : [.. s.Activities.Where(row => Listable(row, s.Filter) && (!hide || !Moved(row) || row.RootCommit == selectedActivity))])))
        {
            var date = Local(row.ObservedAt).Date;
            // Sorted by amount, every row carries its own date.
            if (!s.Filter.Largest && date != day) lines.Add(new(null, day = date));
            void Add(LedgerActivity one, bool inside)
            {
                var items = SeparateItems(one, s.Filter); if (items.Length == 0) { lines.Add(new(one, date, Inside: inside)); return; }
                for (var i = 0; i < items.Length; i++) lines.Add(new(one, date, null, inside, items[i], i));
            }
            if (run is null) { Add(row, false); continue; }
            lines.Add(new(row, date, run));
            if (findSelected && run.Same is not null && run.Rows.Any(one => one.RootCommit == selectedActivity)) openRepeats.Add(selectedActivity);
            if (Opened(run)) foreach (var member in run.Rows) Add(member, true);
        }
        recordLinesOf = s.Activities; recordLinesAll = all; recordLinesHide = hide;
        return recordLines = lines;
    }

    private string RecordTotal(LedgerBrowserState s)
    {
        if (s.MoneyFlow is not { } money || s.Filter.Named is not null || s.Filter.MoneyScope == MoneyHistoryScope.ConfirmedSource) return "";
        string In(long value) => $"{T(TextKey.HomeIncome)} {value:N0}"; string Out(long value) => $"{T(TextKey.HomeExpense)} {value:N0}";
        if (SimpleSource(s.Filter))
        {
            var row = s.Filter.Group is { } group ? money.Group(group) : money.Sources.FirstOrDefault(item => item.Cause == s.Filter.Cause);
            return row is null ? "" : string.Join("   ", new[] { row.Income(true) > 0 ? In(row.Income(true)) : "", row.Expense(true) > 0 ? Out(row.Expense(true)) : "" }.Where(value => value.Length > 0));
        }
        return KindOf(s.Filter) switch
        {
            RecordKind.All or RecordKind.Gil => In(money.Income(true)) + "   " + Out(money.Expense(true)),
            RecordKind.Income => In(money.Income(true)), RecordKind.Expense => Out(money.Expense(true)),
            RecordKind.Unknown => string.Join("   ", new[] { money.UnresolvedIn, -money.UnresolvedOut }.Where(value => value != 0).Select(Signed)),
            _ => ""
        };
    }

    /// <summary>Where the parts of a line start. Source is zero where a window is too small for columns; the parts then follow each other.</summary>
    private readonly record struct LineColumns(float Lead, float Time, float Source, float Place = 0, float Gil = 0);
    private (List<RecordLine>? Lines, float Font, float Width, bool Korean, double Until, LineColumns Columns) recordColumns;

    /// <summary>The name of the duty, for the only record of a stay. It is not inside a row with that name.</summary>
    private string StayName(LedgerBrowserState s, LedgerActivity row, bool inside) => !inside && FoldsRuns(s.Filter) && RunOf(row) is not null ? places.Display(row.Place) : "";

    private string LineName(LedgerBrowserState s, RecordLine line) => line.Row is not { } row ? "" : line.Run is { } run ? RunName(run) :
        line.Only is { } only ? ItemName(row, only) : StayName(s, row, line.Inside) is { Length: > 0 } duty ? duty : RecordName(row);

    /// <summary>Where a record was made. A stay in a duty has that name already, and its records are inside it.</summary>
    private string LinePlace(LedgerBrowserState s, RecordLine line) => line.Row is not { } row ? "" : line.Run is { } run ? run.Same is not null && run.Rows.Select(one => places.Display(one.Place)).Distinct().Take(2).ToArray() is [var only] ? only : "" :
        line.Inside && RunOf(row) is not null || StayName(s, row, false).Length > 0 ? "" : places.Display(row.Place);

    // A name is as wide as the longest that has items after it, but never so wide that the items lose their place.
    private LineColumns Columns(LedgerBrowserState s, IReadOnlyCollection<RecordLine> lines, float width, float lead, float time)
    {
        var f = ImGui.GetFontSize(); if (width - lead < f * 23) return new(0, time, 0);
        var names = lines.Where(line => line.Row is { } row && (line.Run is not null || line.Only is not null || ItemChanges(row).Length > 0)).Select(line => LineName(s, line)).ToHashSet();
        var room = width - lead - time - IconWidth(width); var source = Math.Clamp(names.Count == 0 ? 0 : names.Max(Wide), f * 4, room * .45f);
        // Without room for a place, the detail and the words beside the pointer have it.
        if (width < f * 34) return new(lead, time, source);
        var where = lines.Select(line => LinePlace(s, line)).Where(name => name.Length > 0).ToHashSet(); if (where.Count == 0) return new(lead, time, source);
        var gil = lines.Select(line => line.Run is { } run ? RunGil(run).Text : line.Row is { } row && ShownGil(row) is { } change and not 0 ? Signed(change) : "").Where(text => text.Length > 0).ToHashSet();
        return new(lead, time, source, Math.Min(where.Max(Wide), room * .27f), Math.Max(Wide(T(TextKey.RecordKindGil)), gil.Count == 0 ? 0 : gil.Max(Wide)));
    }

    /// <summary>Draws the place of a line and returns where its items have to end.</summary>
    private static float DrawPlace(string place, LineColumns columns, float end, float y, float right)
    {
        if (columns.Place == 0 || place.Length == 0) return right;
        var f = ImGui.GetFontSize(); var x = end - columns.Gil - f * 1.2f - columns.Place; Word(new(x, y), Fit(place, columns.Place), LedgerColors.Muted); return Math.Min(right, x - f * .8f);
    }

    private LineColumns ColumnsOf(LedgerBrowserState s, List<RecordLine> lines, float width)
    {
        // Names of duties arrive a little later, so the widths are looked at again from time to time.
        var f = ImGui.GetFontSize(); if (recordColumns.Lines == lines && recordColumns.Font == f && recordColumns.Width == width && recordColumns.Korean == Korean && ImGui.GetTime() < recordColumns.Until) return recordColumns.Columns;
        var time = s.Filter.Largest && !Compact ? Wide(HomeTime(new DateTimeOffset(DateTime.Now.Date.AddDays(-200)))) + f * 1.6f : Wide(Compact ? "00:00" : "00:00:00") + f;
        var lead = lines.Any(line => line.Run is not null) ? f : 0; var columns = width - f * 1.2f < f * 24 ? new(0, time, 0) : Columns(s, lines, width - f * 1.2f, lead, time);
        recordColumns = (lines, f, width, Korean, ImGui.GetTime() + 1, columns); return columns;
    }

    private void DrawColumnNames(LineColumns columns, float width)
    {
        var f = ImGui.GetFontSize(); var at = ImGui.GetCursorScreenPos(); var size = new Vector2(width, MathF.Round(f * 1.6f)); var y = at.Y + f * .2f;
        var x = at.X + f * .6f + columns.Lead; Word(new(x, y), T(TextKey.ColumnTime), LedgerColors.Muted); x += columns.Time + IconWidth(width);
        Word(new(x, y), T(TextKey.AnalysisSources), LedgerColors.Muted); x += columns.Source + f * .8f; Word(new(x, y), T(TextKey.ColumnItems), LedgerColors.Muted);
        if (columns.Place > 0) DrawPlace(T(TextKey.RecordPlace), columns, at.X + width - f * .6f, y, 0);
        // The bar for scrolling stands to the right of the amounts.
        RightWord(at.X + width - f * .6f, y, T(TextKey.RecordKindGil), LedgerColors.Muted);
        ImGui.GetWindowDrawList().AddLine(at + new Vector2(0, size.Y - 3), at + new Vector2(width, size.Y - 3), Paint(LedgerColors.Border)); EndPanel(at, size);
    }

    private void DrawRecordList(LedgerBrowserState s, Vector2 size)
    {
        var f = ImGui.GetFontSize(); var lines = RecordLines(s); var step = MathF.Round(f * 1.7f);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, LedgerColors.Panel); ImGui.PushStyleColor(ImGuiCol.Border, LedgerColors.Border);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(MathF.Round(f * .5f), MathF.Round(f * .4f)));
        var framed = ImGui.BeginChild("RecordTable", size, true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar(); ImGui.PopStyleColor(2);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 0));
        try
        {
            if (!framed) return;
            // The total and the names of the columns stay while the lines are scrolled. A low list keeps its room for lines.
            var inner = ImGui.GetContentRegionAvail(); var columns = ColumnsOf(s, lines, inner.X - ImGui.GetStyle().ScrollbarSize);
            var still = columns.Source > 0 && lines.Count > 0 && size.Y >= f * 15; if (still) { DrawPeriodTotal(s, inner.X - ImGui.GetStyle().ScrollbarSize, step); DrawColumnNames(columns, inner.X - ImGui.GetStyle().ScrollbarSize); inner.Y = ImGui.GetContentRegionAvail().Y; }
            DrawRecordRows(s, lines, step, columns, inner, still);
        }
        finally { ImGui.PopStyleVar(); ImGui.EndChild(); }
    }

    private void DrawPeriodTotal(LedgerBrowserState s, float width, float step)
    {
        if (s.ActivityHistoryOffset > 0 || RecordTotal(s) is not { Length: > 0 } total) return;
        var f = ImGui.GetFontSize(); var at = ImGui.GetCursorScreenPos(); var name = T(TextKey.RecordPeriodTotal);
        // Until a record is chosen, this line says that they can be pressed.
        var hint = name + "   ·   " + T(TextKey.RecordChoose); if (ChosenRecord(s) is null && Wide(hint) + Wide(total) + f * 3 <= width) name = hint;
        if (f * .8f + Wide(name) + Wide(total) <= width) Word(at + new Vector2(f * .3f, f * .3f), name, LedgerColors.Muted);
        // Two amounts that do not fit beside each other stand one under the other.
        string[] shown = Wide(total) <= width - f * .6f ? [total] : total.Split("   ");
        for (var i = 0; i < shown.Length; i++) Word(at + new Vector2(width - f * .3f - Wide(shown[i]), f * .3f + step * .8f * i), shown[i], LedgerColors.Text);
        EndPanel(at, new(width, step * (1 + .8f * (shown.Length - 1))));
    }

    private void DrawRecordRows(LedgerBrowserState s, List<RecordLine> lines, float step, LineColumns columns, Vector2 size, bool totalShown)
    {
        var f = ImGui.GetFontSize(); var visible = ImGui.BeginChild("RecordList", size, false, ImGuiWindowFlags.AlwaysVerticalScrollbar);
        try
        {
            if (!visible) return;
            if (toTop && !s.Busy) { ImGui.SetScrollY(0); toTop = false; }
            var width = ImGui.GetContentRegionAvail().X; if (!totalShown) DrawPeriodTotal(s, width, step);
            if (s.ActivityHistoryOffset > 0 && Button(TextKey.RecordsNewest, "RecordsNewest") && !s.Busy) { ImGui.SetScrollY(0); browser.FirstHistoryPage(false); return; }
            if (findSelected && !s.Busy)
            {
                var place = lines.FindIndex(line => findRun is { } run ? line.Run is { Same: null } shown && KeyOf(shown) == run : line.Run is null && line.Row?.RootCommit == selectedActivity); findSelected = false; findRun = null;
                if (place >= 0) ImGui.SetScrollY(Math.Max(0, ImGui.GetCursorPosY() + (place + .5f) * step - size.Y / 2));
            }
            if (lines.Count == 0 && s.ActivitiesPage!.Next is null)
            {
                ImGui.Dummy(new(1, f * .5f)); ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Muted);
                ViewParagraph(s.Filter.Named is { Count: 0 } named ? string.Format(CultureInfo.CurrentCulture, T(TextKey.RecordNoName), named.Text) : T(recordLinesHide && s.Activities.Any(row => Listable(row, s.Filter)) ? TextKey.RecordsOnlyMoves : TextKey.RecordNone));
                ImGui.PopStyleColor(); return;
            }
            var clipper = ImGui.ImGuiListClipper();
            try
            {
                clipper.Begin(lines.Count, step);
                while (clipper.Step()) for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++) DrawRecordLine(s, lines[i], columns, new(width, step));
            }
            finally { clipper.Destroy(); }
            recordsScroll = ImGui.GetScrollY();
            if (s.ActivitiesPage!.Next is null) return;
            if (s.Activities.Length >= LedgerBrowser.MaximumHistoryRows)
            { ImGui.Dummy(new(1, f * .4f)); if (Button(TextKey.RecordsOlder, "RecordsOlder") && !s.Busy) { ImGui.SetScrollY(0); browser.NextActivities(true); } return; }
            // The next part is read before the end of the list is reached.
            var end = ImGui.GetCursorScreenPos(); Word(end + new Vector2(f * .3f, f * .3f), T(TextKey.HomeLoading), LedgerColors.Muted); EndPanel(end, new(width, step));
            if (!s.Busy && s.Error is null && homeRequest is null && ReferenceEquals(browser.State, s) && ImGui.GetScrollY() + size.Y * 2 >= ImGui.GetScrollMaxY()) browser.NextActivities();
        }
        finally { ImGui.EndChild(); }
    }

    private void DrawRecordLine(LedgerBrowserState s, RecordLine line, LineColumns columns, Vector2 size)
    {
        var f = ImGui.GetFontSize(); var at = ImGui.GetCursorScreenPos(); var draw = ImGui.GetWindowDrawList();
        if (line.Row is not { } row)
        {
            var name = DayName(line.Day);
            Word(at + new Vector2(f * .3f, f * .45f), name, LedgerColors.Muted);
            draw.AddLine(at + new Vector2(f * .9f + Wide(name), f * .95f), at + new Vector2(size.X - f * .3f, f * .95f), Paint(LedgerColors.Border));
            EndPanel(at, size); return;
        }
        var time = Local(row.ObservedAt).ToString(Compact ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture); var start = at + new Vector2(f * .6f + columns.Lead, (size.Y - f) / 2); var width = size.X - f * 1.2f - columns.Lead;
        if (line.Run is { } run)
        {
            var open = Opened(run); var shared = LinePlace(s, line);
            if (HomeArea(run.Same is null ? $"Duty{KeyOf(run).Duty}_{KeyOf(run).Entered}" : "Repeat" + row.RootCommit, at, size)) homeRequest = _ => { Toggle(run); recordLinesOf = default; };
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(RunName(run) + (shared.Length > 0 && columns.Place == 0 ? "\n" + T(TextKey.RecordPlace) + ": " + shared : "") + "\n" + T(open ? TextKey.DutyRunClose : run.Same is null ? TextKey.DutyRunOpen : TextKey.RecordRepeatOpen));
            DrawRun(s, run, open, start, width, time, columns, shared); EndPanel(at, size); return;
        }
        var selected = row.RootCommit == selectedActivity;
        if (selected) { draw.AddRectFilled(at, at + size, ImGui.GetColorU32(ImGuiCol.Header), 2); draw.AddRectFilled(at, at + new Vector2(3, size.Y), Paint(LedgerColors.Accent), 1); }
        if (HomeArea("Record" + row.RootCommit + (line.Part > 0 ? "_" + line.Part : ""), at, size))
            homeRequest = next =>
            {
                if (selected) { selectedActivity = 0; return; }
                if (!next.Activities.Any(item => item.RootCommit == row.RootCommit)) return;
                selectedActivity = row.RootCommit; browser.ExpandActivity(row.RootCommit);
            };
        // A name that had to be cut, and a place that has no column, are shown in full.
        var where = LinePlace(s, line);
        if (ImGui.IsItemHovered())
        {
            var name = LineName(s, line); string[] tips = [.. columns.Source > 0 && Wide(name) > columns.Source ? [name] : (string[])[], .. where.Length > 0 && (columns.Place == 0 || Wide(where) > columns.Place) ? [T(TextKey.RecordPlace) + ": " + where] : (string[])[]];
            if (tips.Length > 0) ImGui.SetTooltip(string.Join("\n", tips));
        }
        // In columns the line beside the records of a duty is enough. Their parts stay under the others.
        var inside = line.Inside && columns.Source == 0 ? f * .9f : 0;
        if (line.Inside) draw.AddLine(at + new Vector2(f * .9f, 0), at + new Vector2(f * .9f, size.Y), Paint(LedgerColors.Border));
        DrawChange(s, row, start + new Vector2(inside, 0), width - inside, s.Filter.Largest ? Compact ? Local(row.ObservedAt).ToString("MM-dd", CultureInfo.InvariantCulture) : HomeTime(row.ObservedAt) : time, columns, where, line.Only, line.Inside);
        EndPanel(at, size);
    }

    private string DayName(DateTime day)
    {
        var days = (DateTime.Now.Date - day).Days; var date = HomeDay(day, day.Year != DateTime.Now.Year);
        var week = day.ToString("ddd", CultureInfo.GetCultureInfo(Korean ? "ko-KR" : "en-US"));
        return (days == 0 ? T(TextKey.Today) + "  " : days == 1 ? T(TextKey.Yesterday) + "  " : "") + $"{date} ({week})";
    }

    /// <summary>The gil that this row stands for: the pressed part of it, or the whole change.</summary>
    private static long? ShownGil(LedgerActivity row) => row.SelectedMoney is { } money ? money.Income(true) - money.Expense(true) :
        row.UnresolvedAmount is { } unknown ? unknown.Increase - unknown.Decrease : GilChange(row);
    private static bool UnknownGil(LedgerActivity row) => row.UnresolvedAmount is not null || row.SelectedMoney is null && GilChange(row) is not (null or 0) &&
        (row.Cause == FlowCause.Unspecified && (row.Causes.IsDefaultOrEmpty || row.Causes.Length == 1) || OnlyItemsKnown(row));
    /// <summary>The name of an item that came with gil says nothing about the gil.</summary>
    private static bool OnlyItemsKnown(LedgerActivity row) => !row.Causes.IsDefaultOrEmpty && row.Causes.All(Received) && GilChange(row) is not (null or 0);

    /// <summary>Gil between the character and its own retainers. It is shown, but it is not a gain or a loss.</summary>
    private static bool OwnMove(LedgerActivity row) => row.Cause == FlowCause.RetainerTransfer;
    private static Vector4 GilColor(LedgerActivity row, long change) => UnknownGil(row) || OwnMove(row) ? LedgerColors.Muted : change > 0 ? LedgerColors.Income : LedgerColors.Expense;

    // What was taken apart comes before what it became.
    private static IEnumerable<ActivityAmount> Items(LedgerActivity row) => row.Bought is { } bought ? row.Amounts.Append(bought) : !row.Traded.IsDefaultOrEmpty ? OneStep(row) is null ? row.Amounts.Concat(row.Traded).OrderByDescending(amount => amount.Change > 0) : row.Amounts.Concat(row.Traded).OrderByDescending(amount => amount.Change < 0) : OneStep(row) is null ? row.Amounts : row.Amounts.OrderByDescending(amount => amount.Change < 0);

    /// <summary>What an own item that went to the market list, or came back, changed here.</summary>
    private static long? Listed(LedgerActivity row) => row.Cause == FlowCause.MarketListing ? row.Amounts.FirstOrDefault(amount => amount.Asset != new AssetKey(AssetNamespace.Item, 1) && amount.Change is not (null or 0))?.Change : null;

    private string RecordName(LedgerActivity row) => (StorageName(row) ?? StoreMove(row)) is { } stored ? T(stored) : row.TradedElsewhere ? Cause(row.TradedAs) : FromDuty(row) ? T(TextKey.DutyItem) : OneStep(row) is { } step ? T(step) : row.BoughtArrival ? T(TextKey.CauseMarketPurchase) : OwnMove(row) && GilChange(row) is { } moved and not 0 ? T(moved < 0 ? TextKey.RetainerGiven : TextKey.RetainerTaken) : Listed(row) is { } listed ? T(listed < 0 ? TextKey.MarketPut : TextKey.MarketTaken) : row.UnresolvedAmount is not null ? T(TextKey.HomeUnknownSource) :
        row.SelectedMoney is { Cause: not FlowCause.Unspecified } money ? Source(money.Cause, money.Group) : HomeKind(row, GilChange(row) is not (null or 0));

    /// <summary>One change in one line, the same on the first page and in the history.</summary>
    private void DrawChange(LedgerBrowserState s, LedgerActivity row, Vector2 at, float width, string time, LineColumns columns, string where, ActivityAmount? only = null, bool inside = false)
    {
        var f = ImGui.GetFontSize(); var wanted = s.Filter.ExactAsset; var named = s.Filter.Named?.Keys;
        var others = only is not null ? [only] : ItemChanges(row).OrderByDescending(amount => amount.Asset == wanted || named?.Contains(LedgerKeys.Asset(amount.Asset)) == true).ThenByDescending(amount => amount.Change > 0).ToArray();
        ItemText Text(ActivityAmount amount) => new($"{AssetCaption(amount.Asset, amount.Name, s)} {Signed(amount.Change!.Value)}", amount.Asset);
        var unknown = UnknownGil(row); var right = at.X + width; var column = columns.Source; var icon = IconWidth(width); var pictures = icon > 0;
        if (ShownGil(row) is { } change && change != 0)
        {
            var amount = Signed(change); right -= Wide(amount);
            Word(new(right, at.Y), amount, GilColor(row, change)); right -= f * .8f;
        }
        right = DrawPlace(where, columns, at.X + width, at.Y, right);
        var x = at.X; Word(new(x, at.Y), time, LedgerColors.Muted); x += columns.Time;
        var source = only is null ? RecordName(row) : ItemName(row, only);
        if (StayName(s, row, inside) is { Length: > 0 } duty)
        {
            if (pictures) { Mark(new(x, at.Y), LedgerSymbols.Duty); x += icon; }
            var name = Fit(duty, column > 0 ? Math.Min(column, right - x) : right - x); Word(new(x, at.Y), name, LedgerColors.Text); x += (column > 0 ? column : Wide(name)) + f * .8f;
            if (right - x <= f * 3) return;
            if (pictures) DrawItems(new(x, at.Y), [new(source), .. others.Select(Text)], right - x, LedgerColors.Muted, true);
            else Word(new(x, at.Y), FitItems([source, .. others.Select(amount => Text(amount).Text)], right - x, "  "), LedgerColors.Muted);
            return;
        }
        if (pictures) { Mark(new(x, at.Y), only is null ? RecordMark(row) : ItemMark(row, only)); x += icon; }
        // Only a name with items after it has to stay in its column.
        var held = column > 0 && others.Length > 0; var kind = Fit(source, held ? Math.Min(column, right - x) : right - x); Word(new(x, at.Y), kind, unknown ? LedgerColors.Muted : LedgerColors.Text); x += (held ? column : Wide(kind)) + f * .8f;
        if (others.Length == 0 || right - x <= f * 3) return;
        ItemText[] used = OneStep(row) is null ? [] : [.. others.Where(amount => amount.Change < 0).Select(Text)], came = [.. others.Where(amount => amount.Change > 0).Select(Text)];
        // What was taken apart, and then what came out of it.
        if (used.Length > 0 && came.Length > 0)
        {
            if (right - x < f * 9) { DrawItems(new(x, at.Y), came, right - x, LedgerColors.Text, pictures); return; }
            // Both sides share the line equally, unless what came needs less. Its pictures go before those of the first item.
            float Rest(float picture) => came.Sum(item => Wide(item.Text) + picture) + (came.Length - 1) * f * .8f + Wide(">") + f * 1.2f;
            var half = Math.Max(Math.Max(f * 3, (right - x) * .5f), right - x - Rest(icon)); if (used.Sum(item => Wide(item.Text) + icon) + (used.Length - 1) * f * .8f > half) half = Math.Max(half, right - x - Rest(0));
            x += DrawItems(new(x, at.Y), used, half, LedgerColors.Muted, pictures) + f * .5f;
            Word(new(x, at.Y), ">", LedgerColors.Muted); x += Wide(">") + f * .5f;
            DrawItems(new(x, at.Y), came, right - x, LedgerColors.Text, pictures);
            return;
        }
        DrawItems(new(x, at.Y), [.. others.Select(Text)], right - x, LedgerColors.Muted, pictures);
    }

    // Detail -------------------------------------------------------------------------------------------

    private void DrawRecordDetail(LedgerBrowserState s, LedgerActivity row, Vector2 size, bool beside)
    {
        var f = ImGui.GetFontSize();
        ImGui.PushStyleColor(ImGuiCol.ChildBg, LedgerColors.Panel); ImGui.PushStyleColor(ImGuiCol.Border, LedgerColors.Border);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(MathF.Round(f * .8f), MathF.Round(f * .7f)));
        // Another record starts at its top.
        var visible = ImGui.BeginChild("RecordDetail" + row.RootCommit, size, true);
        ImGui.PopStyleVar(); ImGui.PopStyleColor(2);
        try
        {
            if (!visible) return;
            var close = beside ? DrawDetailClose("RecordClose", () => selectedActivity = 0) : 0;
            MarkedTitle(RecordName(row), RecordMark(row), close);
            if (ShownGil(row) is { } gil && gil != 0)
            {
                var amount = Signed(gil); var scale = Math.Min(1.6f, ImGui.GetContentRegionAvail().X / Math.Max(1, Wide(amount))); var at = ImGui.GetCursorScreenPos();
                Word(at, amount, GilColor(row, gil), scale); ImGui.Dummy(new(1, f * scale + f * .2f));
            }
            var evidence = s.ActivityDetail is { } loaded && loaded.RootCommit == row.RootCommit ? loaded : null;
            var root = evidence?.Records.FirstOrDefault(record => record.Item.Commit == row.RootCommit)?.Original;
            var local = Local(row.ObservedAt);
            Fact(T(TextKey.ViewTime), HomeDay(local, true) + " " + local.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            var place = places.Display(root?.Place ?? evidence?.Records.Select(record => record.Original?.Place ?? record.RecordedCauseLog?.Place).FirstOrDefault(value => value is not null));
            if (place.Length > 0) Fact(T(TextKey.RecordPlace), place);
            var wallet = root?.Updates.Where(update => update.Domain.Container == 2000).SelectMany(update => update.Values).Where(value => value.Asset == new AssetKey(AssetNamespace.Item, 1)).ToArray();
            if (wallet is { Length: 1 } && GilChange(row) is not null) Fact(T(TextKey.RecordGilAfter), wallet[0].After.ToString("N0", CultureInfo.CurrentCulture));
            if (evidence?.Records.Select(record => record.RecordedGilMove).FirstOrDefault(value => value is not null) is { } move)
            {
                if (KnownRetainers(s).Retainers.FirstOrDefault(r => r.Id == move.Retainer)?.Name is { Length: > 0 } name) Fact(T(TextKey.OwnedRetainer), name);
                Fact(T(TextKey.RetainerGilAfter), move.RetainerAfter.ToString("N0", CultureInfo.CurrentCulture));
            }
            if (evidence?.Records.Select(record => record.RecordedEvidence as MarketListing).FirstOrDefault(value => value is not null) is { } listing &&
                KnownRetainers(s).Retainers.FirstOrDefault(r => r.Id == listing.Retainer)?.Name is { Length: > 0 } seller) Fact(T(TextKey.OwnedRetainer), seller);
            if (evidence?.Records.Select(record => record.RecordedEvidence as ItemMove).FirstOrDefault(value => value is { Store: OwnStore.Retainer }) is { } given &&
                KnownRetainers(s).Retainers.FirstOrDefault(r => r.Id == given.Owner)?.Name is { Length: > 0 } keeper) Fact(T(TextKey.OwnedRetainer), keeper);
            if (evidence?.Records.Select(record => record.RecordedCauseLog?.Quest ?? 0).Max() is { } quest and > 0 && places.Quest(quest) is { Length: > 0 } questName) Fact(T(TextKey.RecordQuest), questName);
            // The other side of an exchange is a record of its own.
            if (evidence?.Records.Select(record => record.RecordedEvidence as ItemNotice).FirstOrDefault(value => value?.Other is not null) is { Other: { } other } exchange)
                Fact(T(TextKey.ExchangedWith), $"{AssetCaption(other, "Item " + other.Id.ToString(CultureInfo.InvariantCulture), s)} {Signed(exchange.Outward ? exchange.OtherQuantity : -exchange.OtherQuantity)}");
            if (MarketSales.ReadSale(root) is { } sale) Fact(T(TextKey.MarketListed), sale.Listed.ToString("N0", CultureInfo.CurrentCulture));
            if (MarketSales.ReadAbsence(root) is { } away) { Fact(T(TextKey.MarketSold), away.Sold.ToString("N0", CultureInfo.CurrentCulture)); Fact(T(TextKey.MarketSince), HomeTime(away.Since)); }
            if (evidence is null) { ImGui.TextDisabled(T(s.Busy ? TextKey.HomeLoading : TextKey.ViewNotLoaded)); return; }
            DrawRecordParts(row, evidence);
            DrawRecordItems(s, row, root);
            if (UnknownGil(row)) DetailNote(root?.Flows.Any(flow => flow.Evidence.EndsWith(CharacterInventoryProjector.CrossingEvidence, StringComparison.Ordinal)) == true ? TextKey.RecordCrossing : TextKey.HomeUnknownNotice);
            else if (OwnMove(row)) DetailNote(TextKey.RetainerMoveNote);
            else if (row.BoughtArrival) DetailNote(TextKey.MarketItemNote);
            else if (row.TradedElsewhere) DetailNote(row.TradedAs == FlowCause.CardSale ? TextKey.CardPointsNote : row.TradedAs == FlowCause.PointExchange ? TextKey.PointArrivalNote : row.TradedAs == FlowCause.ItemExchange ? TextKey.TradeItemNote : TextKey.OpenedItemNote);
            else if (Opened(row) is { } way) DetailNote(way == FlowCause.ItemOpened ? TextKey.OpenedNote : way == FlowCause.ItemAppraised ? TextKey.AppraisedNote : TextKey.MapNote);
            else if (evidence.Records.Any(record => record.RecordedEvidence is ShopTrade)) DetailNote(row.Causes.Contains(FlowCause.CardSale) ? TextKey.CardSaleNote : row.Causes.Contains(FlowCause.PointExchange) ? TextKey.PointExchangeNote : TextKey.TradeNote);
            else if (evidence.Records.Any(record => record.RecordedEvidence is ItemNotice { Person: > 0 })) DetailNote(TextKey.PrizeNote);
            else if (evidence.Records.Any(record => record.RecordedEvidence is ItemNotice { Cause: FlowCause.WeeklyLottery })) DetailNote(TextKey.WeeklyNote);
            else if (evidence.Records.Any(record => record.RecordedEvidence is ServicePayment)) DetailNote(row.Cause == FlowCause.LotteryTicket ? TextKey.LotteryNote : TextKey.ServiceNote);
            else if (evidence.Records.Any(record => record.RecordedEvidence is ItemLearned { By: not UsedBy.Learned })) DetailNote(TextKey.UsedNote);
            else if (evidence.Records.Any(record => record.RecordedEvidence is ItemLearned)) DetailNote(TextKey.LearnedNote);
            else if (row.Storage is not null) DetailNote(TextKey.StorageNote);
            else if (row.Causes.Contains(FlowCause.DutyLoot)) DetailNote(row.Place is { Duty: > 0 } ? TextKey.DutyLootNote : TextKey.FieldLootNote);
            else if (row.Causes.Contains(FlowCause.EnemyDrop)) DetailNote(TextKey.EnemyDropNote);
            else if (row.Causes.Contains(FlowCause.DutyFinish)) DetailNote(TextKey.DutyFinishNote);
            else if (row.Cause == FlowCause.MarketSale) DetailNote(TextKey.MarketSaleNote);
            else if (row.Cause == FlowCause.MarketSaleAway) DetailNote(TextKey.MarketAwayNote);
            else if (row.Cause == FlowCause.MarketListing) DetailNote(TextKey.MarketListingNote);
            else if (row.Cause == FlowCause.RetainerItem) DetailNote(TextKey.RetainerItemNote);
            else if (row.Cause == FlowCause.SaddlebagItem) DetailNote(TextKey.SaddlebagNote);
            else if (row.Causes.Contains(FlowCause.QuestGil)) DetailNote(TextKey.QuestNote);
            else if (row.Cause is FlowCause.CompanyChestPut or FlowCause.CompanyChestTaken) DetailNote(TextKey.CompanyChestNote);
            else if (row.Cause is FlowCause.CompanyItemPut or FlowCause.CompanyItemTaken) DetailNote(TextKey.CompanyItemNote);
            else if (row.Cause == FlowCause.Teleport) DetailNote(TextKey.TeleportNote);
            else if (row.Cause == FlowCause.Repair) DetailNote(TextKey.RepairNote);
            else if (row.Cause == FlowCause.GilObtained) DetailNote(TextKey.GilObtainedNote);
            else if (row.Cause == FlowCause.GilSpent) DetailNote(TextKey.GilSpentNote);
            else if (row.Confidence == Confidence.Estimated && GilChange(row) is not (null or 0)) DetailNote(TextKey.RecordEstimated);
            if (row.HasGap) DetailNote(TextKey.RecordGap);
            DrawRecordLink(s, row);
            if (!preferences.ShowOriginals) return;
            ImGui.Spacing();
            if (GameThemeChrome.Disclosure(T(TextKey.RecordEvidence) + "###RecordEvidence")) DrawActivityRecords(row, evidence, s);
        }
        finally { ImGui.EndChild(); }
    }

    // Gives the list its whole width back. A small window has a button above the detail instead.
    // Returns the width that the title has to leave free.
    private float DrawDetailClose(string id, Action close)
    {
        var f = ImGui.GetFontSize(); var start = ImGui.GetCursorScreenPos(); var full = ImGui.GetContentRegionAvail().X;
        var at = start + new Vector2(full - f * 1.4f, -f * .2f); var draw = ImGui.GetWindowDrawList();
        if (HomeArea(id, at, new(f * 1.4f))) homeRequest = _ => close();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.RecordClose));
        var middle = at + new Vector2(f * .7f); var r = f * .28f; var thick = MathF.Max(1.5f, f * .1f);
        draw.AddLine(middle - new Vector2(r), middle + new Vector2(r), Paint(LedgerColors.Muted), thick); draw.AddLine(middle + new Vector2(-r, r), middle + new Vector2(r, -r), Paint(LedgerColors.Muted), thick);
        ImGui.SetCursorScreenPos(start); return f * 1.6f;
    }

    private static void Fact(string label, string value)
    {
        var f = ImGui.GetFontSize(); ImGui.TextDisabled(label);
        if (ImGui.GetItemRectMax().X + f + Wide(value) <= ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X) { ImGui.SameLine(); ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMin().X + f * 5)); }
        ImGui.TextWrapped(value);
    }

    private void DetailNote(TextKey note)
    { ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Muted); ViewParagraph(T(note)); ImGui.PopStyleColor(); }

    private void AmountLine(string label, long amount, Vector4 color, string id = "", Action? open = null, string after = "", AssetKey? asset = null, FlowCause? cause = null)
    {
        var f = ImGui.GetFontSize(); var width = ImGui.GetContentRegionAvail().X; var at = ImGui.GetCursorScreenPos(); var size = new Vector2(width, MathF.Round(f * 1.5f));
        if (open is not null && HomeArea(id, at, size)) open();
        var value = Signed(amount); var right = at.X + width - Wide(value); var y = at.Y + f * .25f;
        Word(new(right, y), value, color); right -= f * .6f;
        if (after.Length > 0 && right - Wide(after) - at.X > f * 7) { right -= Wide(after); Word(new(right, y), after, LedgerColors.Muted); right -= f * .6f; }
        var icon = asset is null && cause is null || right - at.X - Wide(label) < f * IconRoom ? 0 : MathF.Round(f * IconRoom);
        if (icon > 0) { if (asset is { } shown) Picture(new(at.X, y), shown); else Mark(new(at.X, y), LedgerSymbols.Of(cause)); }
        Word(new(at.X + icon, y), Fit(label, right - at.X - icon), LedgerColors.Text);
        EndPanel(at, size);
    }

    // Money that arrived together is one row in the list. Its saved parts are shown here.
    private void DrawRecordParts(LedgerActivity row, ActivityDetail evidence)
    {
        var parts = new Dictionary<FlowCause, long>(); var gil = new AssetKey(AssetNamespace.Item, 1);
        foreach (var record in evidence.Records)
        {
            if (record.Item.Id.Source != CauseLogContracts.FlowSource || record.Original is not { } original) continue;
            for (var i = 0; i < original.Flows.Length; i++)
            {
                var flow = original.Flows[i]; if (flow.Asset != gil || i >= record.FlowEvidence.Length || record.FlowEvidence[i] is not { Verified: true } proof || proof.Outward(flow.Kind) is not { } outward) continue;
                parts[flow.Cause] = parts.GetValueOrDefault(flow.Cause) + (outward ? -flow.Quantity : flow.Quantity);
            }
        }
        if (parts.Count < 2) return;
        ImGui.Spacing(); ImGui.Separator(); ImGui.TextDisabled(T(TextKey.RecordParts));
        foreach (var (cause, amount) in parts.OrderByDescending(part => Math.Abs(part.Value))) AmountLine(Cause(cause), amount, amount > 0 ? LedgerColors.Income : LedgerColors.Expense, cause: cause);
    }

    private void DrawRecordItems(LedgerBrowserState s, LedgerActivity row, CaptureEnvelope? root)
    {
        var items = Items(row).Where(amount => amount.Asset != new AssetKey(AssetNamespace.Item, 1) && amount.Change is not (null or 0)).ToArray();
        if (items.Length == 0) return;
        // One step has two halves, each under its own name.
        var halves = OneStep(row) is not null && items.Any(item => item.Change < 0) && items.Any(item => item.Change > 0);
        ImGui.Spacing(); ImGui.Separator(); ImGui.TextDisabled(T(halves ? TextKey.StepUsed : TextKey.RecordItems));
        for (var i = 0; i < Math.Min(items.Length, 40); i++)
        {
            var item = items[i];
            if (halves && i > 0 && item.Change > 0 && items[i - 1].Change < 0) { ImGui.Spacing(); ImGui.TextDisabled(T(TextKey.StepReceived)); }
            var values = root?.Updates.SelectMany(update => update.Values).Where(value => value.Asset == item.Asset && value.Before is not null).ToArray() ?? [];
            var after = values.Length == 1 ? $"{values[0].Before:N0} > {values[0].After:N0}" : "";
            AmountLine(AssetCaption(item.Asset, item.Name, s), item.Change!.Value, LedgerColors.Text, "RecordItem" + i, () => ShowRecords(next => new HistoryFilter(next.Filter.Range).ForAsset(item.Asset, item.IsCurrency ?? false)), after, item.Asset);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.RecordItemHistory));
        }
        if (items.Length > 40) ImGui.TextDisabled(string.Format(CultureInfo.CurrentCulture, T(TextKey.HomeMoreItems), items.Length - 40));
    }

    private void DrawRecordLink(LedgerBrowserState s, LedgerActivity row)
    {
        if (s.MoneyFlow is not { } money || GilChange(row) is null or 0) return;
        var group = MoneySourceGroups.Of(row.Causes); var cause = row.Causes.IsDefaultOrEmpty || row.Causes.Length != 1 ? (FlowCause?)null : row.Causes[0];
        var target = cause is { } one ? money.History(one) : group is { } many ? money.History(many) : null;
        if (target is null || target == s.Filter with { Named = null, Largest = false } || money.Sources.All(source => cause is { } only ? source.Cause != only : MoneySourceGroups.Of(source.Cause) != group)) return;
        ImGui.Spacing();
        if (Button(TextKey.RecordSourceHistory, "RecordSourceHistory"))
            ShowRecords(next => next.MoneyFlow is not { } flow ? null : cause is { } wanted ? flow.History(wanted) : flow.History(group!.Value));
    }
}
