using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private string originalNumber = "";
    private long originalLookupCommit;
    private WeakReference<DashboardSnapshot>? originalLookupSource;
    private bool originalNumberInvalid;

    private void CloseOriginalLookup()
    {
        if (originalLookupCommit != 0 && selectedCommit == originalLookupCommit) selectedCommit = 0;
        originalLookupCommit = 0; originalLookupSource = null;
    }

    private void DrawOriginalLookupControls(LedgerBrowserState state)
    {
        if (originalLookupSource is { } source && (!source.TryGetTarget(out var expected) || !ReferenceEquals(expected, state.Dashboard)))
            CloseOriginalLookup();
        ImGui.BeginDisabled(state.Busy || state.Dashboard is null || state.Restore is not null);
        try
        {
            ImGui.TextDisabled(T(TextKey.OriginalNumber));
            ImGui.SetNextItemWidth(Math.Max(1, Math.Min(ImGui.GetContentRegionAvail().X, ImGui.GetFontSize() * 10)));
            ImGui.InputText("###OriginalNumber", ref originalNumber, 20);
            ViewSameLine(TextKey.OpenOriginalNumber);
            if (Button(TextKey.OpenOriginalNumber, "OpenOriginalNumber"))
            {
                if (!long.TryParse(originalNumber.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var commit) ||
                    commit < 1 || state.Dashboard is not { } view || commit > view.Fence) originalNumberInvalid = true;
                else if (browser.TryOpenOriginal(view, commit))
                {
                    originalNumberInvalid = false; originalLookupCommit = commit; originalLookupSource = new(view);
                    selectedCommit = commit; selectedActivity = 0;
                }
            }
            if (originalLookupCommit != 0)
            {
                ViewSameLine(TextKey.CloseOriginalNumber);
                if (Button(TextKey.CloseOriginalNumber, "CloseOriginalNumber")) CloseOriginalLookup();
            }
        }
        finally { ImGui.EndDisabled(); }
        if (originalNumberInvalid) ImGui.TextWrapped(T(TextKey.OriginalNumberInvalid));
        ImGui.Spacing();
    }

    private bool DrawOriginalLookupSelection(LedgerBrowserState state)
    {
        if (originalLookupCommit == 0 || originalLookupSource is null || !originalLookupSource.TryGetTarget(out var expected) ||
            !ReferenceEquals(expected, state.Dashboard)) return false;
        ImGui.TextColored(LedgerColors.Accent, $"{T(TextKey.ViewRecordDetails)} · #{originalLookupCommit}");
        ImGui.Separator(); ImGui.TextWrapped(T(TextKey.OriginalNumberNotice));
        if (state.OriginalLookup is not { } lookup || lookup.Commit != originalLookupCommit || lookup.Dataset != expected.Dataset ||
            lookup.Revision != expected.Revision || lookup.Fence != expected.Fence)
        { ImGui.TextWrapped(T(state.Busy ? TextKey.Working : TextKey.ViewNotLoaded)); return true; }
        if (lookup.Detail is not { } detail) { ImGui.TextWrapped(T(TextKey.OriginalNumberMissing)); return true; }
        ImGui.TextWrapped(detail.Item.ObservedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));
        DrawObservationDetail(detail, state with { NearbyCauseLogs = lookup.Logs });
        return true;
    }
}
