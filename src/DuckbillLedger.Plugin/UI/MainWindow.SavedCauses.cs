using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    // The worker supplied a bounded, immutable set. Previewing it does not replace the
    // history selection, reopen the database or leave a navigation stack behind.
    private WeakReference<ObservationDetail>? evidenceOwner;
    private long evidenceClassification;
    private long evidenceMember;

    private void DrawStoredEvidence(ObservationDetail detail, LedgerBrowserState state, bool preview)
    {
        if (detail.RecordedGilMove is { } move)
        {
            ViewParagraph($"{T(TextKey.RecordGilAfter)} {move.WalletBefore:N0} > {move.WalletAfter:N0}");
            ViewParagraph($"{T(TextKey.RetainerGilAfter)} {move.RetainerBefore:N0} > {move.RetainerAfter:N0}");
        }
        else if (detail.RecordedCauseLog is { } log)
        {
            ViewParagraph($"LogId {log.LogId} · {Cause(CauseLogContracts.Cause(log))}");
            var actor = T(log.Actor == CauseActor.Local ? TextKey.SavedLogLocal : TextKey.Unknown);
            ViewParagraph($"{T(TextKey.SavedLogActor)} {actor} · {detail.Item.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}");
            var unit = T(CauseLogContracts.Binding(log.LogId).WalletOnly ? TextKey.SavedLogGil : TextKey.SavedLogUnit);
            ViewParagraph($"{LedgerKeys.Asset(log.Asset)} · {unit} {log.Quantity:N0}");
            if (log.Gil > 0) ViewParagraph($"{T(TextKey.SavedLogGil)} {log.Gil:N0}");
            if (log.CounterAsset is { } counter)
                ViewParagraph($"{T(TextKey.SavedLogCounter)} · {LedgerKeys.Asset(counter)} ×{log.CounterQuantity:N0}");
            if (!preview && detail.SavedCauses.IsEmpty && !detail.SavedCausesLimited)
                ViewParagraph(T(TextKey.SavedLogUnlinked));
        }
        else
        {
            if (detail.Item.Id.Source == CauseLogContracts.LogSource) ViewParagraph(T(TextKey.CauseWindowInvalid));
            ViewParagraph(detail.Item.Evidence);
        }
        if (preview) return;
        if (detail.SavedCausesLimited) ViewParagraph(T(TextKey.SavedEvidenceLimited));
        if (detail.SavedCauses.IsEmpty)
        {
            if (detail.Item.Id.Source == CauseLogContracts.FlowSource)
                ViewParagraph(T(TextKey.SavedEvidenceUnproven));
            return;
        }
        ImGui.PushID("SavedEvidence/" + detail.Item.Commit);
        try
        {
            ImGui.Separator();
            ViewParagraph(T(TextKey.SavedEvidence));
            ViewSameLine(TextKey.ViewHelp);
            ViewHelp(TextKey.SavedEvidenceNotice);
            foreach (var link in detail.SavedCauses)
                DrawSavedCause(detail, state, link);
            ImGui.Separator();
        }
        finally { ImGui.PopID(); }
    }

    private void DrawSavedCause(ObservationDetail owner, LedgerBrowserState state, OriginalCauseEvidence link)
    {
        var derived = link.Classification;
        var group = derived.Item.Commit;
        var names = derived.Original!.Flows.Select(leg => leg.Cause).Distinct().Select(Cause);
        ViewParagraph($"#{group} · {string.Join(" · ", names)} · {C(derived.Item.Confidence)}");
        ImGui.PushID("SavedGroup/" + group);
        try
        {
            ObservationDetail? selected = null;
            void Member(TextKey role, ObservationDetail record)
            {
                if (record.Item.Commit == owner.Item.Commit) return;
                var commit = record.Item.Commit;
                var active = evidenceMember == commit && evidenceClassification == group &&
                    evidenceOwner is { } weak && weak.TryGetTarget(out var previous) && ReferenceEquals(previous,owner);
                if (Button(role,$"PreviewEvidence/{group}/{commit}"))
                {
                    active = !active;
                    evidenceOwner = active ? new(owner) : null;
                    evidenceClassification = active ? group : 0;
                    evidenceMember = active ? commit : 0;
                    selected = null;
                }
                if (active) selected = record;
                var label = record.RecordedCauseLog is { } log
                    ? $"#{commit} · {Cause(CauseLogContracts.Cause(log))} · LogId {log.LogId}"
                    : $"#{commit} · {record.Item.ObservedAt.ToLocalTime():HH:mm:ss.fff}";
                if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize(label).X + 4 <=
                    ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X) ImGui.SameLine();
                ViewParagraph(label);
            }
            Member(TextKey.SavedQuantity,link.Quantity);
            Member(TextKey.SavedClassification,derived);
            foreach (var log in link.Logs) Member(TextKey.SavedLog,log);
            if (selected is null) return;

            ImGui.Separator();
            if (Button(TextKey.SavedEvidenceClose,"CloseSavedEvidence/" + group))
            {
                evidenceOwner = null;
                evidenceClassification = evidenceMember = 0;
                return;
            }
            ViewParagraph($"{T(TextKey.SavedEvidenceOpen)} · #{selected.Item.Commit} · {selected.Item.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}");
            DrawObservationDetail(selected,state,true);
        }
        finally { ImGui.PopID(); }
    }
}
