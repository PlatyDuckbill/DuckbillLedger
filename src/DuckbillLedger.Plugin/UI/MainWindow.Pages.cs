using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    // One page is drawn at a time, and every page uses the scroll position of the window it is in.
    private string page = "Dashboard";
    private float pageScroll, historyReturnScroll, pageBottom;
    private float? nextScroll;
    private string? shownPage;
    private readonly Dictionary<string, float> pageScrolls = [];

    /// <summary>The user chose a page. It opens where it was left.</summary>
    private void GoTo(string id)
    {
        homeRequest = null;
        if (id == page) { nextScroll = 0; return; }
        pageScrolls[page] = pageScroll;
        page = id;
        nextScroll = pageScrolls.GetValueOrDefault(id);
    }

    // Call this inside the scrolling window, before the page. The page is drawn from this
    // frame, so its own height limits the new position.
    private void SelectPage()
    {
        pageScroll = ImGui.GetScrollY();
        if (historyReturnTab is { } origin)
        {
            page = origin; nextScroll = historyReturnScroll; historyReturnTab = null;
        }
        else if (openHistory || openBalances)
        {
            var target = openHistory ? "History" : "Statistics";
            if (target != page) pageScrolls[page] = pageScroll;
            page = target; nextScroll = 0;
        }
        openHistory = openBalances = false;
        if (nextScroll is { } position) { ImGui.SetScrollY(position); nextScroll = null; }
    }

    private void ShowPage(string id, LedgerBrowserState s, Action draw)
    {
        if (page != id) return;
        draw();
        KeepPageHeight(id, s);
    }

    // A page can be shorter while it loads, or when a button ends drawing early.
    // Keep its height until then, or the window would scroll up and stay there.
    private void KeepPageHeight(string id, LedgerBrowserState s)
    {
        var bottom = ImGui.GetCursorPosY();
        if (id == shownPage && bottom < pageBottom && (s.Busy || !ReferenceEquals(browser.State, s)))
        {
            ImGui.SetCursorPosY(pageBottom);
            ImGui.Dummy(Vector2.Zero);
            return;
        }
        shownPage = id;
        pageBottom = bottom;
    }

    // Shares the row of the last button. A separate line would push the whole page
    // down and up again on every automatic update.
    private void DrawProgress(LedgerBrowserState s, bool newLine = false)
    {
        if (!s.Busy) return;
        var working = true;
        if (!newLine)
        {
            var spacing = ImGui.GetStyle().ItemSpacing.X;
            var cancel = ImGui.CalcTextSize(T(TextKey.CancelOperation)).X + ImGui.GetStyle().FramePadding.X * 2;
            var room = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X - ImGui.GetItemRectMax().X - spacing;
            working = room >= ImGui.CalcTextSize(T(TextKey.Working)).X + spacing + cancel;
            if (working || room >= cancel) ImGui.SameLine();
        }
        if (working) { ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(T(TextKey.Working)); ImGui.SameLine(); }
        if (Button(TextKey.CancelOperation, "Cancel")) browser.Cancel();
        if (!working && ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.Working));
    }
}
