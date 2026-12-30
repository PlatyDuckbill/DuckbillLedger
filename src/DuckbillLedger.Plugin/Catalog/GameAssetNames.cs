using Dalamud.Plugin.Services;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Catalog;

/// <summary>Static game-sheet lookup on AssetNameCache's single worker. Rows and SeStrings are
/// converted to plain text here and never sent to a writer or held by UI.</summary>
internal sealed class GameAssetNames(IDataManager data)
{
    private ExcelSheet<Item>? items;
    private ExcelSheet<EventItem>? eventItems;
    private ExcelSheet<ContentFinderCondition>? duties;
    private ExcelSheet<TerritoryType>? areas;
    private ExcelSheet<Quest>? quests;

    public ValueTask<string?> Lookup(AssetKey asset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? name = null;
        if (asset.Namespace == AssetNamespace.Item)
        {
            items ??= data.GetExcelSheet<Item>();
            if (items.TryGetRow(asset.Id, out var row)) name = row.Name.ExtractText();
        }
        else if (asset.Namespace == AssetNamespace.EventItem)
        {
            eventItems ??= data.GetExcelSheet<EventItem>();
            if (eventItems.TryGetRow(asset.Id, out var row)) name = row.Name.ExtractText();
        }
        return ValueTask.FromResult(name);
    }

    /// <summary>The name of a duty, a quest, or an area. Called on the single worker of PlaceNames.</summary>
    public string? Place(uint id, bool duty)
    {
        if (duty && id > QuestGil.FirstQuest)
        {
            quests ??= data.GetExcelSheet<Quest>();
            return quests.TryGetRow(id, out var quest) ? quest.Name.ExtractText() : null;
        }
        if (duty)
        {
            duties ??= data.GetExcelSheet<ContentFinderCondition>();
            return duties.TryGetRow(id, out var row) ? row.Name.ExtractText() : null;
        }
        areas ??= data.GetExcelSheet<TerritoryType>();
        return areas.TryGetRow(id, out var area) ? area.PlaceName.ValueNullable?.Name.ExtractText() : null;
    }
}
