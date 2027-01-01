using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

// The currencies of the holdings page, by the content they belong to. They are the same holdings as in the whole list.
internal sealed partial class MainWindow
{
    // One currency, or one of the two lines of Bozja that are not a currency. Without a record it has no holding: it was never there, or nobody knows.
    private sealed record CurrencyLine(string Id, uint Item = 0, AssetHoldingTotal? Holding = null, bool Never = false);
    private sealed record CurrencyCard(CurrencyGroup Group, CurrencyLine[] Lines, DateTimeOffset? At, bool Unseen);
    private const string FindsKey = "bozja-finds";
    private bool ownedCurrencies, currencyEditing;
    private CurrencyGroupKind? currencyDragged;
    private (ImmutableArray<AssetHoldingTotal> All, BozjaNotes? Notes, string Order, string Hidden, string Items, bool Editing) currencyCardsOf;
    private CurrencyCard[] currencyCards = [];

    // In the edit mode every group and every currency is there, also what is hidden or has nothing to show.
    private static CurrencyCard[] CurrencyCards(ImmutableArray<AssetHoldingTotal> all, BozjaNotes notes, string order, string hidden, string items, bool editing)
    {
        var held = (all.IsDefault ? [] : all).Where(row => row.Asset is { Namespace: AssetNamespace.Item, IsHq: false, IsCollectable: false }).ToLookup(row => row.Asset.Id);
        bool Read(uint id) => held[id].Any(row => row.Locations.Any(location => LedgerViews.IsKept(location.Domain)));
        // Outside the contents all these amounts come from one store, so one record tells that the store was read.
        var store = CurrencyGroups.All.Where(group => !group.Place).SelectMany(group => group.Items).Any(Read);
        var away = CurrencyLayout.Parse(hidden); var gone = CurrencyLayout.ParseItems(items); var cards = new List<CurrencyCard>();
        foreach (var group in CurrencyLayout.Order(order))
        {
            if (!editing && away.Contains(group.Kind)) continue;
            var bozja = group.Kind == CurrencyGroupKind.Bozja; var some = group.Items.Any(id => held[id].Any()) || bozja && notes.LastAt is not null; var read = group.Together && (group.Place ? group.Items.Any(Read) : store); var rows = new List<CurrencyLine>();
            foreach (var id in group.Items)
            {
                var token = CurrencyLayout.Item(id); if (!editing && gone.Contains(token)) continue;
                if (editing) rows.Add(new(token, id, held[id].FirstOrDefault()));
                else if (held[id].Any()) rows.AddRange(held[id].Select(row => new CurrencyLine(token, id, row)));
                else if (group.Place || read && KeptCurrencyContracts.IsSupported(id)) rows.Add(new(token, id, Never: read));
            }
            if (bozja) rows.AddRange(new[] { CurrencyLayout.Mettle, CurrencyLayout.Finds }.Where(token => editing || !gone.Contains(token)).Select(token => new CurrencyLine(token)));
            if (rows.Count == 0) continue;
            // Outside its content an amount can be old, so the group tells when it was recorded.
            var at = group.Place && some ? rows.Where(row => row.Holding is not null).SelectMany(row => row.Holding!.Locations).Max(location => (DateTimeOffset?)location.LastVerifiedAt) : null;
            if (bozja && notes.LastAt is { } looked && !(at > looked)) at = looked;
            // A content without any record is one line that says so. A list of dashes tells nothing more. The lost actions can still be opened.
            var unseen = group.Place && !some; if (unseen && !editing) rows.RemoveAll(row => row.Id != CurrencyLayout.Finds);
            cards.Add(new(group, [.. rows], at, unseen));
        }
        return [.. cards];
    }

    // The recorder knows a change before the ledger is read again. Another ledger file uses only what is saved beside it.
    private BozjaNotes Bozja(LedgerBrowserState s) => s.Purpose != LedgerPurpose.Character ? BozjaNotes.Empty :
        capture.Status.Bozja is { } live && string.Equals(live.DatabasePath, s.Path, StringComparison.OrdinalIgnoreCase) ? live.Notes : s.Bozja;

