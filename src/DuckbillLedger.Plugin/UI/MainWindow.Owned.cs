using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Catalog;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

// The holdings page: what there is, where it is, and how the quantity changed. The state of each place is in the advanced view.
internal sealed partial class MainWindow
{
    private enum OwnedPlace { Any, Bag, Currency, Crystal, Armoury, Equipped, Dresser, Cabinet, KeyItems, Retainer, Other }
    private OwnedPlace ownedPlace;
    private string ownedKey = "";
    private LedgerDomain? ownedChart;
    private ImmutableArray<AssetHoldingTotal> ownedOf, ownedTotals = [];
    private OwnedPlace ownedTotalsPlace;
    private RetainerBook? ownedRetainers;
    private ImmutableArray<AssetHoldingTotal> ownedOwn, ownedAll = [];
    private OwnedPlace[] ownedPlaces = [];
    private ImmutableArray<NamedHolding> ownedRowsOf;
    private NamedHolding[] ownedRows = [];
    private (NamedHolding[]? Rows, float Font, bool Korean, float Amount, float Place) ownedColumns;
    private WeakReference<DashboardSnapshot>? ownedAttempt;
    private string ownedAttemptKey = "";

    private static OwnedPlace PlaceOf(LedgerDomain domain) => domain.Kind == "retainer" ? OwnedPlace.Retainer : domain.Kind != "character" ? OwnedPlace.Other : domain.Container switch
    {
        >= 0 and <= 3 => OwnedPlace.Bag, 2000 => OwnedPlace.Currency, 2001 => OwnedPlace.Crystal, 1000 => OwnedPlace.Equipped, 2004 => OwnedPlace.KeyItems,
        CharacterCabinetProjector.Container => OwnedPlace.Cabinet, CharacterDresserProjector.Container => OwnedPlace.Dresser, 3500 or >= 3200 and <= 3400 => OwnedPlace.Armoury,
        _ => CharacterCurrencyProjector.TryWallet(domain.Container, out _) ? OwnedPlace.Currency : OwnedPlace.Other
    };

    private string PlaceName(OwnedPlace place) => T(place switch
    {
        OwnedPlace.Bag => TextKey.BagLocation, OwnedPlace.Currency => TextKey.CurrencyWallet, OwnedPlace.Crystal => TextKey.CrystalLocation, OwnedPlace.Armoury => TextKey.ArmouryLocation,
        OwnedPlace.Equipped => TextKey.EquippedLocation, OwnedPlace.Dresser => TextKey.DresserLocation, OwnedPlace.Cabinet => TextKey.CabinetLocation, OwnedPlace.KeyItems => TextKey.KeyItemsLocation,
        OwnedPlace.Retainer => TextKey.OwnedRetainer, OwnedPlace.Other => TextKey.OwnedOther, _ => TextKey.OwnedAnyPlace
    });

