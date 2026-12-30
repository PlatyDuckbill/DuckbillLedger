using Dalamud.Bindings.ImGui;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private void DrawAnnotationComparison(LedgerBrowserState s)
    {
        if (!ImGui.TreeNode(T(TextKey.AnnotationComparison) + "###AnnotationComparison")) return;
        try
        {
            ImGui.TextWrapped(T(TextKey.AnnotationComparisonNotice));
            ImGui.BeginDisabled(s.Busy);
            try
            {
                if (Button(TextKey.LoadAnnotationComparison, "LoadComparison")) browser.LoadAnnotationComparison();
                if (s.AnnotationComparison is not null)
                {
                    ImGui.SameLine();
                    if (Button(TextKey.ExportAnnotationComparison, "ExportComparison")) browser.ExportAnnotationComparison(Path.Combine(configRoot, "exports", Stamp() + "-user-comparison.csv"));
                }
            }
            finally { ImGui.EndDisabled(); }
            if (s.AnnotationComparison is not { } comparison) { ImGui.TextUnformatted(T(TextKey.ViewNotLoaded)); return; }
            ImGui.TextUnformatted($"{T(TextKey.ViewCommit)} #{comparison.Fence} · {T(TextKey.ComparisonRecordCount)} {comparison.Rows.Sum(row => row.Records):N0}");
            if (comparison.Rows.IsEmpty) { ImGui.TextWrapped(T(TextKey.NoAnnotations)); return; }
            foreach (var row in comparison.Rows)
            {
                ImGui.TextUnformatted($"{UserCategory(row.Classification)} · {T(TextKey.OriginalAutomaticConfidence)} {C(row.OriginalConfidence)} · {T(TextKey.ComparisonRecordCount)} {row.Records:N0}");
                ImGui.TextWrapped($"{T(TextKey.ComparisonNotes)} {row.WithNote:N0} · {T(TextKey.ComparisonGaps)} {row.WithGap:N0} · {T(TextKey.ComparisonApplied)} {row.WithAppliedComparison:N0} · {T(TextKey.ComparisonBaselines)} {row.WithAppliedBaselineValue:N0} · {T(TextKey.ComparisonUnapplied)} {row.WithUnappliedQuantity:N0}");
            }
        }
        finally { ImGui.TreePop(); }
    }
}