    private void DrawOwnedKinds()
    {
        void Pick(bool currencies, TextKey label, string id)
        { if (Choice(T(label), id, ownedCurrencies == currencies, first: !currencies) && ownedCurrencies != currencies) { ownedCurrencies = currencies; ownedKey = ""; ownedChart = null; currencyEditing = false; } }
        Pick(false, TextKey.OwnedShowAll, "OwnedShowAll"); Pick(true, TextKey.CurrencyWallet, "OwnedShowCurrencies");
        if (!ownedCurrencies) return;
        ImGui.BeginDisabled(preferencesReadOnly);
        PlaceNext(Wide(T(currencyEditing ? TextKey.CurrencyEditDone : TextKey.CurrencyEdit)) + ImGui.GetStyle().FramePadding.X * 2);
        if (Button(currencyEditing ? TextKey.CurrencyEditDone : TextKey.CurrencyEdit, "CurrencyEdit")) { currencyEditing = !currencyEditing; ownedKey = ""; currencyDragged = null; }
        if (currencyEditing && (preferences.CurrencyOrder.Length > 0 || preferences.HiddenCurrencies.Length > 0 || preferences.HiddenCurrencyItems.Length > 0))
        {
            PlaceNext(Wide(T(TextKey.CurrencyEditReset)) + ImGui.GetStyle().FramePadding.X * 2);
            if (Button(TextKey.CurrencyEditReset, "CurrencyEditReset")) SavePreferences(preferences with { CurrencyOrder = "", HiddenCurrencies = "", HiddenCurrencyItems = "" });
        }
        ImGui.EndDisabled();
        if (currencyEditing) DetailNote(preferencesFailed ? TextKey.SaveFailed : TextKey.CurrencyEditNotice);
    }

    /// <summary>Cards side by side in as many columns as the width has room for. Each card goes to the shortest column, so the first ones are at the top from left to right.
    /// A long card takes the whole width and puts its lines side by side.</summary>
    private static void CardGrid(int count, Func<int, int> lines, Action<int, Vector2, float, int, int> draw)
    {
        var f = ImGui.GetFontSize(); var origin = ImGui.GetCursorScreenPos(); var width = ImGui.GetContentRegionAvail().X; var gap = MathF.Round(f * .5f);
        var columns = Math.Clamp((int)((width + gap) / (f * 16.5f + gap)), 1, 5); var one = MathF.Floor((width - gap * (columns - 1)) / columns); var ends = new float[columns];
        for (var i = 0; i < count; i++)
        {
            var total = lines(i); var full = columns > 1 && total >= 15; var inner = full ? columns : 1; var rows = (total + inner - 1) / inner; var column = 0;
            if (!full) for (var c = 1; c < columns; c++) if (ends[c] < ends[column] - 1) column = c;
            var top = full ? ends.Max() : ends[column]; draw(i, origin + new Vector2((one + gap) * column, top), full ? width : one, inner, rows);
            var end = top + CardHeight(rows) + gap; if (full) Array.Fill(ends, end); else ends[column] = end;
        }
        ImGui.SetCursorScreenPos(origin); ImGui.Dummy(new(width, Math.Max(1, ends.Max() - gap)));
    }

    // A card is narrower than a whole page, and its short lines still have room for a picture.
    private static float CardIcon(float width) => width >= ImGui.GetFontSize() * 14 ? MathF.Round(ImGui.GetFontSize() * IconRoom) : 0;
    private static float CardStep => MathF.Round(ImGui.GetFontSize() * 1.6f);
    private static float CardHead => MathF.Round(ImGui.GetFontSize() * 1.9f);
    private static float CardHeight(int rows) => CardHead + (rows == 0 ? 0 : CardStep * rows + MathF.Round(ImGui.GetFontSize() * .35f));

    private static void CardFrame(Vector2 at, float width, int rows, bool marked = false)
    {
        var draw = ImGui.GetWindowDrawList(); var end = at + new Vector2(width, CardHeight(rows));
        draw.AddRectFilled(at, end, Paint(LedgerColors.Border with { W = .16f }), 4); draw.AddRect(at, end, Paint(marked ? LedgerColors.Accent : LedgerColors.Border), 4);
        if (rows > 0) draw.AddLine(new(at.X + 1, at.Y + CardHead), new(end.X - 1, at.Y + CardHead), Paint(LedgerColors.Border));
    }