    private void DrawOwned(LedgerBrowserState s)
    {
        if (s.Purpose == LedgerPurpose.Offline) DrawViewContext(s, false);
        s = WholePeriod(s);
        var f = ImGui.GetFontSize();
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(MathF.Round(f * .5f)));
        ImGui.BeginDisabled(s.Restore is not null);
        try
        {
            if (s.Dashboard is not { } view) { ImGui.TextDisabled(T(s.Busy ? TextKey.HomeLoading : TextKey.ViewNotLoaded)); if (!s.Busy) DrawReload(); return; }
            var source = $"{s.Path}|{view.Dataset:N}|{view.Revision:N}|{s.Purpose}";
            if (source != assetSourceKey) { assetSourceKey = source; assetSearch = selectedAssetKey = ownedKey = ""; ownedPlace = OwnedPlace.Any; }
            var all = OwnedWithRetainers(s);
            assets.SetSource(source, OwnedTotals(all), s.Purpose == LedgerPurpose.Offline);
            var found = assets.State;
            if (ownedRowsOf != found.Matches)
            {
                ownedRowsOf = found.Matches;
                // Currencies first, then names. A saved zero is not something the player has.
                ownedRows = [.. found.Matches.Where(row => row.Holding.Locations.Any(location => location.Quantity != 0)).OrderByDescending(row => row.Holding.IsCurrency).ThenBy(row => row.Name, StringComparer.CurrentCulture).ThenBy(row => HoldingKey(row.Holding), StringComparer.Ordinal)];
            }
            // The detail always shows every place, also when the list shows one.
            var chosen = ownedKey.Length == 0 ? null : all.FirstOrDefault(holding => HoldingKey(holding) == ownedKey);
            var wide = ImGui.GetContentRegionAvail().X >= f * 54; var finds = ownedCurrencies && ownedKey == FindsKey;
            if (finds || !wide && chosen is not null)
            {
                if (Button(TextKey.RecordsBack, "OwnedBack")) { ownedKey = ""; return; }
                var whole = new Vector2(ImGui.GetContentRegionAvail().X, Math.Max(f * 8, ImGui.GetContentRegionAvail().Y - 2));
                if (chosen is null) DrawLostFinds(Bozja(s), whole); else DrawOwnedDetail(s, chosen, whole, false);
                return;
            }
            DrawOwnedKinds();
            if (!ownedCurrencies)
            {
                if (SearchBox("OwnedSearch", ref assetSearch)) assets.Search(assetSearch);
                DrawOwnedPlaces();
                DrawAdvancedLink("Assets", TextKey.OwnedAdvancedNotice);
            }
            if (!ownedCurrencies && ScopeNow(s) is { } scope && scope.Domains.Count(domain => domain.Supported && domain.NeedsReview) is > 0 and var missing)
            {
                var note = string.Format(CultureInfo.CurrentCulture, T(TextKey.OwnedUnchecked), missing);
                PlaceNext(Wide(note) + ImGui.GetStyle().FramePadding.X * 2);
                if (GameThemeChrome.Button(note + "###OwnedUnchecked")) { scopeAttentionOnly = true; GoTo("Locations"); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.OwnedUncheckedNotice));
            }
            // In the smallest window the controls take most of the page. A taller list would hide its own last line below the window.
            var room = ImGui.GetContentRegionAvail(); var height = Math.Max(f * 6, room.Y - 2); var gap = ImGui.GetStyle().ItemSpacing.X;
            // The list has the whole width until an item is chosen. The cards of the currencies use what the detail does not need.
            var list = chosen is null ? room.X : ownedCurrencies ? room.X - gap - MathF.Round(Math.Clamp(room.X * .36f, f * 23, f * 32)) : MathF.Floor((room.X - gap) * .5f);
            if (ownedCurrencies) DrawCurrencies(s, all, new(list, height)); else DrawOwnedList(s, found, new(list, height), chosen is null);
            if (chosen is not null) { ImGui.SameLine(0, gap); DrawOwnedDetail(s, chosen, new(room.X - list - gap, height), true); }
        }
        finally { ImGui.EndDisabled(); ImGui.PopStyleVar(); }
        if (homeRequest is null && ReferenceEquals(browser.State, s)) browser.RefreshMoneyDashboard(capture.Status.Recording, true, !ViewCanRefresh());
    }

    private ImmutableArray<AssetHoldingTotal> OwnedWithRetainers(LedgerBrowserState s)
    {
        var retainers = Retainers(s);
        if (ownedOwn == s.AssetTotals && ReferenceEquals(ownedRetainers, retainers)) return ownedAll;
        ownedOwn = s.AssetTotals; ownedRetainers = retainers;
        return ownedAll = retainers.AddTo(s.AssetTotals);
    }

    // One place shows its own quantity, not the total of all places.
    private ImmutableArray<AssetHoldingTotal> OwnedTotals(ImmutableArray<AssetHoldingTotal> all)
    {
        if (all.IsDefault) all = [];
        if (ownedOf == all && ownedTotalsPlace == ownedPlace) return ownedTotals;
        if (ownedOf != all) ownedPlaces = [.. all.SelectMany(row => row.Locations).Where(row => row.Quantity != 0).Select(row => PlaceOf(row.Domain)).Distinct().Order()];
        ownedOf = all; ownedTotalsPlace = ownedPlace;
        return ownedTotals = ownedPlace == OwnedPlace.Any ? all : [.. all.Select(row => row with { Locations = [.. row.Locations.Where(location => PlaceOf(location.Domain) == ownedPlace)] })
            .Where(row => !row.Locations.IsEmpty).Select(row => row with
            {
                KnownQuantity = row.Locations.All(location => location.Coverage == DomainCoverage.LastKnown || LedgerViews.LastSeen(location)) ? row.Locations.Aggregate(0L, (sum, location) => checked(sum + location.Quantity)) : null
            })];
    }

    private void DrawOwnedPlaces()
    {
        var f = ImGui.GetFontSize(); var any = ownedPlace == OwnedPlace.Any; var name = PlaceName(ownedPlace);
        var width = Math.Min(ImGui.GetContentRegionAvail().X, Math.Max(f * 9, Wide(name) + ImGui.GetFrameHeight() + ImGui.GetStyle().FramePadding.X * 2)); PlaceNext(width); ImGui.SetNextItemWidth(width);
        if (!any) ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Accent);
        var open = GameThemeChrome.BeginCombo("###OwnedPlace", name);
        if (!any) ImGui.PopStyleColor();
        if (!open) return;
        try { foreach (var place in ownedPlaces.Prepend(OwnedPlace.Any)) if (ImGui.Selectable(PlaceName(place) + "###OwnedPlace" + place, place == ownedPlace)) ownedPlace = place; }
        finally { ImGui.EndCombo(); }
    }

    private void DrawOwnedList(LedgerBrowserState s, SavedAssetPage found, Vector2 size, bool alone)
    {
        var f = ImGui.GetFontSize(); var step = MathF.Round(f * 1.7f); var visible = BeginList("OwnedList", size);
        try
        {
            if (!visible) return;
            if (ownedRows.Length == 0)
            {
                ImGui.Dummy(new(1, f * .5f)); ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Muted);
                ViewParagraph(found.Error is { } error ? T(TextKey.OperationFailed) + " " + error : T(found.Busy ? TextKey.HomeLoading : assetSearch.Length > 0 || ownedPlace != OwnedPlace.Any ? TextKey.OwnedNoMatch : TextKey.OwnedNone));
                ImGui.PopStyleColor(); return;
            }
            var width = ImGui.GetContentRegionAvail().X; var head = ImGui.GetCursorScreenPos();
            // Until an item is chosen, this line says that they can be pressed.
            var kinds = string.Format(CultureInfo.CurrentCulture, T(TextKey.OwnedKinds), ownedRows.Length); var hint = kinds + "   ·   " + T(TextKey.OwnedChoose); if (alone && Wide(hint) + f * .6f <= width) kinds = hint;
            Word(head + new Vector2(f * .3f, f * .3f), kinds, LedgerColors.Muted); ImGui.Dummy(new(width, step));
            // Places stand under each other, so that their symbols make one column.
            if (ownedColumns.Rows != ownedRows || ownedColumns.Font != f || ownedColumns.Korean != Korean)
                ownedColumns = (ownedRows, f, Korean, ownedRows.Max(row => Wide(OwnedAmount(row.Holding))), ownedRows.Max(row => Wide(OwnedWhere(row.Holding, out _))));
            var icon = IconWidth(width);
            ListRows(ownedRows.Length, step, i =>
            {
                var row = ownedRows[i]; var holding = row.Holding; var key = HoldingKey(holding); var at = ImGui.GetCursorScreenPos(); var line = at.Y + (step - f) / 2; var right = at.X + width - f * .3f;
                if (key == ownedKey) Chosen(at, new(width, step));
                if (HomeArea("Owned" + key, at, new(width, step))) { ownedKey = ownedKey == key ? "" : key; ownedChart = null; }
                var amount = OwnedAmount(holding); RightWord(right, line, amount, holding.KnownQuantity is null || holding.Locations.Any(LedgerViews.LastSeen) ? LedgerColors.Muted : LedgerColors.Text);
                var places = OwnedWhere(holding, out var where); var column = right - ownedColumns.Amount - f - ownedColumns.Place - icon; right -= Wide(amount) + f;
                if (icon > 0) Picture(new(at.X + f * .3f, line), holding.Asset);
                var name = FormatAssetName(holding.Asset, row.Name);
                if (ownedPlace == OwnedPlace.Any && places.Length > 0 && at.X + icon + Wide(name) + f * 1.3f < column)
                {
                    if (icon > 0) Mark(new(column, line), PlaceSymbol(where), LedgerColors.Muted);
                    Word(new(column + icon, line), places, LedgerColors.Muted);
                }
                Word(new(at.X + f * .3f + icon, line), Fit(name, right - at.X - f * .3f - icon), LedgerColors.Text);
                EndPanel(at, new(width, step));
            });
        }
        finally { EndList(); }
    }

    private string OwnedAmount(AssetHoldingTotal holding) => holding.KnownQuantity is { } quantity ? Num(quantity) : T(TextKey.OwnedCheck);

    private string OwnedWhere(AssetHoldingTotal holding, out OwnedPlace first)
    {
        var where = holding.Locations.Where(location => location.Quantity != 0).Select(location => PlaceOf(location.Domain)).Distinct().ToArray(); first = where.FirstOrDefault();
        return where.Length == 0 ? "" : PlaceName(first) + (where.Length > 1 ? " " + string.Format(CultureInfo.CurrentCulture, T(TextKey.HomeMoreSources), where.Length - 1) : "");
    }

    private void DrawOwnedDetail(LedgerBrowserState s, AssetHoldingTotal holding, Vector2 size, bool wide)
    {
        var f = ImGui.GetFontSize();
        ImGui.PushStyleColor(ImGuiCol.ChildBg, LedgerColors.Panel); ImGui.PushStyleColor(ImGuiCol.Border, LedgerColors.Border);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(MathF.Round(f * .8f), MathF.Round(f * .7f)));
        var visible = ImGui.BeginChild("OwnedDetail", size, true);
        ImGui.PopStyleVar(); ImGui.PopStyleColor(2);
        try
        {
            if (!visible) return;
            var close = wide ? DrawDetailClose("OwnedClose", () => ownedKey = "") : 0;
            // The picture stands beside the name and the amount.
            var beside = Roomy(ImGui.GetContentRegionAvail().X) ? MathF.Round(f * 3.1f) : 0; if (beside > 0) { Picture(ImGui.GetCursorScreenPos() + new Vector2(0, f * .1f), holding.Asset, 2.1f); ImGui.Indent(beside); }
            ViewParagraph(AssetCaption(holding.Asset, holding.Name, s), close);
            var amount = holding.KnownQuantity is { } quantity ? Num(quantity) : T(TextKey.OwnedCheck); var at = ImGui.GetCursorScreenPos();
            var scale = Math.Min(1.6f, ImGui.GetContentRegionAvail().X / Math.Max(1, Wide(amount))); Word(at, amount, holding.KnownQuantity is null || holding.Locations.Any(LedgerViews.LastSeen) ? LedgerColors.Muted : LedgerColors.Text, scale); ImGui.Dummy(new(1, f * scale + f * .2f)); if (beside > 0) ImGui.Unindent(beside);
            if (holding.Locations.Any(location => location.Coverage != DomainCoverage.LastKnown && !LedgerViews.LastSeen(location))) DetailNote(TextKey.OwnedCheckNotice);
            else if (holding.Locations.Any(LedgerViews.LastSeen)) DetailNote(TextKey.OwnedLastSeenNotice);
            // What only a retainer has is not in the ledger, so it has no records to open.
            if (s.AssetTotals.Any(row => HoldingKey(row) == HoldingKey(holding)) && Button(TextKey.HomeOpenHistory, "OwnedHistory")) homeRequest = next =>
            { if (next.AssetTotals.FirstOrDefault(row => HoldingKey(row) == HoldingKey(holding)) is { } same) OpenRelatedHistory(next, next.Filter.ForAsset(same.Asset, same.IsCurrency)); };
            ImGui.Spacing(); ImGui.Separator(); ImGui.TextDisabled(T(TextKey.OwnedPlaces));
            var places = holding.Locations.Where(location => location.Quantity != 0 || holding.Locations.Length == 1).OrderByDescending(location => location.Quantity).ToArray();
            var chart = places.FirstOrDefault(location => location.Domain == ownedChart) ?? places.FirstOrDefault(location => location.Domain.Kind != "retainer");
            foreach (var location in places)
            {
                var width = ImGui.GetContentRegionAvail().X; var from = ImGui.GetCursorScreenPos(); var area = new Vector2(width, MathF.Round(f * 1.6f)); var line = from.Y + f * .3f;
                if (places.Length > 1 && location == chart) Chosen(from, area);
                if (HomeArea("OwnedAt" + location.Domain, from, area) && location.Domain.Kind != "retainer") ownedChart = location.Domain;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(string.Format(CultureInfo.CurrentCulture, T(TextKey.OwnedSeen), HomeTime(location.LastVerifiedAt)));
                var right = from.X + width - f * .3f; var value = Num(location.Quantity); RightWord(right, line, value, location.Coverage == DomainCoverage.LastKnown ? LedgerColors.Text : LedgerColors.Muted); right -= Wide(value) + f;
                var icon = IconWidth(width); if (icon > 0) Mark(new(from.X + f * .4f, line), PlaceSymbol(PlaceOf(location.Domain)), LedgerColors.Muted);
                Word(new(from.X + f * .4f + icon, line), Fit(Location(location.Domain, s), right - from.X - f * .4f - icon), LedgerColors.Text);
                EndPanel(from, area);
            }
            if (chart is not null) DrawOwnedTrend(s, chart);
            else if (places.Length > 0) DetailNote(TextKey.OwnedRetainerNoTrend);
        }
        finally { ImGui.EndChild(); }
    }

    private void DrawOwnedTrend(LedgerBrowserState s, Holding holding)
    {
        var f = ImGui.GetFontSize(); var range = s.Filter.Range; var days = (range.ToUtc - range.FromUtc).TotalDays;
        var unit = days <= 62 ? StatisticsPeriod.Day : days <= 400 ? StatisticsPeriod.Week : StatisticsPeriod.Month; var key = $"{holding.Domain}/{LedgerKeys.Asset(holding.Asset)}";
        ImGui.Spacing(); ImGui.Separator(); ImGui.TextDisabled(T(TextKey.OwnedTrend)); PlaceNext(Wide(HomeRange(range))); ImGui.TextDisabled(HomeRange(range));
        if (s.HistoricalBalances is not { } page || page.Asset != holding.Asset || page.Domain != holding.Domain || page.Range != range || page.Period != unit)
        {
            if (!s.Busy && s.Error is null && s.Dashboard is { } view && (!MatchesRequestSnapshot(ownedAttempt, view) || ownedAttemptKey != key) &&
                browser.TryLoadHistoricalBalances(s, holding.Asset, holding.Domain, unit)) (ownedAttempt, ownedAttemptKey) = (CaptureRequestSnapshot(view), key);
            ImGui.TextDisabled(T(TextKey.HomeLoading)); ImGui.Dummy(new(1, f * 8)); return;
        }
        ownedAttempt = null; var first = FirstKnown(page);
        if (first < 0) { DetailNote(TextKey.BalanceNone); return; }
        var size = new Vector2(ImGui.GetContentRegionAvail().X, f * 9); var at = ImGui.GetCursorScreenPos();
        DrawBalanceLine("OwnedChart", page, null, first, at - new Vector2(8, 0), size + new Vector2(16, 0)); EndPanel(at, size);
    }
}
