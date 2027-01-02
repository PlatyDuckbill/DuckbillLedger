using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

// Everything that one stay in a duty changed is one row with the name of the duty. Its records are inside, unchanged.
internal sealed partial class MainWindow
{
    /// <summary>Whole is false while older or newer records of the same stay are not read yet.
    /// Same is the name of one thing that was done several times in a row, which is a line like a stay in a duty.</summary>
    private sealed record DutyRun(CapturePlace Place, ImmutableArray<LedgerActivity> Rows, bool Whole, string? Same = null);
    private const int Repeats = 3;
    private readonly HashSet<long> openRepeats = [];
    private readonly HashSet<CapturePlace> openRuns = [];
    private CapturePlace? findRun;

    // The same duty can use several areas. The duty and the time of entering name one stay.
    private static CapturePlace? RunOf(LedgerActivity row) => row.Place is { Entered: > 0 } place ? place with { Territory = 1 } : null;

    // Gil itself is the item of the income, expense and source conditions.
    private static bool OneItem(HistoryFilter filter) => filter.Named is not null || filter.ItemId is not (null or 1) || filter.ExactAsset is { } asset && asset != new AssetKey(AssetNamespace.Item, 1);

    /// <summary>Someone who looks for one item, the largest amounts or every stored record reads single records.</summary>
    private static bool FoldsRuns(HistoryFilter filter) => !filter.Largest && !OneItem(filter) && !ShowsEverything(filter);

    // The other half of a purchase or an exchange, or of an item put away, is not a change of its own. Someone who looks for the item still finds it.
    private static bool Listable(LedgerActivity row, HistoryFilter filter) => Changed(row) &&
        (!row.BoughtArrival && !row.TradedElsewhere && row.Storage is not { StoreSide: true } || OneItem(filter));

    /// <summary>The rows in their order. A stay with two or more of them is one entry, where its newest row is.</summary>
    private static List<(LedgerActivity Row, DutyRun? Run)> Folded(LedgerBrowserState s, IReadOnlyList<LedgerActivity> rows)
    {
        var result = new List<(LedgerActivity, DutyRun?)>(rows.Count);
        var runs = FoldsRuns(s.Filter) ? rows.Where(row => RunOf(row) is not null).GroupBy(row => RunOf(row)!.Value).Where(run => run.Count() > 1).ToDictionary(run => run.Key, run => run.ToImmutableArray()) : [];
        var oldest = s.ActivitiesPage?.Next is not null && s.Activities.Length > 0 ? s.Activities[^1].ObservedAt.ToUnixTimeSeconds() : long.MinValue;
        var newest = s.ActivityHistoryOffset > 0 && s.Activities.Length > 0 ? RunOf(s.Activities[0]) : null;
        foreach (var row in rows)
        {
            if (RunOf(row) is not { } key || !runs.TryGetValue(key, out var members)) { result.Add((row, null)); continue; }
            if (members[0].RootCommit == row.RootCommit) result.Add((row, new(row.Place!.Value, members, key.Entered > oldest && key != newest)));
        }
        return result;
    }

    /// <summary>What a line says about the kind of a change. Null: it says too little to speak for another line.</summary>
    private (string Name, int Way)? RepeatName(LedgerBrowserState s, LedgerActivity row)
    {
        if (RunOf(row) is not null || UnknownGil(row) || row.Causes is { IsDefaultOrEmpty: false, Length: > 1 } && OneStep(row) is null && !row.TradedElsewhere) return null;
        var items = SeparateItems(row, s.Filter); var name = items.Length == 0 ? RecordName(row) : ItemName(row, items[0]);
        if (name == T(TextKey.QuantityChange) || name == T(TextKey.HomeUnknownSource) || items.Any(item => ItemName(row, item) != name)) return null;
        return (name, Math.Sign(ShownGil(row) ?? 0));
    }

    /// <summary>The same thing three or more times on one day, with nothing else between, is one line. Nothing is left out: it opens like a duty.</summary>
    private List<(LedgerActivity Row, DutyRun? Run)> Repeated(LedgerBrowserState s, List<(LedgerActivity Row, DutyRun? Run)> entries)
    {
        if (!FoldsRuns(s.Filter)) return entries;
        var result = new List<(LedgerActivity, DutyRun?)>(entries.Count);
        for (int i = 0, end; i < entries.Count; i = end)
        {
            end = i + 1;
            if (entries[i].Run is null && RepeatName(s, entries[i].Row) is { } name)
                for (var day = Local(entries[i].Row.ObservedAt).Date; end < entries.Count && entries[end].Run is null && Local(entries[end].Row.ObservedAt).Date == day && RepeatName(s, entries[end].Row) == name;) end++;
            else name = default;
            if (end - i < Repeats) { result.AddRange(entries.GetRange(i, end - i)); continue; }
            // More of them can be before or after the part that was read.
            var whole = (end < entries.Count || s.ActivitiesPage?.Next is null) && (i > 0 || s.ActivityHistoryOffset == 0);
            result.Add((entries[i].Row, new(default, [.. entries.GetRange(i, end - i).Select(entry => entry.Row)], whole, name.Name)));
        }
        return result;
    }