    // What can be opened has the same small arrow at its right end everywhere on this page.
    private static void OpenArrow(float right, float middle, Vector4 color)
    {
        var f = ImGui.GetFontSize(); var arm = f * .22f; var tip = new Vector2(right - f * .12f, middle); var draw = ImGui.GetWindowDrawList(); var thick = MathF.Max(1.5f, f * .11f);
        draw.AddLine(tip + new Vector2(-arm, -arm), tip, Paint(color), thick); draw.AddLine(tip + new Vector2(-arm, arm), tip, Paint(color), thick);
    }

    private void DrawCurrencies(LedgerBrowserState s, ImmutableArray<AssetHoldingTotal> all, Vector2 size)
    {
        var notes = Bozja(s); var (order, hidden, items) = (preferences.CurrencyOrder, preferences.HiddenCurrencies, preferences.HiddenCurrencyItems);
        if (currencyCardsOf.All != all || !ReferenceEquals(currencyCardsOf.Notes, notes) || currencyCardsOf.Order != order || currencyCardsOf.Hidden != hidden || currencyCardsOf.Items != items || currencyCardsOf.Editing != currencyEditing)
        { currencyCardsOf = (all, notes, order, hidden, items, currencyEditing); currencyCards = CurrencyCards(all, notes, order, hidden, items, currencyEditing); }
        var cards = currencyCards; var visible = BeginList(currencyEditing ? "CurrencyEditor" : "CurrencyList", size);
        try
        {
            if (!visible) return;
            if (cards.Length == 0) { DetailNote(TextKey.CurrencyAllHidden); return; }
            if (currencyEditing) { DrawCurrencyEditor(s, cards); return; }
            CardGrid(cards.Length, i => cards[i].Lines.Length, (i, at, width, inner, rows) =>
            {
                CardFrame(at, width, rows); CurrencyHead(cards[i], at, width);
                var part = MathF.Floor(width / inner); for (var n = 0; n < cards[i].Lines.Length; n++) DrawCurrency(s, cards[i].Lines[n], notes, new(at.X + part * (n / rows), at.Y + CardHead + CardStep * (n % rows)), part);
            });
        }
        finally { EndList(); }
    }

    private void CurrencyHead(CurrencyCard card, Vector2 at, float width)
    {
        var f = ImGui.GetFontSize(); var line = at.Y + (CardHead - f) / 2; var left = at.X + f * .5f; var right = at.X + width - f * .6f; var icon = CardIcon(width); var (name, symbol) = GroupName(card.Group.Kind);
        if (card.At is not null || card.Unseen)
        {
            // The note becomes shorter and then leaves before the name is cut. All of it is there when the line is pointed at.
            var note = card.At is { } seen ? string.Format(CultureInfo.CurrentCulture, T(TextKey.CurrencyRecorded), HomeTime(seen)) : T(TextKey.CurrencyNone); var room = right - left - icon - Wide(T(name)) - f;
            var word = Wide(note) <= room ? note : card.At is { } short_ && Wide(HomeTime(short_)) <= room ? HomeTime(short_) : "";
            if (word.Length > 0) { RightWord(right, line, word, LedgerColors.Muted); right -= Wide(word) + f; }
            EndPanel(at, new(width, CardHead)); if (ImGui.IsItemHovered()) ImGui.SetTooltip(note + "\n" + T(card.Unseen ? TextKey.CurrencyNoneNotice : TextKey.CurrencyRecordedNotice));
        }
        if (icon > 0) Mark(new(left, line), symbol, LedgerColors.Accent);
        Word(new(left + icon, line), Fit(T(name), right - left - icon), LedgerColors.Accent);
    }

