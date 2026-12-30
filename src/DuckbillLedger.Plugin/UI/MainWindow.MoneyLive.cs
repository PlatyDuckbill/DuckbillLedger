using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private bool followMoneyDashboard = true;
    private MoneyDashboardLiveStatus? shownLive;

    private bool DrawMoneyLiveControls(LedgerBrowserState s)
    {
        var recording = capture.Status.Recording;
        ImGui.Checkbox(T(TextKey.MoneyLiveToggle) + "###MoneyLiveToggle", ref followMoneyDashboard);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.MoneyLiveNotice));
        // Keep status/layout stable from mouse-down through release. Treating a transient
        // active item as a persistent inspection inserts the current-flow button above
        // that item before release, moving selectables/tree labels out from under the click.
        var inspecting = selectedCommit != 0 || selectedActivity != 0 || periodDraftDirty || filterError is not null;
        var interacting = !ViewCanRefresh();
        var status = browser.MoneyDashboardStatus(recording, followMoneyDashboard, inspecting);
        // The page already shows that it is loading. Keep this part as it was until then,
        // so the lines and button below do not come and go with every request.
        if (status.Mode == MoneyDashboardMode.Busy && shownLive is { } before) status = before;
        else shownLive = status;
        var label = status.Mode switch
        {
            MoneyDashboardMode.Following => status.PendingSavedChanges ? TextKey.MoneyLivePending : status.PeriodChanged ? TextKey.MoneyLivePeriodChanged : TextKey.MoneyLiveFollowing,
            MoneyDashboardMode.Paused => TextKey.MoneyLivePaused,
            MoneyDashboardMode.Snapshot => TextKey.MoneyLiveSnapshot,
            MoneyDashboardMode.Inspecting => TextKey.MoneyLiveInspecting,
            MoneyDashboardMode.Busy => TextKey.Working,
            MoneyDashboardMode.Stopped => status.PendingSavedChanges ? TextKey.MoneyLivePending : status.PeriodChanged ? TextKey.MoneyLivePeriodChanged : TextKey.MoneyLiveStopped,
            MoneyDashboardMode.Interrupted => TextKey.MoneyLiveInterrupted,
            MoneyDashboardMode.Error => TextKey.MoneyLiveError,
            _ => TextKey.MoneyLiveUnavailable,
        };
        var top = ImGui.GetCursorPosY();
        var width = ImGui.GetContentRegionAvail().X;
        ImGui.TextWrapped(T(label));
        if (status.Mode == MoneyDashboardMode.Following)
        {
            // These two alternate on every save and can wrap to a different number of lines.
            ImGui.SetCursorPosY(top + Math.Max(ImGui.CalcTextSize(T(TextKey.MoneyLiveFollowing), false, width).Y,
                ImGui.CalcTextSize(T(TextKey.MoneyLivePending), false, width).Y));
            ImGui.Dummy(System.Numerics.Vector2.Zero);
        }
        if (status.PendingSavedChanges && status.Mode is MoneyDashboardMode.Paused or MoneyDashboardMode.Snapshot or MoneyDashboardMode.Inspecting)
            ImGui.TextWrapped(T(TextKey.MoneyLivePending));
        if (status.PeriodChanged && status.Mode is MoneyDashboardMode.Paused or MoneyDashboardMode.Inspecting)
            ImGui.TextWrapped(T(TextKey.MoneyLivePeriodChanged));
        if (status.Mode is MoneyDashboardMode.Snapshot or MoneyDashboardMode.Inspecting)
        {
            ImGui.BeginDisabled(s.Busy || s.Restore is not null);
            try
            {
                if (Button(TextKey.MoneyLiveCurrent, "MoneyLiveCurrent") && browser.TryFollowMoneyDashboard(s))
                {
                    followMoneyDashboard = true; selectedCommit = selectedActivity = 0; filterError = null;
                    periodDraftDirty = false; defaultPeriodDraft = true;
                    SetFilterInputs(new HistoryFilter(s.Filter.Range));
                    return true;
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.MoneyLiveCurrentNotice));
            }
            finally { ImGui.EndDisabled(); }
        }
        return browser.RefreshMoneyDashboard(recording, followMoneyDashboard, inspecting || interacting);
    }
}
