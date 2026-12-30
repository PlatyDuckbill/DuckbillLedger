using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private void DrawCauseLogWindow(ObservationDetail detail, LedgerBrowserState state)
    {
        if (state.NearbyCauseLogs is not { } window || state.Dashboard is not { } view ||
            window.AnchorCommit != detail.Item.Commit || window.Anchor != detail.Item.Id || window.Dataset != view.Dataset ||
            window.Revision != view.Revision || window.Fence != view.Fence) return;
        ImGui.PushID("IndependentCauseLogs" + detail.Item.Commit);
        try
        {
            if (!GameThemeChrome.Disclosure(T(TextKey.CauseWindowTitle))) return;
            ImGui.TextWrapped(T(TextKey.CauseWindowNotice));
            ImGui.TextWrapped($"{window.FromUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} ~ {window.ToUtc.ToLocalTime():HH:mm:ss} · {window.Logs.Length}/{CauseLogWindow.MaximumLogs}");
            if (Button(TextKey.CauseWindowCopy, "CopyCauseWindow"))
            {
                var report = window.SupportText();
                var version = typeof(MainWindow).Assembly.GetName().Version;
                ImGui.SetClipboardText(report.Insert(report.IndexOf('\n') + 1, $"Plugin={version}\n"));
            }
            if (window.HasMore) ImGui.TextWrapped(T(TextKey.CauseWindowTruncated));
            if (window.Logs.IsEmpty) { ImGui.TextWrapped(T(TextKey.CauseWindowEmpty)); return; }
            foreach (var row in window.Logs)
            {
                ImGui.Separator();
                ImGui.TextWrapped($"#{row.Commit} · {row.ObservedAt.ToLocalTime():HH:mm:ss.fff} · mono {row.MonotonicTicks}");
                if (row.Log is not { } log) { ImGui.TextWrapped(T(TextKey.CauseWindowInvalid)); continue; }
                ImGui.TextWrapped($"LogId {log.LogId} · {Cause(CauseLogContracts.Cause(log))} · Actor {log.Actor}");
                ImGui.TextWrapped($"{LedgerKeys.Asset(log.Asset)} · Quantity {log.Quantity:N0} · Gil {log.Gil:N0}");
                if (!row.OriginalConsistent) ImGui.TextWrapped(T(TextKey.CauseWindowInvalid));
            }
        }
        finally { ImGui.PopID(); }
    }
}
