using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private void DrawMoneyExport(LedgerBrowserState s, MoneyCsvKind kind, MoneyTrendSnapshot? chart = null, bool? estimates = null)
    {
        var (label,help) = kind switch
        {
            MoneyCsvKind.Sources => (TextKey.MoneyCsvSources,TextKey.MoneyCsvSourcesHint),
            MoneyCsvKind.Trend => (TextKey.MoneyCsvTrend,TextKey.MoneyCsvTrendHint),
            MoneyCsvKind.Comparison => (TextKey.MoneyCsvComparison,TextKey.MoneyCsvComparisonHint),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        ViewSameLine(label);
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try
        {
            if (Button(label,"MoneyCsv/" + kind))
            {
                var request = new MoneyCsvRequest(kind,estimates ?? moneyEstimates,chart?.Period,chart?.SelectedSource);
                var suffix = kind switch
                {
                    MoneyCsvKind.Sources => "gil-sources",
                    MoneyCsvKind.Comparison => "gil-comparison",
                    _ => "gil-" + request.Period + (request.Source is { } cause ? "-" + cause : "")
                };
                var file = Stamp() + "-" + suffix + (request.IncludeEstimates ? "" : "-confirmed") + ".csv";
                browser.TryExportMoneyCsv(s,request,Path.Combine(configRoot,"exports",file));
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(T(help));
        }
        finally { ImGui.EndDisabled(); }
    }
}
