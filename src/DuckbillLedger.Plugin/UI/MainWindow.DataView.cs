using System.Globalization;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private bool showRestoreSection;

    private void DrawDataView(LedgerBrowserState s)
    {
        ViewParagraph(T(TextKey.BackupNotice) + " " + T(TextKey.ExportNotice));
        ImGui.BeginDisabled(s.Busy);
        try
        {
            if(Button(TextKey.Backup,"Backup")){browser.Backup(Path.Combine(configRoot,"backups",Stamp()),JsonSerializer.Serialize(new{Language=text.LanguageCode,DefaultHistoryMonths=defaultMonths}));return;}
            ViewSameLine(TextKey.ExportCsv);
            ImGui.BeginDisabled(s.Page is null);
            try { if(Button(TextKey.ExportCsv,"ExportCsv")){browser.Export(Path.Combine(configRoot,"exports",Stamp()+".csv"));return;} }
            finally { ImGui.EndDisabled(); }
        }
        finally{ImGui.EndDisabled();}
        // Up to which record the file goes is a detail for a comparison with the raw list.
        ViewSameLine(TextKey.ViewHelp);
        GameThemeChrome.Button(T(TextKey.ViewHelp)+"###HelpData");
        if(ImGui.IsItemHovered())ImGui.SetTooltip((s.Page is { } snapshot?string.Format(CultureInfo.CurrentCulture,T(TextKey.RawExportSnapshot),snapshot.Fence)+"\n":"")+T(TextKey.DataNotice));
        if(s.Artifact is { } artifact)
        {
            ImGui.Spacing();var kind=artifact.Kind switch{DataArtifactKind.Csv=>TextKey.OutputCsv,DataArtifactKind.Backup=>TextKey.OutputBackup,_=>TextKey.PreservedOriginalPath};
            ViewParagraph($"{T(TextKey.LastDataOutput)} · {T(kind)} · {artifact.CompletedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            ImGui.TextWrapped(artifact.Path);
            if(Button(TextKey.CopyOutputPath,"CopyOutputPath"))ImGui.SetClipboardText(artifact.Path);
            if(artifact.Kind==DataArtifactKind.Backup)
            {
                ViewSameLine(TextKey.UseBackup);ImGui.BeginDisabled(s.Busy);
                try{if(Button(TextKey.UseBackup,"UseLastBackup")){SelectRestoreDirectory(artifact.Path);return;}}finally{ImGui.EndDisabled();}
            }
        }
        ImGui.Spacing();ViewParagraph(T(TextKey.BackupListNotice));ImGui.BeginDisabled(s.Busy);
        try{if(Button(TextKey.RefreshBackups,"RefreshBackups")){browser.LoadBackups(Path.Combine(configRoot,"backups"));return;}}finally{ImGui.EndDisabled();}
        if(s.Backups is { } backups)
        {
            ImGui.TextWrapped($"{T(TextKey.BackupScanCount)} {backups.Scanned} · {T(TextKey.BackupExcluded)} {backups.Excluded} · {T(TextKey.BackupSkipped)} {backups.Skipped}");
            if(backups.Truncated)ImGui.TextWrapped(T(TextKey.BackupListTruncated));
            if(backups.Items.IsEmpty)ImGui.TextWrapped(T(TextKey.NoBackupCandidates));
            else if(BackupWidths(backups) is var widths&&ImGui.BeginTable("BackupRows",4,ImGuiTableFlags.RowBg|ImGuiTableFlags.BordersInnerH|ImGuiTableFlags.ScrollX|ImGuiTableFlags.ScrollY,
                new(0,ViewTableHeight(backups.Items.Length,7)),widths.Sum()+ImGui.GetStyle().CellPadding.X*8))
            {
                try
                {
                    var headings=new[]{TextKey.UseBackup,TextKey.Backup,TextKey.ViewTime,TextKey.ViewState};
                    ImGui.TableSetupScrollFreeze(1,1);for(var i=0;i<4;i++)ImGui.TableSetupColumn(T(headings[i]),ImGuiTableColumnFlags.WidthFixed,widths[i]);ImGui.TableHeadersRow();
                    string? chosen=null;
                    for(var index=0;index<backups.Items.Length;index++)
                    {
                        var candidate=backups.Items[index];
                        ImGui.PushID(index);
                        try
                        {
                            ImGui.TableNextRow();ImGui.TableNextColumn();ImGui.BeginDisabled(s.Busy||candidate.State!=BackupCandidateState.Candidate);
                            try{if(Button(TextKey.UseBackup,"SelectBackup"))chosen=candidate.Directory;}finally{ImGui.EndDisabled();}
                            ImGui.TableNextColumn();ImGui.TextUnformatted(Path.GetFileName(candidate.Directory));if(ImGui.IsItemHovered())ImGui.SetTooltip(candidate.Directory);
                            ImGui.TableNextColumn();ImGui.TextUnformatted(BackupTime(candidate));
                            ImGui.TableNextColumn();ViewQuality(BackupStatus(candidate),candidate.State!=BackupCandidateState.Candidate);
                            if(ImGui.IsItemHovered()&&candidate.Error is not null)ImGui.SetTooltip(candidate.Error);
                        }
                        finally{ImGui.PopID();}
                    }
                    if(chosen is not null){SelectRestoreDirectory(chosen);return;}
                }
                finally{ImGui.EndTable();}
            }
        }
        ImGui.Spacing();
        if(showRestoreSection){ImGui.SetNextItemOpen(true,ImGuiCond.Always);showRestoreSection=false;}
        if(!GameThemeChrome.Disclosure(T(TextKey.ViewDataRestore)+"###RestoreSection"))return;
        // Keep the validated source and stop-recording gate adjacent to the apply button.
        ImGui.BeginDisabled(s.Busy);
        try
        {
            var draftChanged=ViewInput(TextKey.BackupDirectory,"RestoreDirectory",ref restoreDirectory,1024);
            if(draftChanged)browser.ClearRestorePreview();
            ImGui.BeginDisabled(!Path.IsPathFullyQualified(restoreDirectory));
            try{if(Button(TextKey.PreviewRestore,"PreviewRestore")){browser.PreviewRestore(restoreDirectory);return;}}finally{ImGui.EndDisabled();}
            if(draftChanged||s.Restore is not { } preview||!browser.CanRestoreFrom(restoreDirectory))return;
            ImGui.TextWrapped(T(TextKey.ValidatedRestoreSource)+" "+preview.BackupDirectory);
            ImGui.TextWrapped(preview is { RemovedObservations: > 0, RemovedFrom: { } removedFrom }
                ? string.Format(CultureInfo.CurrentCulture,T(TextKey.RestoreLoses),removedFrom.ToLocalTime().ToString("yyyy-MM-dd HH:mm",CultureInfo.CurrentCulture),preview.RemovedObservations)
                : T(TextKey.RestoreLosesNone));
            var recording=capture.Status.Recording;
            var activeTarget=recording.Phase==RecordingPhase.Closing||recording.Phase!=RecordingPhase.Stopped&&string.Equals(recording.Path,s.Path,StringComparison.OrdinalIgnoreCase);
            if(activeTarget)ImGui.TextWrapped(T(TextKey.StopBeforeRestore));
            ImGui.BeginDisabled(activeTarget);
            try{if(Button(TextKey.ApplyRestore,"ApplyRestore"))browser.Restore(restoreDirectory);}finally{ImGui.EndDisabled();}
        }
        finally{ImGui.EndDisabled();}
    }

    private string BackupTime(BackupCandidate candidate)=>candidate.CreatedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")??T(TextKey.Unknown);

    private string BackupStatus(BackupCandidate candidate)=>T(candidate.State switch{BackupCandidateState.Candidate=>TextKey.BackupCandidate,
        BackupCandidateState.DifferentDataset=>TextKey.BackupDifferentDataset,BackupCandidateState.UnsupportedFormat=>TextKey.BackupUnsupported,_=>TextKey.BackupInvalid});

    private float[] BackupWidths(BackupCatalogSnapshot backups)=>ViewWidths("Backups",backups,()=>new[]
    {
        ViewFit(TextKey.UseBackup,13,[T(TextKey.UseBackup)],button:true),
        ViewFit(TextKey.Backup,22,backups.Items.Select(item=>Path.GetFileName(item.Directory)??"")),
        ViewFit(TextKey.ViewTime,20,backups.Items.Select(BackupTime)),
        ViewFit(TextKey.ViewState,23,backups.Items.Select(BackupStatus)),
    });

    private void SelectRestoreDirectory(string directory)
    {restoreDirectory=directory;browser.ClearRestorePreview();showRestoreSection=true;}
}
