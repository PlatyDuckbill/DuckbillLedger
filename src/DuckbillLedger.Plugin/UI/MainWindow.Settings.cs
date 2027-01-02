using System.Globalization;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

// Each choice is saved when it is made. A failed save keeps the previous choice and says so.
internal sealed partial class MainWindow
{
    private readonly ThemeAdjustmentEditor themeEditor = new();
    private readonly Func<Preferences, bool> savePreferences;
    private readonly bool preferencesReadOnly;
    private Preferences preferences;
    private bool preferencesRecovered, preferencesFailed, openAdvanced, openSource;
    private int monthsDraft;
    private double statusCopiedAt = double.MinValue;
    private bool updatesSeen;
    public Action? ShowUpdates { get; set; }
    public bool UpdatesUnread => !updatesSeen && ReleaseHistory.IsNew(preferences.SeenVersion);
    /// <summary>A failed save asks again after the next start, not in this one.</summary>
    public void MarkUpdatesSeen()
    {
        if (!UpdatesUnread) return;
        updatesSeen = true; SavePreferences(preferences with { SeenVersion = ReleaseHistory.Current.ToString() });
    }

    /// <summary>Colours for every window of this plugin, including a slider that is still being dragged.</summary>
    public GameThemeScope BeginTheme()
    {
        var (brightness, depth, transparency) = themeEditor.Resolve(preferences.Brightness, preferences.Depth, preferences.Transparency, IsOpen && page == "Settings");
        return new(preferences.LightTheme, brightness, depth, transparency);
    }

    public void OpenSettings()
    {
        IsOpen = true;
        if (page != "Settings") GoTo("Settings");
    }

    private void SavePreferences(Preferences next)
    {
        if (preferencesReadOnly || !next.IsValid) return;
        preferencesFailed = !savePreferences(next);
        if (preferencesFailed) { monthsDraft = preferences.DefaultHistoryMonths; return; }
        var months = next.DefaultHistoryMonths != preferences.DefaultHistoryMonths;
        preferences = next; preferencesRecovered = false;
        if (months) SetDefaultMonths(next.DefaultHistoryMonths);
    }

