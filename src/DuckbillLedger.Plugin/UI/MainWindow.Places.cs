using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

// Where the income of a period was received. Pressing a place shows its sources below it.
internal sealed partial class MainWindow
{
    private readonly HashSet<(uint Territory, uint Duty)> openPlaces = [];
    private WeakReference<DashboardSnapshot>? placesAttempt;

    private static (uint Territory, uint Duty) PlaceKey(CapturePlace? place) => place is not { } known ? default : known.Duty > 0 ? (0, known.Duty) : (known.Territory, 0);

    private void DrawPlaces(LedgerBrowserState s)
    {
        var f = ImGui.GetFontSize(); var money = s.MoneyFlow!; var view = s.Dashboard!;
        if (s.MoneyPlaces is not { } page || !page.Matches(money))
        {
            if (!s.Busy && s.Error is null && !MatchesRequestSnapshot(placesAttempt, view) && browser.TryLoadMoneyPlaces(s)) placesAttempt = CaptureRequestSnapshot(view);
            ImGui.TextDisabled(T(TextKey.HomeLoading)); return;
        }
        if (page.Rows.Length == 0) { HomeEmptyPanel(T(money.LastBalance is null ? TextKey.HomeNoRecords : TextKey.HomeNoIncome)); return; }
        var total = page.Income; var lines = new List<(MoneyPlaceRow Row, MoneySourceRow? Source)>();
        foreach (var row in page.Rows)
        {
            lines.Add((row, null));
            if (openPlaces.Contains(PlaceKey(row.Place))) lines.AddRange((preferences.CombineSources ? row.GroupedSources() : row.Sources).OrderByDescending(source => source.Income(true)).Select(source => (row, (MoneySourceRow?)source)));
        }
        var full = ImGui.GetContentRegionAvail().X; var step = MathF.Round(f * 1.8f);
        var visible = BeginList("PlaceList", new(full, Math.Max(f * 8, ImGui.GetContentRegionAvail().Y - 2)));
        try
        {
            if (!visible) return;
            var width = ImGui.GetContentRegionAvail().X; var share = Math.Max(Wide("100%"), Wide(T(TextKey.AnalysisShare))); var amount = Math.Max(Wide(T(TextKey.HomeIncome)), Wide(Num(total))); var gap = f * 1.1f;
            var icon = IconWidth(width); var shares = width - f * 1.6f - icon - amount - share - gap * 2 >= f * 8;
            // The first line has the sum that the other pages show as the income of this period.
            var head = ImGui.GetCursorScreenPos(); var y = head.Y + (step - f) / 2; var right = head.X + width - f * .3f;
            void Numbers(float line, long value, Vector4 color)
            {
                var end = right; if (shares) { RightWord(end, line, Share(value, total), LedgerColors.Muted); end -= share + gap; }
                RightWord(end, line, Num(value), color);
            }
            Word(new(head.X + f * .3f, y), T(TextKey.PlacesTotal), LedgerColors.Muted); Numbers(y, total, LedgerColors.Income);
            ImGui.Dummy(new(width, step)); if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.PlacesNotice));
            ListRows(lines.Count, step, i =>
            {
                var (row, source) = lines[i]; var at = ImGui.GetCursorScreenPos(); var size = new Vector2(width, step); var line = at.Y + (step - f) / 2; var key = PlaceKey(row.Place); var id = $"{key.Territory}:{key.Duty}";
                var left = at.X + f * .3f; var end = right - (shares ? share + gap : 0) - amount - gap;
                if (source is null)
                {
                    var open = openPlaces.Contains(key);
                    if (HomeArea("Place" + id, at, size) && !openPlaces.Remove(key)) openPlaces.Add(key);
                    var name = row.Place is null ? T(TextKey.PlacesUnknown) : places.Display(row.Place) is { Length: > 0 } known ? known : T(TextKey.PlacesUnnamed);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(row.Place is null ? T(TextKey.PlacesUnknownNotice) : Wide(name) > end - left - f - icon ? name + "\n" + T(TextKey.PlacesPick) : T(TextKey.PlacesPick));
                    var draw = ImGui.GetWindowDrawList(); var middle = new Vector2(left + f * .35f, line + f * .5f); var arm = f * .24f;
                    if (open) draw.AddTriangleFilled(middle + new Vector2(-arm, -arm * .6f), middle + new Vector2(arm, -arm * .6f), middle + new Vector2(0, arm * .8f), Paint(LedgerColors.Muted));
                    else draw.AddTriangleFilled(middle + new Vector2(-arm * .6f, -arm), middle + new Vector2(arm * .8f, 0), middle + new Vector2(-arm * .6f, arm), Paint(LedgerColors.Muted));
                    left += f; if (icon > 0) Mark(new(left, line), row.Place is null ? LedgerSymbols.Unknown : row.Place is { Duty: > 0 } ? LedgerSymbols.Duty : (Symbol.Map, LedgerSymbols.Of(FlowCause.MapDeciphered).Color));
                    Word(new(left + icon, line), Fit(name, end - left - icon), row.Place is null ? LedgerColors.Muted : LedgerColors.Text); Numbers(line, row.Income, row.Place is null ? LedgerColors.Muted : LedgerColors.Income);
                }
                else
                {
                    left += f + (icon > 0 ? icon : f * .8f); if (icon > 0) Mark(new(left, line), LedgerSymbols.Of(source.Cause, source.Group));
                    Word(new(left + icon, line), Fit(Source(source.Cause, source.Group), end - left - icon), LedgerColors.Muted); Numbers(line, source.Income(true), LedgerColors.Muted);
                }
                EndPanel(at, size);
            });
        }
        finally { EndList(); }
    }
}
