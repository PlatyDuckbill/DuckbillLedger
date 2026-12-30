using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private sealed record LinkAnchor(string Path, Guid Dataset, Guid Revision, HistoryItem Record);
    private LinkAnchor? linkAnchor;
    private UserLinkDraft? displayedLinkDraft;
    private int linkKind;
    private bool linkActive = true, linkSaving, includeUnlinked;
    private string linkNote = "";
    private long selectedLinkRecord;
    private WeakReference<DashboardSnapshot>? linksAttemptedSnapshot;
    private UserLinkQuery appliedLinkQuery = new();
    private string linksSourceKey = "";

    private string LinkKind(UserLinkKind kind) => T(kind switch
    {
        UserLinkKind.Transfer => TextKey.FlowTransfer, UserLinkKind.Conversion => TextKey.Conversion,
        UserLinkKind.Trade => TextKey.UserTrade, _ => TextKey.UserRelated,
    });
    private void TrackLinkSource(LedgerBrowserState s)
    {
        var source = $"{s.Path}/{s.Dashboard?.Dataset:N}/{s.Dashboard?.Revision:N}";
        if (source != linksSourceKey)
        {
            linksSourceKey = source; linkAnchor = null; appliedLinkQuery = new(); linksAttemptedSnapshot = null;
            selectedLinkRecord = 0; includeUnlinked = false; displayedLinkDraft = null;
        }
        if (!s.Busy && linkSaving)
        {
            linkSaving = false;
            if (s.Error is null) { linkAnchor = null; }
        }
    }
    private void DrawLinkActions(ObservationDetail detail, LedgerBrowserState s)
    {
        if (detail.Original is null || detail.Item.Kind is "Annotation" or "UserLink" or "Gap" || s.Dashboard is not { } dashboard) return;
        ImGui.PushID("LinkActions" + detail.Item.Commit);
        try
        {
            ImGui.BeginDisabled(s.Busy);
            try
            {
                if (Button(TextKey.SelectLinkRecord, "Select"))
                { linkAnchor = new(s.Path!, dashboard.Dataset, dashboard.Revision, detail.Item); browser.ClearLinkDraft(); }
                if (linkAnchor is { } anchor && anchor.Record.Commit != detail.Item.Commit)
                {
                    ImGui.SameLine();
                    if (Button(TextKey.PrepareUserLink, "Prepare")) browser.PrepareLink(anchor.Record, detail.Item);
                }
                if (Button(TextKey.RecordUserLinks, "View"))
                {
                    appliedLinkQuery = new(true, detail.Item.Commit); includeUnlinked = true; selectedLinkRecord = 0;
                    linksAttemptedSnapshot = CaptureRequestSnapshot(s.Dashboard); browser.LoadLinks(appliedLinkQuery);
                }
            }
            finally { ImGui.EndDisabled(); }
        }
        finally { ImGui.PopID(); }
    }
    private void DrawLinkWorkbench(LedgerBrowserState s)
    {
        if (linkAnchor is { } anchor)
        {
            ImGui.TextUnformatted($"{T(TextKey.SelectedLinkRecord)} #{anchor.Record.Commit} · {anchor.Record.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            ImGui.BeginDisabled(s.Busy);
            try { if (Button(TextKey.CancelUserLink, "ClearLinkSelection")) { linkAnchor = null; browser.ClearLinkDraft(); } }
            finally { ImGui.EndDisabled(); }
        }
        if (s.LinkDraft is not { } draft) { displayedLinkDraft = null; return; }
        if (!ReferenceEquals(displayedLinkDraft, draft))
        {
            displayedLinkDraft = draft; linkKind = (int)(draft.Previous?.Kind ?? UserLinkKind.Related);
            linkActive = draft.Previous?.Active ?? true; linkNote = draft.Previous?.Note ?? "";
        }
        ImGui.TextWrapped(T(TextKey.UserLinkNotice));
        ImGui.TextUnformatted($"#{draft.First.Commit} ↔ #{draft.Second.Commit} · {T(TextKey.ViewCommit)} #{draft.Fence}");
        ImGui.BeginDisabled(s.Busy);
        try
        {
            var kinds = Enum.GetValues<UserLinkKind>().Select(LinkKind).ToArray();
            GameThemeChrome.Combo(T(TextKey.UserLinkKind) + "###LinkKind", ref linkKind, kinds, kinds.Length);
            ImGui.Checkbox(T(TextKey.UserLinkActive) + "###LinkActive", ref linkActive);
            ImGui.InputTextMultiline(T(TextKey.UserNote) + "###LinkNote", ref linkNote, 2049,
                new Vector2(Math.Max(120, ImGui.GetContentRegionAvail().X - 90), 70));
            if (linkNote.Length > LedgerUserLinks.MaximumNoteLength)
            { var length = char.IsHighSurrogate(linkNote[511]) ? 511 : 512; linkNote = linkNote[..length]; }
            if (Button(TextKey.SaveUserLink, "SaveLink")) { linkSaving = true; browser.SaveLink(draft, (UserLinkKind)linkKind, linkActive, linkNote); }
            ImGui.SameLine();
            if (Button(TextKey.CancelUserAnnotation, "CancelLinkEdit")) browser.ClearLinkDraft();
        }
        finally { ImGui.EndDisabled(); }
        if (!draft.History.IsEmpty && ImGui.TreeNode(T(TextKey.UserLinkHistory) + "###LinkHistory"))
        {
            try
            {
                foreach (var edit in draft.History)
                {
                    ImGui.TextUnformatted($"#{edit.Commit} · {edit.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {LinkKind(edit.Kind)} · {T(edit.Active ? TextKey.UserLinkActive : TextKey.UserLinkInactive)}");
                    ImGui.TextWrapped(edit.Note);
                }
                if (draft.MoreHistory) ImGui.TextWrapped(T(TextKey.UserLinkHistoryLimited));
            }
            finally { ImGui.TreePop(); }
        }
        ImGui.Separator();
    }
    private void DrawLinks(LedgerBrowserState s)
    {
        ImGui.TextWrapped(T(TextKey.UserLinkNotice));
        ImGui.Checkbox(T(TextKey.IncludeUnlinked) + "###IncludeUnlinked", ref includeUnlinked);
        ImGui.BeginDisabled(s.Busy);
        try
        {
            if (Button(TextKey.LoadUserLinks, "LoadLinks"))
            {
                appliedLinkQuery = new(includeUnlinked, s.UserLinks?.Query.RecordCommit); selectedLinkRecord = 0;
                linksAttemptedSnapshot = CaptureRequestSnapshot(s.Dashboard); browser.LoadLinks(appliedLinkQuery, refresh: true); return;
            }
            ImGui.SameLine();
            if (Button(TextKey.AllUserLinks, "AllLinks"))
            {
                appliedLinkQuery = new(includeUnlinked); selectedLinkRecord = 0;
                linksAttemptedSnapshot = CaptureRequestSnapshot(s.Dashboard); browser.LoadLinks(appliedLinkQuery, refresh: true); return;
            }
        }
        finally { ImGui.EndDisabled(); }
        if (s.UserLinks is not { } page)
        {
            if (!s.Busy && s.Error is null && s.Dashboard is not null && !MatchesRequestSnapshot(linksAttemptedSnapshot, s.Dashboard))
            { linksAttemptedSnapshot = CaptureRequestSnapshot(s.Dashboard); browser.LoadLinks(appliedLinkQuery); }
            ImGui.TextUnformatted(T(TextKey.ViewNotLoaded)); return;
        }
        if (!s.Busy) appliedLinkQuery = page.Query;
        ImGui.TextUnformatted($"{T(TextKey.ViewCommit)} #{page.Fence} · {(page.Query.RecordCommit is { } target ? "#" + target : T(TextKey.Any))} · {T(page.Query.IncludeInactive ? TextKey.IncludeUnlinked : TextKey.UserLinkActive)}");
        ImGui.BeginDisabled(s.Busy);
        try
        {
            if (Button(TextKey.FirstAnnotations, "FirstLinks")) { selectedLinkRecord = 0; browser.NextLinks(first: true); return; }
            ImGui.SameLine(); ImGui.BeginDisabled(page.NextBeforeCommit is null);
            try { if (Button(TextKey.NextAnnotations, "NextLinks")) { selectedLinkRecord = 0; browser.NextLinks(); return; } }
            finally { ImGui.EndDisabled(); }
            if (Button(TextKey.ExportUserLinks, "ExportLinks")) browser.ExportLinks(Path.Combine(configRoot, "exports", Stamp() + "-user-links.csv"));
        }
        finally { ImGui.EndDisabled(); }
        if (page.Items.IsEmpty) ImGui.TextUnformatted(T(TextKey.NoUserLinks));
        var detailRendered = false;
        foreach (var link in page.Items)
        {
            ImGui.PushID("UserLink" + link.Commit);
            try
            {
                ImGui.TextUnformatted($"#{link.First.Commit} ↔ #{link.Second.Commit} · {LinkKind(link.Kind)} · {T(link.Active ? TextKey.UserLinkActive : TextKey.UserLinkInactive)} · {link.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                if (link.Note.Length > 0) ImGui.TextWrapped(link.Note);
                ImGui.BeginDisabled(s.Busy);
                try
                {
                    if (GameThemeChrome.Button($"#{link.First.Commit}###First")) { selectedLinkRecord = link.First.Commit; browser.ExpandLinkTarget(selectedLinkRecord); }
                    ImGui.SameLine();
                    if (GameThemeChrome.Button($"#{link.Second.Commit}###Second")) { selectedLinkRecord = link.Second.Commit; browser.ExpandLinkTarget(selectedLinkRecord); }
                    ImGui.SameLine();
                    if (Button(TextKey.EditUserLink, "EditLink")) browser.PrepareLink(link.First, link.Second);
                }
                finally { ImGui.EndDisabled(); }
                // Render an endpoint detail once, even when it belongs to several listed pairs.
                if (!detailRendered && s.Detail?.Item.Commit == selectedLinkRecord &&
                    (selectedLinkRecord == link.First.Commit || selectedLinkRecord == link.Second.Commit))
                { DrawObservationDetail(s.Detail, s); detailRendered = true; }
            }
            finally { ImGui.PopID(); }
        }
    }
}
