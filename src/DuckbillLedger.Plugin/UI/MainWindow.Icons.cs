using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

// Symbols and item pictures. They only repeat what the words say, and they leave first when a window has no room.
internal sealed partial class MainWindow
{
    private readonly ILedgerIcons icons;

    /// <summary>The room that a symbol or a picture takes before a word, in font sizes.</summary>
    private const float IconRoom = 1.55f;
    private static bool Roomy(float width) => width >= ImGui.GetFontSize() * 18;
    private static float IconWidth(float width) => Roomy(width) ? MathF.Round(ImGui.GetFontSize() * IconRoom) : 0;

    /// <summary>A symbol in the middle of its room, on the line of a word that starts at the same height.</summary>
    private unsafe void Mark(Vector2 at, Symbol symbol, Vector4 color)
    {
        var font = icons.Symbols; if (symbol == Symbol.None || font.IsNull) return;
        var glyph = font.FindGlyphNoFallback((ushort)symbol); if (glyph == null) return;
        // Symbols have different widths. The drawn part is put in the middle, and a wide one becomes a little smaller.
        var f = ImGui.GetFontSize(); float wide = glyph->X1 - glyph->X0, tall = glyph->Y1 - glyph->Y0; if (wide <= 0 || tall <= 0) return;
        var scale = Math.Min(f * .86f / tall, f * 1.12f / wide); var middle = at + new Vector2(f * .6f, f * .52f);
        ImGui.GetWindowDrawList().AddText(font, font.FontSize * scale, middle - new Vector2(glyph->X0 + glyph->X1, glyph->Y0 + glyph->Y1) / 2 * scale, Paint(color), ((char)symbol).ToString());
    }
    private void Mark(Vector2 at, (Symbol Symbol, Vector4 Color) mark) => Mark(at, mark.Symbol, mark.Color);

    /// <summary>The picture of an item, as tall as the line allows. An empty place keeps the words where they are while it loads.</summary>
    private void Picture(Vector2 at, AssetKey asset, float size = 1)
    {
        var f = ImGui.GetFontSize(); var box = MathF.Round(f * 1.25f * size); var from = Vector2.Round(at + new Vector2(0, size > 1 ? 0 : (f - box) / 2)); var to = from + new Vector2(box);
        if (icons.TryItem(asset, out var picture)) ImGui.GetWindowDrawList().AddImage(picture, from, to, Vector2.Zero, Vector2.One, Paint(Vector4.One));
        else ImGui.GetWindowDrawList().AddRectFilled(from, to, Paint(LedgerColors.Border with { W = .25f }), 2);
    }

    /// <summary>A wrapped title with a symbol before it.</summary>
    private void MarkedTitle(string title, (Symbol Symbol, Vector4 Color) mark, float right = 0)
    {
        var room = MathF.Round(ImGui.GetFontSize() * IconRoom); Mark(ImGui.GetCursorScreenPos(), mark);
        ImGui.Indent(room); try { ViewParagraph(title, right); } finally { ImGui.Unindent(room); }
    }

    private void Section(Symbol symbol, TextKey title)
    {
        var room = MathF.Round(ImGui.GetFontSize() * IconRoom); Mark(ImGui.GetCursorScreenPos() + new Vector2(0, ImGui.GetStyle().ItemSpacing.Y), symbol, LedgerColors.Muted);
        ImGui.Indent(room); try { GameThemeChrome.SectionLabel(T(title)); } finally { ImGui.Unindent(room); }
    }

    // The same order as RecordName, so that a line never has the symbol of another name.
    private static (Symbol Symbol, Vector4 Color) RecordMark(LedgerActivity row)
    {
        if (row.Storage is not null) return (Symbol.Clothes, LedgerColors.Muted);
        if (StoreMove(row) is not null) return LedgerSymbols.Of(row.Cause);
        if (row.TradedElsewhere) return LedgerSymbols.Of(row.TradedAs);
        if (FromDuty(row)) return LedgerSymbols.Duty;
        if (OneStep(row) is { } step) return LedgerSymbols.Of(step switch { TextKey.Desynthesis => FlowCause.DesynthesisInput, TextKey.AetherialReduction => FlowCause.ReductionInput, _ => Opened(row) });
        if (row.BoughtArrival) return LedgerSymbols.Of(FlowCause.MarketPurchase);
        if (row.UnresolvedAmount is not null) return LedgerSymbols.Unknown;
        if (row.SelectedMoney is { Cause: not FlowCause.Unspecified } money) return LedgerSymbols.Of(money.Cause, money.Group);
        if (OnlyItemsKnown(row)) return LedgerSymbols.Unknown;
        if (row.Cause != FlowCause.Unspecified) return LedgerSymbols.Of(row.Cause);
        if (!row.Causes.IsDefaultOrEmpty)
        {
            if (MoneySourceGroups.Of(BesideItems(row)) == MoneySourceGroup.Duty) return LedgerSymbols.Duty;
            if (TradedBoth(row)) return LedgerSymbols.Of(FlowCause.Received);
            if (TogetherCause(row) is { } main) return LedgerSymbols.Of(main);
            if (row.Causes.Length > 1) return (Symbol.Many, LedgerColors.Muted);
        }
        if (UnknownGil(row)) return LedgerSymbols.Unknown;
        if (row.ObservationKind == QuantityObservationKind.Baseline || row.Kind == "Baseline") return (Symbol.Start, LedgerColors.Muted);
        return row.Kind switch { "Equipment" => (Symbol.Shield, LedgerColors.Muted), "Gap" => (Symbol.Warning, LedgerColors.Muted), "Evidence" or "Annotation" or "UserLink" => (Symbol.Note, LedgerColors.Muted), _ => LedgerSymbols.Unknown };
    }