    private void DrawCurrency(LedgerBrowserState s, CurrencyLine row, BozjaNotes notes, Vector2 at, float width)
    {
        var f = ImGui.GetFontSize(); var area = new Vector2(width, CardStep); var line = at.Y + (CardStep - f) / 2; var left = at.X + f * .5f; var right = at.X + width - f * .5f; var icon = CardIcon(width); var middle = at.Y + CardStep / 2;
        string name, amount, hint = ""; var (color, number) = (LedgerColors.Text, LedgerColors.Text); var asset = row.Item == 0 ? default : new AssetKey(AssetNamespace.Item, row.Item); var symbol = Symbol.None;
        if (row.Id == CurrencyLayout.Finds)
        {
            // This line leads to a page of its own, so it looks like a button.
            var from = at + new Vector2(f * .25f, 1); var box = new Vector2(width - f * .5f, CardStep - 2); ImGui.GetWindowDrawList().AddRectFilled(from, from + box, ImGui.GetColorU32(ImGuiCol.Button), 3);
            if (HomeArea("CurrencyFinds", from, box)) { ownedKey = FindsKey; ownedChart = null; }
            ImGui.GetWindowDrawList().AddRect(from, from + box, Paint(LedgerColors.Accent with { W = .55f }), 3); OpenArrow(right, middle, LedgerColors.Accent);
            (name, amount, symbol, hint) = (T(TextKey.LostFinds), notes.FindsAt is null ? T(TextKey.CurrencyOpen) : string.Format(CultureInfo.CurrentCulture, T(TextKey.OwnedKinds), notes.Kinds), Symbol.Flask, T(TextKey.LostFindsOpen));
        }
        else if (row.Id == CurrencyLayout.Mettle)
        {
            (name, symbol) = (T(TextKey.Mettle), Symbol.Prize);
            if (notes.Mettle is not { } mettle) (amount, hint, color, number) = ("-", T(TextKey.MettleNone), LedgerColors.Muted, LedgerColors.Muted);
            else (amount, hint) = (Num(mettle), string.Format(CultureInfo.CurrentCulture, T(TextKey.LostFindsSeen), HomeTime(notes.MettleAt!.Value)) + (notes.Needed > 0 ? "\n" + string.Format(CultureInfo.CurrentCulture, T(TextKey.MettleNeeded), notes.Needed) : ""));
        }
        else if (row.Holding is { } holding)
        {
            var key = HoldingKey(holding); asset = holding.Asset; if (key == ownedKey) Chosen(at, area);
            if (HomeArea("Currency" + key, at, area)) { ownedKey = ownedKey == key ? "" : key; ownedChart = null; }
            OpenArrow(right, middle, LedgerColors.Muted); hint = T(TextKey.CurrencyChoose);
            (name, amount) = (AssetCaption(asset, holding.Name, s), OwnedAmount(holding)); if (holding.KnownQuantity is null or 0 || holding.Locations.Any(LedgerViews.LastSeen)) number = LedgerColors.Muted;
        }
        else (name, amount, hint, color, number) = (AssetCaption(asset, "Item " + row.Item.ToString(CultureInfo.InvariantCulture), s), row.Never ? "0" : "-", T(row.Never ? TextKey.CurrencyNever : TextKey.CurrencyNoneNotice), LedgerColors.Muted, LedgerColors.Muted);
        // Every amount ends before the arrow, with or without one, so that they stand below each other.
        right -= f * .8f; RightWord(right, line, amount, number); right -= Wide(amount) + f * .6f;
        if (icon > 0) { if (symbol == Symbol.None) Picture(new(left, line), asset); else Mark(new(left, line), symbol, symbol == Symbol.Flask ? LedgerColors.Accent : LedgerColors.Muted); }
        var fitted = Fit(name, right - left - icon); Word(new(left + icon, line), fitted, color); EndPanel(at, area);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(fitted == name ? hint : name + "\n" + hint);
    }

