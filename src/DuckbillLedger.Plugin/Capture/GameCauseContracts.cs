using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core.Capture;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Static sheet validation is independent of game callbacks and quantity capture.</summary>
internal sealed class GameCauseContracts(IDataManager data, IPluginLog log)
{
    private Task<ImmutableHashSet<uint>>? operation, itemMessages;
    private Task<ImmutableDictionary<uint, CraftRecipeEvidence>>? recipeOperation;
    private Task<ImmutableDictionary<uint, uint>>? questOperation;
    public void Start()
    {
        recipeOperation ??= Task.Run(LoadRecipes);
        questOperation ??= Task.Run(() =>
        {
            try { return data.GetExcelSheet<Quest>().Where(row => row.RowId > QuestGil.FirstQuest && row.GilReward > 0).ToImmutableDictionary(row => row.RowId, row => row.GilReward); }
            catch (Exception exception) { log.Warning(exception, "DuckbillLedger: quest rewards unavailable; their gil stays a general source"); return ImmutableDictionary<uint, uint>.Empty; }
        });
        // Only their numbers are used, in the report that the user can copy.
        itemMessages ??= Task.Run(() =>
        {
            try { return data.GetExcelSheet<LogMessage>().Where(row => row.Text.ToMacroString().Contains("<sheet(Item,", StringComparison.Ordinal)).Select(row => row.RowId).ToImmutableHashSet(); }
            catch (Exception exception) { log.Warning(exception, "DuckbillLedger: item messages unavailable for the status report; recording continues"); return []; }
        });
        operation ??= Task.Run(() =>
        {
            var valid = ImmutableHashSet.CreateBuilder<uint>();
            try
            {
                var sheet = data.GetExcelSheet<LogMessage>();
                foreach (var id in CauseLogContracts.Expected.Keys)
                    if (sheet.TryGetRow(id, out var row) && CauseLogContracts.Validate(id, row.Text.ToMacroString())) valid.Add(id);
                if (valid.Count != CauseLogContracts.Expected.Count)
                    log.Warning("DuckbillLedger: cause log contracts {Valid}/{Total}; unmatched contracts stay unclassified", valid.Count, CauseLogContracts.Expected.Count);
            }
            catch (Exception exception) { log.Error(exception, "DuckbillLedger: cause log sheet unavailable; quantity recording continues"); }
            return valid.ToImmutable();
        });
    }

    private ImmutableDictionary<uint, CraftRecipeEvidence> LoadRecipes()
    {
        try
        {
            var named = data.GetExcelSheet<Item>().Where(row => row.RowId > 1 && !row.Name.IsEmpty).Select(row => row.RowId).ToHashSet();
            var rows = data.GetExcelSheet<Recipe>().Where(row => row.RowId > 0 && row.ItemResult.RowId > 1).Select(row =>
                new CraftRecipeEvidence(row.RowId, row.ItemResult.RowId, row.AmountResult,
                    Ingredients(row))).ToImmutableArray();
            return CraftRecipeCatalog.Select(rows, named);
        }
        catch (Exception exception)
        {
            log.Warning(exception, "DuckbillLedger: crafting recipe evidence unavailable; existing log/quantity classification continues");
            return ImmutableDictionary<uint, CraftRecipeEvidence>.Empty;
        }
    }

    private static ImmutableArray<CraftIngredient> Ingredients(Recipe row)
    {
        var items = row.Ingredient; var amounts = row.AmountIngredient; var used = ImmutableArray.CreateBuilder<CraftIngredient>(items.Count);
        for (var i = 0; i < items.Count; i++) if (amounts[i] != 0) used.Add(new(items[i].RowId, amounts[i]));
        return used.ToImmutable();
    }

    public bool NamesItem(uint id) => itemMessages is { IsCompletedSuccessfully: true } known && known.Result.Contains(id);
    public long? QuestReward(uint quest) => questOperation is { IsCompletedSuccessfully: true } known && known.Result.TryGetValue(quest, out var reward) ? reward : null;
    public bool Ready => operation?.IsCompletedSuccessfully == true;
    public ImmutableHashSet<uint> Valid => Ready ? operation!.Result : [];
    public ImmutableDictionary<uint, CraftRecipeEvidence> Recipes => recipeOperation?.IsCompletedSuccessfully == true ? recipeOperation.Result : ImmutableDictionary<uint, CraftRecipeEvidence>.Empty;
}
