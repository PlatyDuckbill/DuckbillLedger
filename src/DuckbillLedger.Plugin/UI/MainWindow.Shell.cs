using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Capture;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

// The frame around every page: the page menu, the recording status and problems that must not be hidden.
internal sealed partial class MainWindow
{
    private string lastHoldings = "Owned", lastAnalysis = "Sources";

    private string Menu => page switch { "Owned" or "Assets" or "Locations" => "Holdings", "Sources" or "Places" or "Compare" or "Balance" or "Items" or "Money" => "Statistics", _ => page };

    private void OpenMenu(string menu) => GoTo(menu switch { "Holdings" => lastHoldings, "Statistics" => lastAnalysis, _ => menu });

    private static uint Paint(Vector4 color) => ImGui.GetColorU32(color);

    private void DrawNavigation(CaptureStatus status)
    {
        var f = ImGui.GetFontSize();
        var full = ImGui.GetContentRegionAvail().X;
        var height = MathF.Round(ImGui.GetFrameHeight() * 1.15f);
        (string Id, string Label, Symbol Symbol)[] pages = [("Dashboard", T(TextKey.PageHome), Symbol.Home), ("History", T(TextKey.PageHistory), Symbol.Book),
            ("Statistics", T(TextKey.PageAnalysis), Symbol.Chart), ("Holdings", T(TextKey.PageHoldings), Symbol.Box)];
        var state = T(StateLabel(status.State));
        var settings = T(TextKey.PageSettings);
        var icon = MathF.Round(f * IconRoom);
        float Wide(string label, float pad) => MathF.Round(ImGui.CalcTextSize(label).X + f * pad) + icon;
        // The dot always stays. The symbols of the pages go first when the window is narrow, then its word, and then the menu takes two rows.
        float Status(float pad, bool word) => MathF.Round(f * (.9f + pad * .5f) + (word ? ImGui.CalcTextSize(state).X : 0));
        float Total(float pad, bool word) => pages.Sum(item => Wide(item.Label, pad)) + Status(pad, word) + Wide(settings, pad);
        if (Total(1, true) > full) icon = 0;
        var (gap, words, rows) = Total(1.8f, true) <= full ? (1.8f, true, 1) : Total(1, true) <= full ? (1f, true, 1) :
            Total(.8f, false) <= full ? (.8f, false, 1) : (.6f, true, 2);
        void Icon(float left, float top, Symbol symbol, bool selected) { if (icon > 0) Mark(new(left + f * gap / 2, top + (height - f) / 2), symbol, selected ? LedgerColors.Accent : LedgerColors.Muted); }
        var at = ImGui.GetCursorScreenPos();
        GameThemeChrome.ControlSurface(at, at + new Vector2(full, height * rows), false, false, true);
        var x = at.X;
        foreach (var (id, label, symbol) in pages)
        {
            if (MenuItem("Menu" + id, label, new(x, at.Y), new(Wide(label, gap), height), Menu == id, icon)) OpenMenu(id);
            Icon(x, at.Y, symbol, Menu == id); x += Wide(label, gap);
        }
        var second = at.Y + height * (rows - 1);
        var right = at.X + full - Wide(settings, gap);
        if (MenuItem("MenuSettings", settings, new(right, second), new(Wide(settings, gap), height), Menu == "Settings", icon)) OpenMenu("Settings");
        Icon(right, second, Symbol.Gear, Menu == "Settings");
        var wide = Status(gap, words); right -= wide;
        if (MenuItem("MenuStatus", "", new(right, second), new(wide, height), false)) ImGui.OpenPopup("RecordingStatus");
        if (!words && ImGui.IsItemHovered()) ImGui.SetTooltip(state);
        var dot = new Vector2(right + f * (.25f + gap * .25f) + f * .2f, second + height / 2);
        var color = StateColor(status.State);
        var draw = ImGui.GetWindowDrawList();
        // Shape repeats the colour: filled while recording, a ring when it is not, a diamond for a problem.
        if (status.State == RecordingState.Recording) draw.AddCircleFilled(dot, f * .22f, Paint(color));
        else if (status.State == RecordingState.Problem)
            draw.AddQuadFilled(dot - new Vector2(f * .3f, 0), dot - new Vector2(0, f * .3f), dot + new Vector2(f * .3f, 0), dot + new Vector2(0, f * .3f), Paint(color));
        else draw.AddCircle(dot, f * .2f, Paint(color), 0, MathF.Max(1.5f, f * .09f));
        if (words) draw.AddText(Vector2.Round(new(dot.X + f * .5f, second + (height - f) / 2)), Paint(status.State == RecordingState.Problem ? color : LedgerColors.Muted), state);
        DrawStatusPopup(status, new(right, second + height));
        ImGui.SetCursorScreenPos(at);
        ImGui.Dummy(new(full, height * rows));
        ImGui.Spacing();
    }