    private static (Symbol Symbol, Vector4 Color) ItemMark(LedgerActivity row, ActivityAmount item) => !row.ItemCauses.TryGetValue(item.Asset, out var cause) ? row.Place is { Duty: > 0 } ? LedgerSymbols.Duty : LedgerSymbols.Unknown :
        cause == FlowCause.ItemObtained && row.Place is { Duty: > 0 } ? LedgerSymbols.Duty : LedgerSymbols.Of(cause);

    private static Symbol PlaceSymbol(OwnedPlace place) => place switch
    {
        OwnedPlace.Bag => Symbol.Bag, OwnedPlace.Currency => Symbol.Wallet, OwnedPlace.Crystal => Symbol.Crystal, OwnedPlace.Armoury => Symbol.Shield, OwnedPlace.Equipped => Symbol.Person,
        OwnedPlace.Dresser or OwnedPlace.Cabinet => Symbol.Clothes, OwnedPlace.KeyItems => Symbol.Key, OwnedPlace.Retainer => Symbol.Retainer, _ => Symbol.Box
    };

    /// <summary>One part of a line of items. A name of something else has no asset.</summary>
    private readonly record struct ItemText(string Text, AssetKey? Asset = null);

    /// <summary>As many items as there is room for, and the number of the others. Returns the width that was used.</summary>
    private float DrawItems(Vector2 at, IReadOnlyList<ItemText> items, float width, Vector4 color, bool pictures, string after = "")
    {
        if (items.Count == 0 || width <= 0) return 0;
        if (!pictures) { var line = FitItems([.. items.Select(item => item.Text)], width - Wide(after)) + after; Word(at, line, color); return Wide(line); }
        var f = ImGui.GetFontSize(); var room = MathF.Round(f * IconRoom); var gap = f * .8f;
        // A picture never costs letters, or an item that would have its place without it.
        var words = items.Sum(item => Wide(item.Text)) + Wide(", ") * (items.Count - 1) + Wide(after); var full = words + items.Count(item => item.Asset is not null) * room + (gap - Wide(", ")) * (items.Count - 1);
        // When every word fits, but not every picture, the first items keep theirs. The line then starts like the others.
        if (full > width && words + room <= width)
        {
            var left = (int)((width - words) / room); var place = at.X;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Asset is { } shown && left > 0) { left--; Picture(new(place, at.Y), shown); place += room; }
                var text = items[i].Text + (i < items.Count - 1 ? ", " : after); Word(new(place, at.Y), text, color); place += Wide(text);
            }
            return place - at.X;
        }
        if (full > width && (words <= width || items[0].Asset is not null && room + Wide(items[0].Text) + (items.Count > 1 ? gap + Wide(Others(items.Count - 1)) : 0) + Wide(after) > width)) return DrawItems(at, items, width, color, false, after);
        var parts = items.Select(item => Wide(item.Text) + (item.Asset is null ? 0 : room)).ToArray();
        // The first part stays also when it has to be cut.
        var count = items.Count; float Rest(int shown) => shown < items.Count ? gap + Wide(Others(items.Count - shown)) : 0;
        var used = parts.Sum() + gap * (count - 1);
        while (count > 1 && used + Rest(count) + Wide(after) > width) { count--; used -= parts[count] + gap; }
        var x = at.X; var others = count < items.Count; var end = at.X + width - Rest(count) - Wide(after);
        // With very little room, a part of the first name says more than the number of the others.
        if (others && count == 1 && end - x < f * 5) { others = false; end = at.X + width - Wide(after); }
        for (var i = 0; i < count; i++)
        {
            if (i > 0) x += gap;
            if (items[i].Asset is { } asset) { Picture(new(x, at.Y), asset); x += room; }
            var text = Fit(items[i].Text, end - x); Word(new(x, at.Y), text, color); x += Wide(text);
        }
        if (others) { x += gap; var more = Others(items.Count - count); Word(new(x, at.Y), more, LedgerColors.Muted); x += Wide(more); }
        if (after.Length > 0) { Word(new(x, at.Y), after, color); x += Wide(after); }
        return x - at.X;
        string Others(int number) => string.Format(CultureInfo.CurrentCulture, T(TextKey.HomeMoreItems), number);
    }
}