    private void DrawSettings(LedgerBrowserState s, bool sourceJustOpened)
    {
        if (preferencesReadOnly) GameThemeChrome.Note(T(TextKey.UnsupportedConfiguration));
        else if (preferencesRecovered) GameThemeChrome.Note(T(TextKey.RecoveredPreferences));
        if (preferencesFailed) GameThemeChrome.Note(T(TextKey.SaveFailed));

        if (GameThemeChrome.SettingsHeader(string.Format(CultureInfo.CurrentCulture, T(TextKey.HelpVersion), ReleaseHistory.Current.ToString(3)), T(UpdatesUnread ? TextKey.UpdatesNew : TextKey.UpdatesOpen))) ShowUpdates?.Invoke();

        ImGui.BeginDisabled(preferencesReadOnly);
        try
        {
            Section(Symbol.Record, TextKey.SettingsRecording);
            var automatic = preferences.AutomaticRecording;
            if (ImGui.Checkbox(T(TextKey.AutomaticRecording) + "###AutomaticRecording", ref automatic))
                SavePreferences(preferences with { AutomaticRecording = automatic });
            Explain(TextKey.AutomaticRecordingNotice);

            Section(Symbol.Screen, TextKey.SettingsScreen);
            var retainers = preferences.IncludeRetainers;
            if (ImGui.Checkbox(T(TextKey.IncludeRetainers) + "###IncludeRetainers", ref retainers))
                SavePreferences(preferences with { IncludeRetainers = retainers });
            Explain(TextKey.IncludeRetainersNotice);
            var originals = preferences.ShowOriginals;
            if (ImGui.Checkbox(T(TextKey.ShowOriginals) + "###ShowOriginals", ref originals))
                SavePreferences(preferences with { ShowOriginals = originals });
            Explain(TextKey.ShowOriginalsNotice);
            if (GameThemeChrome.BeginSettingsFields(4))
            {
                try
                {
                    GameThemeChrome.SettingsField(T(TextKey.Language));
                    var language = (int)preferences.Language;
                    if (GameThemeChrome.Combo("###Language", ref language, ["한국어", "English"], 2)) SavePreferences(preferences with { Language = (UiLanguage)language });
                    GameThemeChrome.SettingsField(T(TextKey.ThemeSetting));
                    var theme = preferences.LightTheme ? 1 : 0;
                    if (GameThemeChrome.Combo("###Theme", ref theme, [T(TextKey.ThemeSmoke), T(TextKey.ThemePearl)], 2)) SavePreferences(preferences with { LightTheme = theme == 1 });
                    GameThemeChrome.SettingsField(T(TextKey.ServerBarSetting));
                    var bar = (int)preferences.ServerBar;
                    if (GameThemeChrome.Combo("###ServerBar", ref bar, [T(TextKey.ServerBarOff), T(TextKey.Today), T(TextKey.PeriodThisSession)], 3)) SavePreferences(preferences with { ServerBar = (ServerBarPeriod)bar });
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.ServerBarNotice));
                    GameThemeChrome.SettingsField(T(TextKey.DefaultHistoryMonths));
                    if (ImGui.InputInt("###HistoryMonths", ref monthsDraft)) monthsDraft = Math.Clamp(monthsDraft, 0, HistoryRange.MaxDefaultMonths + 1);
                    if (ImGui.IsItemDeactivatedAfterEdit() && monthsDraft is >= 1 and <= HistoryRange.MaxDefaultMonths)
                        SavePreferences(preferences with { DefaultHistoryMonths = monthsDraft });
                }
                finally { ImGui.EndTable(); }
            }
            if (monthsDraft is < 1 or > HistoryRange.MaxDefaultMonths) ViewParagraph(T(TextKey.MonthsBounds));
            else if (monthsDraft > HistoryRange.LongRangeNoticeMonths) ViewParagraph(T(TextKey.LongRangeNotice));
            if (themeEditor.Draw(preferences.LightTheme, preferences.Brightness, preferences.Depth, preferences.Transparency, T(TextKey.ThemeBrightness),
                T(TextKey.ThemeDepth), T(TextKey.ThemeTransparency), T(TextKey.ThemeAdjustmentNotice), T(TextKey.ThemeReset), T(TextKey.ThemeAdjustments)) is { } look)
                SavePreferences(preferences with { Brightness = look.Brightness, Depth = look.Depth, Transparency = look.Transparency });
        }
        finally { ImGui.EndDisabled(); }

        Section(Symbol.Data, TextKey.SettingsData);
        if (s.Path is null) ViewParagraph(T(TextKey.SettingsDataClosed));
        else DrawData(s);

        DrawHelp(s);

        ImGui.Spacing();
        if (openAdvanced) { ImGui.SetNextItemOpen(true, ImGuiCond.Always); openAdvanced = false; }
        if (!GameThemeChrome.Disclosure(T(TextKey.SettingsAdvanced) + "###SettingsAdvanced")) return;
        DrawWorkspaceHeader(s, sourceJustOpened);
    }

    // What a choice does, under its name and quieter than it.
    private void Explain(TextKey notice)
    {
        var inset = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X;
        ImGui.Indent(inset); ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Muted);
        try { ViewParagraph(T(notice)); } finally { ImGui.PopStyleColor(); ImGui.Unindent(inset); }
    }

    // The one thing to send when something looks wrong. Nothing leaves the PC by itself.
    private void DrawHelp(LedgerBrowserState s)
    {
        Section(Symbol.Help, TextKey.SettingsHelp);
        ViewParagraph(T(TextKey.HelpUnknown));
        ViewParagraph(T(TextKey.HelpReport));
        if (Button(TextKey.CopySupportStatus, "CopySupportStatus")) { CopySupportStatus(s); statusCopiedAt = ImGui.GetTime(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.SupportStatusNotice));
        if (ImGui.GetTime() - statusCopiedAt > 5) return;
        ViewSameLine(TextKey.SupportStatusCopied);
        ImGui.AlignTextToFramePadding(); ImGui.TextColored(LedgerColors.Income, T(TextKey.SupportStatusCopied));
    }
}
