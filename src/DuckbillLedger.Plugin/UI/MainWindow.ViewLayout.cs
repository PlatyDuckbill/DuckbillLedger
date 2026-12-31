using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private void ViewParagraph(string value, float right = 0)
    {
        // Leave a small right inset for fractional glyph advances at scaled font sizes.
        ImGui.PushTextWrapPos(ImGui.GetCursorPos().X + Math.Max(1, ImGui.GetContentRegionAvail().X - 4 - right));
        try { ImGui.TextUnformatted(value); }
        finally { ImGui.PopTextWrapPos(); }
    }

    private void ViewHelp(TextKey notice)
    {
        GameThemeChrome.SmallButton(T(TextKey.ViewHelp) + "###Help" + notice);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(notice));
    }

    private void ViewSameLine(TextKey next)
    {
        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        WorkspaceSameLine(next, right);
    }

    private bool ViewCombo(TextKey label, string id, ref int selected, string[] options)
    {
        ImGui.TextDisabled(T(label));
        ImGui.SetNextItemWidth(Math.Max(1, Math.Min(ImGui.GetContentRegionAvail().X, ImGui.GetFontSize()*22)));
        return GameThemeChrome.Combo("###"+id, ref selected, options, options.Length);
    }

    private bool ViewInput(TextKey label, string id, ref string value, int length)
    {
        ImGui.TextDisabled(T(label));
        ImGui.SetNextItemWidth(-1);
        return ImGui.InputText("###"+id, ref value, length);
    }

    private bool BeginViewPanel(string id, Vector2 size)
    {
        ImGui.PushStyleColor(ImGuiCol.ChildBg,LedgerColors.Panel);
        ImGui.PushStyleColor(ImGuiCol.Border,LedgerColors.Border);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding,8f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding,new Vector2(12,10));
        return ImGui.BeginChild(id,size,true,ImGuiWindowFlags.HorizontalScrollbar);
    }

    private void EndViewPanel()
    {
        ImGui.EndChild(); ImGui.PopStyleVar(2); ImGui.PopStyleColor(2);
    }

    private float ViewTableHeight(int rows, int maximum = 12) =>
        Math.Max(ImGui.GetFrameHeight()*3, Math.Min(ImGui.GetContentRegionAvail().Y,
            (Math.Clamp(rows,2,maximum)+1)*(ImGui.GetFrameHeight()+ImGui.GetStyle().CellPadding.Y*2)+ImGui.GetStyle().ScrollbarSize));

    private float ViewColumn(TextKey key,float characters) => Math.Max(ImGui.CalcTextSize(T(key)).X,ImGui.GetFontSize()*characters);

    // Fit a column to the rows being shown. The old fixed width is now the upper
    // limit, so names and amounts stay visible in a narrow window.
    private float ViewFit(TextKey header, float maximum, IEnumerable<string> cells, bool button = false)
    {
        var padding = button ? ImGui.GetStyle().FramePadding.X*2 : 0;
        var limit = ViewColumn(header, maximum);
        var width = ImGui.CalcTextSize(T(header)).X;
        foreach (var cell in cells)
        {
            width = Math.Max(width, ImGui.CalcTextSize(cell).X + padding);
            if (width >= limit) return limit;
        }
        return MathF.Ceiling(width) + 1;
    }

    // Measuring every cell on every frame costs more than drawing the rows. Reuse
    // widths for the same saved page. Item names can arrive just after a page opens,
    // so measure again after 30 frames and then at doubling intervals up to 480.
    private readonly Dictionary<string, (WeakReference<object> Page, float Font, string Language, int Frame, int Wait, float[] Widths)> viewWidths = [];
    private float[] ViewWidths(string table, object page, Func<float[]> measure)
    {
        var font = ImGui.GetFontSize();
        var frame = ImGui.GetFrameCount();
        var language = T(TextKey.RelatedHistory);
        var wait = 30;
        if (viewWidths.TryGetValue(table, out var saved) && saved.Page.TryGetTarget(out var shown) && ReferenceEquals(shown, page) && saved.Font == font &&
            saved.Language == language && frame >= saved.Frame)
        {
            if (frame - saved.Frame < saved.Wait) return saved.Widths;
            wait = Math.Min(saved.Wait * 2, 480);
        }
        var widths = measure();
        viewWidths[table] = (new(page), font, language, frame, wait, widths);
        return widths;
    }

    // Rows can differ in height, so a list clipper doesn't fit. Every row is drawn once
    // to learn its height. After that, rows out of view only keep their space. This also
    // stops the list from changing height while scrolling with a fractional font size.
    private sealed class ViewRowSet(float[] widths, int count)
    {
        private readonly float[] heights = new float[count];
        private float top;
        public float[] Widths => widths;
        public int Count => count;

        // Starts the row and its first column. False means its cells can't be seen.
        public bool Next(int index)
        {
            ImGui.TableNextRow(ImGuiTableRowFlags.None, heights[index]);
            ImGui.TableNextColumn();
            var y = ImGui.GetCursorScreenPos().Y;
            // A late name can add a line. Ignore the one or two pixels that rounding adds.
            if (index > 0 && (heights[index - 1] == 0 || y - top > heights[index - 1] + 3)) heights[index - 1] = Math.Max(0, y - top);
            top = y;
            var height = heights[index];
            if (height == 0) return true;
            // Keep one extra row on each side for keyboard and gamepad movement.
            var view = ImGui.GetWindowPos().Y;
            return y + height * 2 >= view && y - height * 2 <= view + ImGui.GetWindowHeight();
        }
    }

    private readonly Dictionary<string, ViewRowSet> viewRows = [];
    // New widths can wrap text differently, so they also start new heights.
    private ViewRowSet ViewRows(string table, float[] widths, int count)
    {
        if (!viewRows.TryGetValue(table, out var rows) || !rows.Widths.AsSpan().SequenceEqual(widths) || rows.Count != count)
            viewRows[table] = rows = new(widths, count);
        return rows;
    }

    // All times in a list share one format, so one sample with the widest digit is enough.
    private static string ViewDigits(string sample)
    {
        var widest = (char)('0' + Enumerable.Range(0,10).MaxBy(digit => ImGui.CalcTextSize(digit.ToString(CultureInfo.InvariantCulture)).X));
        return new([.. sample.Select(c => char.IsDigit(c) ? widest : c)]);
    }

    // A combo can remain open between clicks with no active item.
    private bool ViewCanRefresh() => !ImGui.IsAnyItemActive() && !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopup) &&
        !ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseReleased(ImGuiMouseButton.Left);

    private void ViewQuality(string value, bool attention)
        => ImGui.TextColored(attention?LedgerColors.Muted:LedgerColors.Text,value);

    private static string ViewInline(string value) => value.Replace('\r',' ').Replace('\n',' ');
}
