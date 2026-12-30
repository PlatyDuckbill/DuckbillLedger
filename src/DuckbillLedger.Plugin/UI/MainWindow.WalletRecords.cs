using System.Globalization;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private WeakReference<DashboardSnapshot>? walletRecordOwner;

    private bool DrawWalletRecords(LedgerBrowserState s, WalletRecordLinks links, string id, bool inTable = false)
    {
        if (!links.Any || s.Dashboard is not { } view) return false;
        if (inTable) ImGui.SameLine();
        else ViewSameLine(TextKey.WalletRecordMenu);
        var disabled = s.Busy || s.Restore is not null;
        ImGui.BeginDisabled(disabled);
        try
        {
            if (Button(TextKey.WalletRecordMenu,id))
            {
                walletRecordOwner = new(view);
                ImGui.OpenPopup("WalletRecordsPopup");
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.WalletRecordNotice));
        }
        finally { ImGui.EndDisabled(); }
        if (!ImGui.BeginPopup("WalletRecordsPopup")) return false;
        try
        {
            if (disabled || walletRecordOwner?.TryGetTarget(out var owner) != true || !ReferenceEquals(view,owner))
            {
                ImGui.CloseCurrentPopup();
                return false;
            }
            ImGui.TextDisabled($"{links.Range.FromUtc.ToLocalTime():yyyy-MM-dd HH:mm} ~ {links.Range.ToUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
            ImGui.Separator();
            bool Entry(HistoryFilter? filter, TextKey label, TextKey notice, long? count = null)
            {
                if (filter is null) return false;
                if (Button(label,id + "/" + label))
                {
                    ImGui.CloseCurrentPopup();
                    OpenRelatedHistory(s,filter);
                    return true;
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(notice));
                if (count is { } n)
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled(n.ToString("N0",CultureInfo.CurrentCulture));
                }
                return false;
            }
            return Entry(links.Gaps, TextKey.WalletRecordGap, TextKey.WalletRecordGapNote, links.GapRecords) ||
                Entry(links.Unapplied, TextKey.WalletRecordUnapplied, TextKey.WalletRecordUnappliedNote, links.UnappliedValues) ||
                Entry(links.UnknownUnits, TextKey.WalletRecordUnknownUnit, TextKey.WalletRecordUnknownUnitNote, links.UnprovenQuantityValues) ||
                Entry(links.Baselines, TextKey.WalletRecordBaseline, TextKey.WalletRecordBaselineNote, links.BaselineValues) ||
                Entry(links.Compared, TextKey.WalletRecordCompared, TextKey.WalletRecordComparedNote);
        }
        finally { ImGui.EndPopup(); }
    }
}
