using System.Globalization;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private string MoneyPeriodLabel(MoneyPeriodPreset period) => period switch
    {
        MoneyPeriodPreset.Today => T(TextKey.Today),
        MoneyPeriodPreset.ThisSession => T(TextKey.PeriodThisSession),
        MoneyPeriodPreset.ThisWeek => T(TextKey.MoneyPeriodThisWeek),
        MoneyPeriodPreset.ThisMonth => T(TextKey.MoneyPeriodThisMonth),
        MoneyPeriodPreset.PreviousMonth => T(TextKey.MoneyPeriodPreviousMonth),
        MoneyPeriodPreset.Last7Days => T(TextKey.Last7Days),
        MoneyPeriodPreset.Last30Days => T(TextKey.MoneyPeriodLast30),
        MoneyPeriodPreset.AllTime => T(TextKey.AllTime),
        _ => string.Format(CultureInfo.CurrentCulture, T(TextKey.MoneyPeriodRecentMonths), defaultMonths),
    };

    private bool DrawMoneyPeriodControls(LedgerBrowserState s)
    {
        if (s.Dashboard is null || s.MoneyFlow is null) return false;
        ImGui.TextUnformatted(T(TextKey.MoneyPeriodTitle));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.MoneyPeriodNotice));
        var selected = s.MoneyPeriod ?? (s.UsesDefaultPeriod ? MoneyPeriodPreset.DefaultRecent : (MoneyPeriodPreset?)null);
        MoneyPeriodPreset[] periods = [.. browser.SessionStart(s) is null ? HomePeriods : SessionPeriods,
            MoneyPeriodPreset.Last7Days, MoneyPeriodPreset.Last30Days, MoneyPeriodPreset.DefaultRecent, MoneyPeriodPreset.AllTime];
        var available = ImGui.GetContentRegionAvail().X; var used = 0f; var first = true;
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try
        {
            foreach (var period in periods)
            {
                var title = MoneyPeriodLabel(period);
                var width = ImGui.CalcTextSize(title).X + ImGui.GetStyle().FramePadding.X * 2;
                var spacing = ImGui.GetStyle().ItemSpacing.X;
                if (!first && used + spacing + width <= available) { ImGui.SameLine(); used += spacing; }
                else used = 0;
                var active = selected == period;
                if (active) ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive));
                bool clicked;
                try { clicked = GameThemeChrome.Button(title + "###MoneyPeriod" + period); }
                finally { if (active) ImGui.PopStyleColor(); }
                if (clicked)
                {
                    followMoneyDashboard = true; selectedCommit = selectedActivity = 0; filterError = null;
                    periodDraftDirty = false; defaultPeriodDraft = period == MoneyPeriodPreset.DefaultRecent;
                    SetFilterInputs(new(s.Filter.Range));
                    browser.SelectMoneyPeriod(period); return true;
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.MoneyPeriodNotice));
                used += width; first = false;
            }
        }
        finally { ImGui.EndDisabled(); }
        return false;
    }
}
