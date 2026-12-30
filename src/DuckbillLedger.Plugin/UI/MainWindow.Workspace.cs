using System.Globalization;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private bool showStorageProgress;

    private void DrawWorkspaceHeader(LedgerBrowserState s, bool sourceJustOpened)
    {
        var c = capture.Status; var r = c.Recording;
        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        if (Button(c.Requested ? TextKey.StopRecording : TextKey.StartRecording, "WorkspaceRecording")) capture.Request(!c.Requested);
        WorkspaceSameLine(TextKey.OpenCurrentLedger, right);
        ImGui.BeginDisabled(r.Phase != RecordingPhase.Ready || r.Path is null);
        try
        {
            if (Button(TextKey.OpenCurrentLedger, "WorkspaceCurrent")) browser.OpenRecording(r);
        }
        finally { ImGui.EndDisabled(); }
        var previous = r.Phase == RecordingPhase.Stopped ? r.LastClosed : null;
        var progress = r.Storage ?? previous?.Storage;
        if (progress is not null)
        {
            WorkspaceSameLine(TextKey.RecordingSaveState, right);
            if (Button(TextKey.RecordingSaveState,"WorkspaceSaveState")) showStorageProgress = !showStorageProgress;
        }
        var phase = r.Phase switch
        {
            RecordingPhase.Opening => TextKey.RecordingOpening, RecordingPhase.Closing => TextKey.RecordingClosing,
            RecordingPhase.Faulted => TextKey.OperationFailed,
            RecordingPhase.Ready when r.Storage is { Availability: LedgerAvailability.Unavailable } => TextKey.RecordingRetry,
            RecordingPhase.Ready => TextKey.RecordingActive,
            _ => c.Requested ? TextKey.RecordingWaiting : TextKey.RecordingStopped,
        };
        ImGui.PushTextWrapPos(0);
        try
        {
            ImGui.TextDisabled(r.Storage is { } storage
                ? T(phase) + " · " + string.Format(CultureInfo.CurrentCulture, T(TextKey.WorkspaceSavedCounts), storage.Completed, storage.Accepted, storage.Pending)
                : T(phase));
        }
        finally { ImGui.PopTextWrapPos(); }
        if (progress is not null)
        {
            if (r.Storage is not null && progress.PendingGapSignals > 0)
                ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.RecordingGapWaiting),progress.PendingGapSignals));
            if (showStorageProgress)
                DrawStorageProgress(s,progress,r.Storage is null,previous?.Session ?? r.Session,previous?.Path ?? r.Path);
        }
        // Recording and storage failures are drawn above every page. See DrawProblems.
        if (c.Causes.Error is { } error) ImGui.TextWrapped(T(TextKey.OperationFailed) + " " + error);
        if (c.Causes.Dropped > 0 || c.LostCauseCallbacks > 0)
            ImGui.TextWrapped($"{T(TextKey.CauseDropped)} {c.Causes.Dropped}/{c.LostCauseCallbacks}");

        if (Button(TextKey.OpenDiagnostics, "OpenDiagnostics")) openDiagnostics();
        if (sourceJustOpened || openSource) ImGui.SetNextItemOpen(openSource, ImGuiCond.Always);
        openSource = false;
        if (GameThemeChrome.Disclosure(T(TextKey.DataSource) + "###Source"))
        {
            ImGui.TextWrapped(T(TextKey.OfflineNotice));
            ImGui.BeginDisabled(s.Busy);
            try
            {
                DrawStoredLedgers(s);
                if (Button(TextKey.CreateOffline, "CreateOffline")) browser.CreateOffline(configRoot);
                ViewInput(TextKey.DatabasePath,"DbPath",ref databasePath,1024);
                ViewInput(TextKey.CharacterId,"CharacterId",ref characterId,32);
                ImGui.Checkbox(T(TextKey.OfflineDatabase) + "###Offline", ref offline);
                if (Button(TextKey.OpenDatabase, "OpenDatabase"))
                {
                    if (ulong.TryParse(characterId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) && id != 0 && Path.IsPathFullyQualified(databasePath))
                        browser.Open(databasePath, new(GameRegion.Korea, id), offline ? LedgerPurpose.Offline : LedgerPurpose.Character);
                    else filterError = T(TextKey.InvalidFilter);
                }
            }
            finally { ImGui.EndDisabled(); }
            if (s.Path is not null) ImGui.TextWrapped(s.Path);
        }
        if (GameThemeChrome.Disclosure(T(TextKey.WorkspaceCaptureDetails) + "###WorkspaceCaptureDetails"))
        {
            ImGui.PushID("CaptureDetails");
            try { DrawCapture(); }
            finally { ImGui.PopID(); }
        }
    }

    private void DrawStorageProgress(LedgerBrowserState s, LedgerStorageStatus storage, bool previous,
        LedgerSession session, string? path)
    {
        ImGui.Separator();
        if (previous)
        {
            ViewParagraph(T(TextKey.RecordingPreviousState) + " · " +
                string.Format(CultureInfo.CurrentCulture,T(TextKey.WorkspaceSavedCounts),storage.Completed,storage.Accepted,storage.Pending));
            if (storage.Rejected > 0)
                ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.RecordingRejected),storage.Rejected));
        }
        ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.RecordingQueueBytes),storage.Pending,storage.PendingBytes));
        ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.RecordingSignalTotals),storage.GapCount,
            storage.GapCount - storage.PendingGapSignals,storage.PendingGapSignals));
        var stamp = storage.LastSavedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.CurrentCulture);
        ViewParagraph(T(TextKey.RecordingLatestSave) + " · " + (stamp is null ? T(TextKey.Unknown) : $"#{storage.LastCommit} · {stamp}"));
        if (s.Purpose == LedgerPurpose.Character && s.Dashboard is { } view && s.LiveSession == session.Id &&
            session.Character == s.Character && path is not null && string.Equals(path,s.Path,StringComparison.OrdinalIgnoreCase))
            ViewParagraph($"{T(TextKey.RecordingViewFence)} · #{view.Fence}");
        ViewParagraph(T(TextKey.RecordingSignalNote));
        ImGui.Separator();
    }

    private void WorkspaceSameLine(TextKey next, float right)
    {
        var nextWidth = ImGui.CalcTextSize(T(next)).X + ImGui.GetStyle().FramePadding.X*2;
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + nextWidth <= right) ImGui.SameLine();
    }
}