    private bool Opened(DutyRun run) => run.Same is null ? openRuns.Contains(KeyOf(run)) : run.Rows.Any(row => openRepeats.Contains(row.RootCommit));
    private void Toggle(DutyRun run)
    {
        if (run.Same is null) { if (!openRuns.Remove(KeyOf(run))) openRuns.Add(KeyOf(run)); return; }
        // New records join the line, so any of them keeps it open.
        if (Opened(run)) foreach (var row in run.Rows) openRepeats.Remove(row.RootCommit); else foreach (var row in run.Rows) openRepeats.Add(row.RootCommit);
    }

    private string Times(DutyRun run) => " " + string.Format(CultureInfo.CurrentCulture, T(TextKey.RecordTimes), run.Rows.Length);

    private static CapturePlace KeyOf(DutyRun run) => RunOf(run.Rows[0])!.Value;

    private string RunName(DutyRun run) => run.Same is { } same ? same + Times(run) : places.Display(run.Place) is { Length: > 0 } name ? name : T(TextKey.DutyRun);

    /// <summary>One stay in one line: its name, what it left in the bags, and its gil.</summary>
    private void DrawRun(LedgerBrowserState s, DutyRun run, bool? open, Vector2 at, float width, string time, LineColumns columns, string where = "")
    {
        var f = ImGui.GetFontSize(); var right = at.X + width; var (gil, amount) = RunGil(run); var more = run.Whole ? "" : " …"; var column = columns.Source;
        if (gil != 0)
        {
            var known = run.Rows.Any(row => ShownGil(row) is not (null or 0) && !UnknownGil(row)); right -= Wide(amount);
            Word(new(right, at.Y), amount, run.Same is not null ? GilColor(run.Rows[0], gil) : !known ? LedgerColors.Muted : gil > 0 ? LedgerColors.Income : LedgerColors.Expense); right -= f * .8f;
        }
        right = DrawPlace(where, columns, at.X + width, at.Y, right);
        var x = at.X; Word(new(x, at.Y), time, LedgerColors.Muted); x += columns.Time;
        // The sign that opens a row stands before the columns. Where a row cannot be opened there is none.
        var r = f * .3f; var middle = new Vector2(column > 0 ? at.X - f * .85f : x + r, at.Y + f * .55f); var draw = ImGui.GetWindowDrawList();
        if (open == true) draw.AddTriangleFilled(middle + new Vector2(-r, -r * .6f), middle + new Vector2(r, -r * .6f), middle + new Vector2(0, r * .8f), Paint(LedgerColors.Muted));
        else if (open == false) draw.AddTriangleFilled(middle + new Vector2(-r * .6f, -r), middle + new Vector2(r * .8f, 0), middle + new Vector2(-r * .6f, r), Paint(LedgerColors.Muted));
        if (open is not null && column == 0) x += f * .9f; var icon = IconWidth(width); if (icon > 0) { Mark(new(x, at.Y), run.Same is null ? LedgerSymbols.Duty : RecordMark(run.Rows[0])); x += icon; }
        var items = RunItems(s, run); var held = column > 0 && items.Length > 0;
        // How often it was stays readable when the name has to be cut.
        var times = run.Same is null ? "" : Times(run); var name = Fit(run.Same ?? RunName(run), (held ? Math.Min(column, right - x) : right - x) - Wide(times)) + times; Word(new(x, at.Y), name, LedgerColors.Text); x += (held ? column : Wide(name)) + f * .8f;
        if (items.Length > 0 && right - x > f * 3) DrawItems(new(x, at.Y), items, right - x, LedgerColors.Muted, icon > 0, gil == 0 ? more : "");
    }

    private static (long Gil, string Text) RunGil(DutyRun run) { var gil = run.Rows.Select(row => ShownGil(row) ?? 0).Sum(); return (gil, gil == 0 ? "" : Signed(gil) + (run.Whole ? "" : " …")); }

    // What came first, then what was used. Points of the duty come after its items.
    private ItemText[] RunItems(LedgerBrowserState s, DutyRun run)
    {
        var gil = new AssetKey(AssetNamespace.Item, 1); var net = new Dictionary<AssetKey, (long Change, string Name, bool Currency)>();
        foreach (var amount in run.Rows.SelectMany(Items))
            if (amount.Asset != gil && amount.Change is { } change and not 0)
                net[amount.Asset] = net.TryGetValue(amount.Asset, out var had) ? had with { Change = had.Change + change } : (change, amount.Name, amount.IsCurrency == true);
        return [.. net.Where(pair => pair.Value.Change != 0).OrderByDescending(pair => pair.Value.Change > 0).ThenBy(pair => pair.Value.Currency)
            .Select(pair => new ItemText($"{AssetCaption(pair.Key, pair.Value.Name, s)} {Signed(pair.Value.Change)}", pair.Key))];
    }