    // Edit mode ----------------------------------------------------------------------------------------
    // The same cards at the same places. What is checked is shown, and a title is pulled to another card or moved one place by its arrows.
    private void DrawCurrencyEditor(LedgerBrowserState s, CurrencyCard[] cards)
    {
        var f = ImGui.GetFontSize(); var away = CurrencyLayout.Parse(preferences.HiddenCurrencies); var gone = CurrencyLayout.ParseItems(preferences.HiddenCurrencyItems); var kinds = cards.Select(card => card.Group.Kind).ToArray();
        CurrencyGroupKind? target = null; var mouse = ImGui.GetMousePos(); var released = currencyDragged is not null && !ImGui.IsMouseDown(ImGuiMouseButton.Left);
        // The lines of a hidden group are not there, so what is used is together.
        CardGrid(cards.Length, i => away.Contains(kinds[i]) ? 0 : cards[i].Lines.Length, (i, at, width, inner, rows) =>
        {
            var card = cards[i]; var kind = kinds[i]; var shown = !away.Contains(kind); var (name, symbol) = GroupName(kind); var end = at + new Vector2(width, CardHeight(rows));
            var over = currencyDragged is { } pulled && pulled != kind && ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && mouse.X >= at.X && mouse.X < end.X && mouse.Y >= at.Y && mouse.Y < end.Y; if (over) target = kind;
            CardFrame(at, width, rows, over || currencyDragged == kind);
            var line = at.Y + (CardHead - f) / 2; var icon = CardIcon(width); var box = MathF.Round(f * 1.5f); var left = at.X + f * .4f; var right = at.X + width - f * .3f;
            void Arrow(int by, string id, TextKey hint)
            {
                right -= box; var from = new Vector2(right, at.Y + (CardHead - box) / 2); if (i + by < 0 || i + by >= kinds.Length) return;
                if (HomeArea(id + kind, from, new(box))) SavePreferences(preferences with { CurrencyOrder = CurrencyLayout.Move(kinds, kind, by) });
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(hint));
                var middle = from + new Vector2(box / 2); var arm = f * .26f * by; var draw = ImGui.GetWindowDrawList(); var tip = middle + new Vector2(arm * .6f, 0); var thick = MathF.Max(1.5f, f * .13f);
                draw.AddLine(tip + new Vector2(-arm, -arm), tip, Paint(LedgerColors.Text), thick); draw.AddLine(tip + new Vector2(-arm, arm), tip, Paint(LedgerColors.Text), thick);
            }
            Arrow(1, "CurrencyLater", TextKey.CurrencyDown); Arrow(-1, "CurrencyEarlier", TextKey.CurrencyUp);
            if (Check("CurrencyToggle" + kind, new(left, at.Y), CardHead, shown)) SavePreferences(preferences with { HiddenCurrencies = CurrencyLayout.Toggle(preferences.HiddenCurrencies, kind) });
            left += f * 1.7f; var title = new Vector2(right - left, CardHead); HomeArea("CurrencyTitle" + kind, new(left, at.Y), title);
            if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left)) currencyDragged = kind; else if (ImGui.IsItemHovered() && currencyDragged is null) ImGui.SetTooltip(T(TextKey.CurrencyPull));
            if (icon > 0) Mark(new(left, line), symbol, shown ? LedgerColors.Accent : LedgerColors.Muted);
            Word(new(left + icon, line), Fit(T(name), right - left - icon), shown ? LedgerColors.Accent : LedgerColors.Muted);
            if (rows == 0) return;
            var part = MathF.Floor(width / inner);
            for (var n = 0; n < card.Lines.Length; n++) DrawCurrencyChoice(s, card.Lines[n], !gone.Contains(card.Lines[n].Id), new(at.X + part * (n / rows), at.Y + CardHead + CardStep * (n % rows)), part);
        });
        if (currencyDragged is not { } moved) return;
        // Near the upper or lower edge the list moves along, so that a group that is not in sight can be reached.
        float top = ImGui.GetWindowPos().Y, bottom = top + ImGui.GetWindowSize().Y, edge = f * 2, move = mouse.Y < top + edge ? -1 : mouse.Y > bottom - edge ? 1 : 0;
        if (move != 0) ImGui.SetScrollY(Math.Clamp(ImGui.GetScrollY() + move * f * 24 * Math.Min(ImGui.GetIO().DeltaTime, .1f), 0, ImGui.GetScrollMaxY()));
        ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
        if (!released) { var label = T(GroupName(moved).Name); ImGui.SetTooltip(label); return; }
        currencyDragged = null;
        if (target is { } place) SavePreferences(preferences with { CurrencyOrder = CurrencyLayout.Move(kinds, moved, Array.IndexOf(kinds, place) - Array.IndexOf(kinds, moved)) });
    }

    private void DrawCurrencyChoice(LedgerBrowserState s, CurrencyLine row, bool shown, Vector2 at, float width)
    {
        var f = ImGui.GetFontSize(); var line = at.Y + (CardStep - f) / 2; var left = at.X + f * .4f; var icon = CardIcon(width); var asset = row.Item == 0 ? default : new AssetKey(AssetNamespace.Item, row.Item);
        // The whole line changes the check, not only the small box.
        if (HomeArea("CurrencyItem" + row.Id + ":", at, new(width, CardStep))) SavePreferences(preferences with { HiddenCurrencyItems = CurrencyLayout.ToggleItem(preferences.HiddenCurrencyItems, row.Id) });
        var name = row.Id == CurrencyLayout.Mettle ? T(TextKey.Mettle) : row.Id == CurrencyLayout.Finds ? T(TextKey.LostFinds) : AssetCaption(asset, row.Holding?.Name ?? "Item " + row.Id, s);
        CheckBox(new(left, at.Y), CardStep, shown); left += f * 1.7f;
        if (icon > 0) { if (row.Item != 0) Picture(new(left, line), asset); else Mark(new(left, line), row.Id == CurrencyLayout.Finds ? Symbol.Flask : Symbol.Prize, LedgerColors.Muted); }
        var fitted = Fit(name, at.X + width - f * .4f - left - icon); if (fitted != name && ImGui.IsItemHovered()) ImGui.SetTooltip(name);
        Word(new(left + icon, line), fitted, shown ? LedgerColors.Text : LedgerColors.Muted);
    }

    private static bool Check(string id, Vector2 at, float height, bool on) { var f = ImGui.GetFontSize(); var pressed = HomeArea(id, at, new(f * 1.6f, height)); CheckBox(at, height, on); return pressed; }

    private static void CheckBox(Vector2 at, float height, bool on)
    {
        var f = ImGui.GetFontSize(); var box = MathF.Round(f * 1.05f); var from = Vector2.Round(at + new Vector2(f * .25f, (height - box) / 2)); var to = from + new Vector2(box); var draw = ImGui.GetWindowDrawList();
        draw.AddRect(from, to, Paint(on ? LedgerColors.Accent : LedgerColors.Muted), 2); if (!on) return;
        var thick = MathF.Max(1.5f, f * .14f); Vector2 a = from + new Vector2(box * .22f, box * .52f), b = from + new Vector2(box * .42f, box * .73f), c = from + new Vector2(box * .79f, box * .28f);
        draw.AddLine(a, b, Paint(LedgerColors.Accent), thick); draw.AddLine(b, c, Paint(LedgerColors.Accent), thick);
    }

    // The lost actions ---------------------------------------------------------------------------------
    private void DrawLostFinds(BozjaNotes notes, Vector2 size)
    {
        var f = ImGui.GetFontSize(); var visible = BeginList("LostFinds", size);
        try
        {
            if (!visible) return;
            MarkedTitle(T(TextKey.LostFinds), (Symbol.Flask, LedgerColors.Accent));
            if (notes.FindsAt is null) { DetailNote(TextKey.LostFindsNone); return; }
            string Seen(TextKey place, DateTimeOffset? at) => T(place) + " " + (at is { } seen ? string.Format(CultureInfo.CurrentCulture, T(TextKey.LostFindsSeen), HomeTime(seen)) : T(TextKey.LostFindsUnread));
            ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Muted); ViewParagraph(Seen(TextKey.LostFindsStored, notes.StoredAt) + " · " + Seen(TextKey.LostFindsCarried, notes.CarriedAt)); ImGui.PopStyleColor();
            if (notes.StoredAt is null) DetailNote(TextKey.LostFindsNone);
            if (notes.Kinds == 0) { DetailNote(TextKey.LostFindsEmpty); return; }
            ImGui.Dummy(new(1, f * .3f));
            var named = (capture.LostFinds.IsDefault ? [] : capture.LostFinds).ToDictionary(row => row.Action); var stored = notes.Stored.ToDictionary(row => row.Action, row => row.Count); var carried = notes.Carried.ToDictionary(row => row.Action, row => row.Count);
            var groups = stored.Keys.Union(carried.Keys).Select(id => (Id: id, Name: named.GetValueOrDefault(id))).OrderBy(row => row.Name?.Kind ?? uint.MaxValue).ThenBy(row => row.Name?.Order ?? 0).ThenBy(row => row.Id).GroupBy(row => row.Name?.KindName ?? "").Select(group => (group.Key, Rows: group.ToArray())).ToArray();
            string[] titles = [T(TextKey.LostFindsStored), T(TextKey.LostFindsCarried)]; var cell = Math.Max(f * 2.4f, titles.Max(Wide)) + f * .6f;
            CardGrid(groups.Length, i => groups[i].Rows.Length, (i, at, width, inner, rows) =>
            {
                CardFrame(at, width, rows); var (title, list) = groups[i]; var part = MathF.Floor(width / inner); var head = at.Y + (CardHead - f) / 2;
                for (var n = 0; n < inner; n++) { var end = at.X + part * (n + 1) - f * .5f; RightWord(end, head, titles[1], LedgerColors.Muted); RightWord(end - cell, head, titles[0], LedgerColors.Muted); }
                Word(new(at.X + f * .5f, head), Fit(title.Length > 0 ? title : T(TextKey.OwnedOther), part - f - cell * 2), LedgerColors.Accent);
                for (var n = 0; n < list.Length; n++)
                {
                    var from = new Vector2(at.X + part * (n / rows), at.Y + CardHead + CardStep * (n % rows)); var y = from.Y + (CardStep - f) / 2; var end = from.X + part - f * .5f; var id = list[n].Id;
                    void Amount(float right, Dictionary<uint, int> place, bool known) { var count = place.GetValueOrDefault(id); RightWord(right, y, known ? Num(count) : "-", count == 0 ? LedgerColors.Muted : LedgerColors.Text); }
                    Amount(end, carried, notes.CarriedAt is not null); Amount(end - cell, stored, notes.StoredAt is not null);
                    var name = list[n].Name is { Name.Length: > 0 } known ? known.Name : "Action " + id.ToString(CultureInfo.InvariantCulture); var fitted = Fit(name, part - f - cell * 2); Word(new(from.X + f * .5f, y), fitted, LedgerColors.Text);
                    if (fitted != name) { EndPanel(from, new(part, CardStep)); if (ImGui.IsItemHovered()) ImGui.SetTooltip(name); }
                }
            });
        }
        finally { EndList(); }
    }

    private static (TextKey Name, Symbol Symbol) GroupName(CurrencyGroupKind kind) => kind switch
    {
        CurrencyGroupKind.Crescent => (TextKey.CurrencyCrescent, Symbol.Map), CurrencyGroupKind.Bozja => (TextKey.CurrencyBozja, Symbol.Map), CurrencyGroupKind.Cosmic => (TextKey.CurrencyCosmic, Symbol.Map),
        CurrencyGroupKind.Island => (TextKey.CurrencyIsland, Symbol.Map), CurrencyGroupKind.Common => (TextKey.CurrencyCommon, Symbol.Coins), CurrencyGroupKind.Scrips => (TextKey.CurrencyScrips, Symbol.Craft),
        CurrencyGroupKind.Hunts => (TextKey.CurrencyHunts, Symbol.Enemy), CurrencyGroupKind.Pvp => (TextKey.CurrencyPvp, Symbol.Shield), CurrencyGroupKind.GoldSaucer => (TextKey.CurrencyGoldSaucer, Symbol.Dice),
        CurrencyGroupKind.Variant => (TextKey.CurrencyVariant, Symbol.Duty), CurrencyGroupKind.Tribes => (TextKey.CurrencyTribes, Symbol.Hand), _ => (TextKey.CurrencyOther, Symbol.Wallet)
    };
}