    private static bool MenuItem(string id, string label, Vector2 at, Vector2 size, bool selected, float icon = 0)
    {
        ImGui.SetCursorScreenPos(at);
        var clicked = ImGui.InvisibleButton("###" + id, size);
        var f = ImGui.GetFontSize();
        var draw = ImGui.GetWindowDrawList();
        var max = at + size;
        if (selected || ImGui.IsItemHovered())
            draw.AddRectFilled(at + Vector2.One, max - Vector2.One, ImGui.GetColorU32(selected ? ImGuiCol.Header : ImGuiCol.HeaderHovered), 2);
        if (selected) draw.AddRectFilled(new(at.X + f * .35f, max.Y - 3), new(max.X - f * .35f, max.Y - 1), Paint(LedgerColors.Accent));
        if (label.Length > 0)
            draw.AddText(Vector2.Round(at + (size + new Vector2(icon, 0) - ImGui.CalcTextSize(label)) / 2), Paint(selected ? LedgerColors.Accent : LedgerColors.Text), label);
        return clicked;
    }

    /// <summary>A row of choices inside a page. The chosen one has a gold label and outline.</summary>
    private bool Choice(string label, string id, bool selected, bool first = false)
    {
        if (!first)
        {
            var next = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2 + MathF.Round(ImGui.GetFontSize() * .3f);
            if (ImGui.GetItemRectMax().X + next <= ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X) ImGui.SameLine(0, MathF.Round(ImGui.GetFontSize() * .3f));
        }
        if (selected) ImGui.PushStyleColor(ImGuiCol.Text, LedgerColors.Accent);
        try { return GameThemeChrome.Button(label + "###" + id); }
        finally
        {
            if (selected)
            {
                ImGui.PopStyleColor();
                ImGui.GetWindowDrawList().AddRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), Paint(LedgerColors.Accent with { W = .8f }), 3);
            }
        }
    }

    private void DrawAnalysisMenu()
    {
        lastAnalysis = page;
        // The advanced views belong to the page they were opened from.
        if (Choice(T(TextKey.AnalysisSources), "AnalysisSources", page is "Sources" or "Money", first: true)) GoTo("Sources");
        if (Choice(T(TextKey.AnalysisPlaces), "AnalysisPlaces", page == "Places")) GoTo("Places");
        if (Choice(T(TextKey.AnalysisCompare), "AnalysisCompare", page == "Compare")) GoTo("Compare");
        if (Choice(T(TextKey.AnalysisBalance), "AnalysisBalance", page == "Balance")) GoTo("Balance");
        if (Choice(T(TextKey.AnalysisItems), "AnalysisItems", page is "Items" or "Statistics")) GoTo("Items");
    }

    private void DrawHoldingsMenu()
    {
        lastHoldings = page;
        if (Button(TextKey.RecordsSimple, "OwnedSimple")) GoTo("Owned");
        if (Choice(T(TextKey.Assets), "HoldingsAssets", page == "Assets")) GoTo("Assets");
        if (Choice(T(TextKey.Locations), "HoldingsLocations", page == "Locations")) GoTo("Locations");
        ImGui.Spacing();
    }

    private static TextKey StateLabel(RecordingState state) => state switch
    {
        RecordingState.Recording => TextKey.RecordingActive, RecordingState.Waiting => TextKey.StateWaiting,
        RecordingState.Paused => TextKey.StatePaused, _ => TextKey.StateProblem,
    };

    private static Vector4 StateColor(RecordingState state) => state switch
    {
        RecordingState.Recording => LedgerColors.Income, RecordingState.Problem => LedgerColors.Expense, _ => LedgerColors.Muted,
    };

    private void DrawStatusPopup(CaptureStatus status, Vector2 at)
    {
        var f = ImGui.GetFontSize();
        var width = Math.Min(f * 21, ImGui.GetContentRegionMax().X);
        var left = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMin().X;
        ImGui.SetNextWindowPos(new(Math.Max(left, Math.Min(at.X, left + ImGui.GetWindowContentRegionMax().X - width)), at.Y + 2));
        ImGui.SetNextWindowSize(new(width, 0));
        if (!ImGui.BeginPopup("RecordingStatus")) return;
        try
        {
            var state = status.State;
            ImGui.TextColored(StateColor(state), T(StateLabel(state)));
            ImGui.TextWrapped(T(state switch
            {
                RecordingState.Recording => TextKey.StateRecordingNotice, RecordingState.Waiting => TextKey.StateWaitingNotice,
                RecordingState.Paused => TextKey.StatePausedNotice, _ => Delayed(status) ? TextKey.StateDelayedNotice : status.Restarting ? TextKey.RecordingRestarts : TextKey.StateProblemNotice,
            }));
            if (status.Recording.Storage is { } storage)
            {
                // Counts matter only while something is still waiting to be written.
                if (storage.Pending > 0) ImGui.TextDisabled(string.Format(CultureInfo.CurrentCulture, T(TextKey.WorkspaceSavedCounts), storage.Completed, storage.Accepted, storage.Pending));
                if (storage.LastSavedAt is { } saved) ImGui.TextDisabled(T(TextKey.LastSaved) + " " + saved.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture));
            }
            if (status.Causes.Error is not null || status.Causes.Dropped > 0 || status.LostCauseCallbacks > 0)
                ImGui.TextWrapped(T(TextKey.StateSourcesMissed));
            ImGui.Spacing();
            if (state == RecordingState.Problem && !Delayed(status))
            { if (Button(TextKey.RestartRecording, "RestartRecording")) { capture.Restart(); ImGui.CloseCurrentPopup(); } }
            else if (GameThemeChrome.Button(T(status.Requested ? TextKey.PauseRecording : TextKey.ResumeRecording) + "###PauseRecording"))
            { capture.Request(!status.Requested); ImGui.CloseCurrentPopup(); }
            var shown = browser.State;
            if (status.Recording is { Phase: RecordingPhase.Ready, Path: { } path } && !string.Equals(shown.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                if (GameThemeChrome.Button(T(TextKey.OpenMyLedger) + "###OpenMyLedger")) { browser.OpenRecording(status.Recording); ImGui.CloseCurrentPopup(); }
            }
        }
        finally { ImGui.EndPopup(); }
    }

    // The writer still holds the changes and tries again. Starting over would only risk them.
    private static bool Delayed(CaptureStatus status) => status.Error is null && status.Recording.Error is null && status.Recording.Phase != RecordingPhase.Faulted &&
        status.Recording.Storage is { Availability: Core.LedgerAvailability.Unavailable, Accepting: true, Rejected: 0 };

    // Failures and unsaved records stay on every page until they are resolved.
    private void DrawProblems(LedgerBrowserState s, CaptureStatus status)
    {
        // The sentence is for the player. The original message is for a report.
        void Problem(string value, string? original = null)
        {
            var f = ImGui.GetFontSize(); var at = ImGui.GetCursorScreenPos();
            ImGui.Indent(f * .7f);
            ViewParagraph(value);
            ImGui.Unindent(f * .7f);
            ImGui.GetWindowDrawList().AddRectFilled(at, new(at.X + 3, ImGui.GetItemRectMax().Y), Paint(LedgerColors.Expense));
            if (original is null) return;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(original);
            ViewSameLine(TextKey.ErrorCopy);
            if (GameThemeChrome.SmallButton(T(TextKey.ErrorCopy) + "###ErrorCopy" + original.GetHashCode(StringComparison.Ordinal).ToString(CultureInfo.InvariantCulture))) ImGui.SetClipboardText(original);
        }
        var recording = status.Recording;
        if ((status.Error ?? recording.Error ?? recording.Storage?.Error) is { } error) Problem(T(Delayed(status) ? TextKey.RecordingRetry : status.Restarting ? TextKey.RecordingRestarts : TextKey.RecordingProblem), error);
        else if (recording.Storage is { Availability: Core.LedgerAvailability.Unavailable }) Problem(T(TextKey.RecordingRetry));
        if (recording.Storage is { Rejected: > 0 } storage) Problem(string.Format(CultureInfo.CurrentCulture, T(TextKey.RecordingRejected), storage.Rejected));
        if (recording.LastClosed is { } closed && (!closed.Storage.CleanShutdown || closed.Storage.HasPendingWrites))
            Problem(T(TextKey.UnsavedRecording) + (closed.Storage.HasPendingWrites
                ? " " + string.Format(CultureInfo.CurrentCulture, T(TextKey.RecordingFinalPending), closed.Storage.Pending, closed.Storage.PendingGapSignals) : ""));
        if (s.Error is not null) Problem(T(s.Dashboard is null ? TextKey.ViewFailed : TextKey.OperationNotDone), s.Error);
        // The settings show the same file with its buttons.
        if (s.Result is not null && s.Artifact is { } made) { if (page != "Settings") { ViewParagraph(T(TextKey.LastDataOutput)); if (ImGui.IsItemHovered()) ImGui.SetTooltip(made.Path); } }
        else if (s.Result is not null) ViewParagraph(s.Result);
        if (s.BackupProgress is { } backup) ImGui.TextUnformatted($"{T(TextKey.Backup)}: {backup.CopiedPages}/{backup.TotalPages}");
        if (s.CsvProgress is { } csv) ImGui.TextUnformatted($"{T(TextKey.StatisticsCsvProgress)} · {csv.RowsWritten:N0} / {csv.PagesRead:N0}");
    }

    // Nothing is open yet. Say which of the reasons it is, with the one action that helps.
    private void DrawNoLedger(LedgerBrowserState s, CaptureStatus status)
    {
        ImGui.Spacing();
        if (s.Busy) { ImGui.TextUnformatted(T(TextKey.OpeningLedger)); DrawProgress(s, newLine: true); return; }
        var state = status.State;
        GameThemeChrome.FeatureTitle(T(state switch
        {
            RecordingState.Recording => TextKey.WelcomeReady, RecordingState.Waiting => TextKey.WelcomeWaiting,
            RecordingState.Paused => TextKey.WelcomePaused, _ => TextKey.StateProblem,
        }));
        ViewParagraph(T(state switch
        {
            RecordingState.Recording => TextKey.WelcomeReadyNotice, RecordingState.Waiting => TextKey.WelcomeWaitingNotice,
            RecordingState.Paused => TextKey.WelcomePausedNotice, _ => Delayed(status) ? TextKey.StateDelayedNotice : status.Restarting ? TextKey.RecordingRestarts : TextKey.StateProblemNotice,
        }));
        ImGui.Spacing();
        if (state == RecordingState.Recording)
        { if (Button(TextKey.OpenMyLedger, "WelcomeOpen")) browser.OpenRecording(status.Recording); }
        else if (state == RecordingState.Problem && !Delayed(status)) { if (Button(TextKey.RestartRecording, "WelcomeRestart")) capture.Restart(); }
        else if (!status.Requested && Button(TextKey.ResumeRecording, "WelcomeResume")) capture.Request(true);
        ImGui.Spacing();
        if (page == "Dashboard") DrawWelcomePages();
        ImGui.Spacing();
        if (Button(TextKey.OpenSavedLedgers, "WelcomeSaved")) browser.LoadStoredLedgers(configRoot);
        DrawWelcomeSaved(s);
    }

    // The characters that were recorded on this PC. No name is saved, so the last date tells them apart.
    private void DrawWelcomeSaved(LedgerBrowserState s)
    {
        if (s.StoredLedgers is not { } saved) return;
        var items = saved.Items.Where(item => item is { Readable: true, LastSavedAt: not null }).OrderByDescending(item => item.LastSavedAt).ToArray();
        if (items.Length == 0) { ImGui.TextDisabled(T(TextKey.WelcomeNoSaved)); return; }
        for (var i = 0; i < items.Length; i++)
        {
            if (GameThemeChrome.Button(T(TextKey.WelcomeSavedOpen) + "###WelcomeOpen" + i.ToString(CultureInfo.InvariantCulture)))
                browser.Open(items[i].Path, items[i].Character, LedgerPurpose.Character);
            ImGui.SameLine(); ImGui.AlignTextToFramePadding();
            ViewParagraph(string.Format(CultureInfo.CurrentCulture, T(TextKey.WelcomeSavedAt), i + 1, HomeTime(items[i].LastSavedAt!.Value)));
        }
    }

    // The first thing a new user sees: what each page is for, and where the records are.
    private void DrawWelcomePages()
    {
        GameThemeChrome.SectionLabel(T(TextKey.WelcomePages));
        (TextKey Name, TextKey About, Symbol Symbol)[] rows = [(TextKey.PageHome, TextKey.WelcomeHome, Symbol.Home), (TextKey.PageHistory, TextKey.WelcomeHistory, Symbol.Book),
            (TextKey.PageAnalysis, TextKey.WelcomeAnalysis, Symbol.Chart), (TextKey.PageHoldings, TextKey.WelcomeHoldings, Symbol.Box)];
        var icon = IconWidth(ImGui.GetContentRegionAvail().X); var names = icon + rows.Max(row => ImGui.CalcTextSize(T(row.Name)).X) + ImGui.GetFontSize() * 1.2f;
        var left = ImGui.GetCursorPosX();
        foreach (var (name, about, symbol) in rows)
        {
            if (icon > 0) { Mark(ImGui.GetCursorScreenPos(), symbol, LedgerColors.Muted); ImGui.SetCursorPosX(left + icon); }
            ImGui.TextColored(LedgerColors.Accent, T(name));
            ImGui.SameLine(left + names);
            ViewParagraph(T(about));
        }
        ImGui.Spacing();
        GameThemeChrome.Note(T(TextKey.WelcomeRetainers));
        GameThemeChrome.Note(T(TextKey.WelcomeLocal));
    }
}