    /// <summary>As many items as there is room for, and the number of the others.</summary>
    private string FitItems(string[] items, float width, string first = ", ")
    {
        if (items.Length == 0) return "";
        for (var count = items.Length; count > 0; count--)
        {
            var text = items[0] + (count > 1 ? first + string.Join(", ", items.Skip(1).Take(count - 1)) : "") + (count < items.Length ? " " + string.Format(CultureInfo.CurrentCulture, T(TextKey.HomeMoreItems), items.Length - count) : "");
            if (count == 1 || Wide(text) <= width) return Fit(text, width);
        }
        return "";
    }

    private static readonly AssetKey GilItem = new(AssetNamespace.Item, 1);
    private static ActivityAmount[] ItemChanges(LedgerActivity row) => [.. Items(row).Where(amount => amount.Asset != GilItem && amount.Change is not (null or 0))];

    /// <summary>Items that were gained together are a line each. A trade, a craft or a conversion is one thing and stays one line.</summary>
    private static ActivityAmount[] SeparateItems(LedgerActivity row, HistoryFilter filter) =>
        !filter.Largest && !OneItem(filter) && ShownGil(row) is null or 0 && OneStep(row) is null && row.Cause is not (FlowCause.RetainerItem or FlowCause.SaddlebagItem) && row.Bought is null && ItemChanges(row) is { Length: > 1 } items && items.All(item => item.Change > 0) ? items : [];

    /// <summary>Gained in a duty. Where it happened is known, and nothing is said about the reason.</summary>
    private static bool FromDuty(LedgerActivity row) => row.Place is { Duty: > 0 } && row.Storage is null && ShownGil(row) is null or 0 && row.Cause is FlowCause.Unspecified or FlowCause.ItemObtained or FlowCause.CurrencyObtained &&
        (row.Causes.IsDefaultOrEmpty || row.Causes.All(cause => cause is FlowCause.ItemObtained or FlowCause.CurrencyObtained)) && row.ObservationKind is not QuantityObservationKind.Baseline && ItemChanges(row) is { Length: > 0 } items && items.All(item => item.Change > 0);

    /// <summary>The name of one of several items that were gained together.</summary>
    private string ItemName(LedgerActivity row, ActivityAmount item) => !row.ItemCauses.TryGetValue(item.Asset, out var cause) ? row.Place is { Duty: > 0 } ? T(TextKey.DutyItem) : T(TextKey.QuantityChange) :
        cause == FlowCause.ItemObtained && row.Place is { Duty: > 0 } ? T(TextKey.DutyItem) : Cause(cause);

    /// <summary>One thing that the game does in one step. The two halves have their own names in the advanced view.</summary>
    private static TextKey? OneStep(LedgerActivity row) => row.Causes.IsDefaultOrEmpty ? null :
        row.Causes.All(cause => cause is FlowCause.DesynthesisInput or FlowCause.DesynthesisResult) ? TextKey.Desynthesis :
        row.Causes.All(cause => cause is FlowCause.ReductionInput or FlowCause.ReductionResult) ? TextKey.AetherialReduction : Opened(row) switch
        { FlowCause.ItemOpened => TextKey.CauseItemOpened, FlowCause.ItemAppraised => TextKey.CauseItemAppraised, FlowCause.MapDeciphered => TextKey.CauseMapDeciphered, _ => null };

    /// <summary>One opened item and what came out of it. The messages about received items say nothing else about them.</summary>
    private static FlowCause? Opened(LedgerActivity row) => row.Causes.IsDefaultOrEmpty ? null : row.Causes.Where(cause => cause is not (FlowCause.ItemObtained or FlowCause.CurrencyObtained)).ToArray() is
        [FlowCause.ItemOpened or FlowCause.ItemAppraised or FlowCause.MapDeciphered] and var only ? only[0] : null;

    /// <summary>Items that went to the retainer or the saddlebag, or came back. Null: another record, or both directions in one.</summary>
    private static TextKey? StoreMove(LedgerActivity row) => row.Cause is not (FlowCause.RetainerItem or FlowCause.SaddlebagItem) || ItemChanges(row) is not { Length: > 0 } items ? null :
        items.All(item => item.Change < 0) ? row.Cause == FlowCause.RetainerItem ? TextKey.RetainerGiven : TextKey.SaddlebagPut :
        items.All(item => item.Change > 0) ? row.Cause == FlowCause.RetainerItem ? TextKey.RetainerTaken : TextKey.SaddlebagTaken : null;

    private static TextKey? StorageName(LedgerActivity row) => row.Storage is not { } move ? null :
        move.Dresser ? move.Put ? TextKey.DresserPut : TextKey.DresserTaken : move.Put ? TextKey.ArmoirePut : TextKey.ArmoireTaken;
}
