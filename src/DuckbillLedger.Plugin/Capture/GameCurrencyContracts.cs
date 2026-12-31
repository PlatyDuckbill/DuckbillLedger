using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core.Capture;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Static sheet checks run away from game callbacks. Missing/changed rows disable only
/// their supported currency; no translated item-name parsing or full Item-sheet frame scans.</summary>
internal sealed class GameCurrencyContracts(IDataManager data, IPluginLog log)
{
    private sealed record Snapshot(ImmutableHashSet<uint> Valid, ImmutableDictionary<uint, int> TomestoneSlots, ImmutableHashSet<uint> Kept);
    private Task<Snapshot>? operation;
    public bool Ready => operation?.IsCompletedSuccessfully == true;
    public ImmutableHashSet<uint> Valid => Ready ? operation!.Result.Valid : [];
    public ImmutableDictionary<uint, int> TomestoneSlots => Ready ? operation!.Result.TomestoneSlots : ImmutableDictionary<uint, int>.Empty;
    public ImmutableHashSet<uint> Kept => Ready ? operation!.Result.Kept : [];
    public void Start() => operation ??= Task.Run(() =>
    {
        var valid = ImmutableHashSet.CreateBuilder<uint>();
        var kept = ImmutableHashSet.CreateBuilder<uint>();
        var slots = ImmutableDictionary<uint, int>.Empty;
        try
        {
            var items = data.GetExcelSheet<Item>();
            try { slots = TomestoneReadback.Select(data.GetExcelSheet<TomestonesItem>()
                .Where(t => t.Item.RowId != 0 && t.Tomestones.RowId != 0).Take(TomestoneReadback.MaximumRows + 1)
                .Select(t => new TomestoneSheetRow(t.Item.RowId, t.Tomestones.RowId, t.CurrencyInventorySlot)).ToImmutableArray()); }
            catch (Exception exception) { log.Warning(exception, "DuckbillLedger: tomestone contract unavailable; other wallets continue"); }
            foreach (var contract in CharacterCurrencyContracts.All)
                if (items.TryGetRow(contract.ItemId, out var row) && CharacterCurrencyContracts.ValidSheetRow(row.RowId,
                    row.ItemUICategory.RowId, row.ItemSearchCategory.RowId, row.EquipSlotCategory.RowId, row.Name.ExtractText()) &&
                    (contract.Getter != CurrencyGetter.Tomestones || slots.ContainsKey(contract.ItemId))) valid.Add(contract.ItemId);
            foreach (var id in KeptCurrencyContracts.All)
                if (items.TryGetRow(id, out var row) && KeptCurrencyContracts.ValidSheetRow(id, row.ItemUICategory.RowId, row.ItemSearchCategory.RowId, row.EquipSlotCategory.RowId, row.Name.ExtractText())) kept.Add(id);
            if (valid.Count != CharacterCurrencyContracts.All.Length)
                log.Warning("DuckbillLedger: currency contracts {Valid}/{Total}; unsupported wallets remain unknown", valid.Count, CharacterCurrencyContracts.All.Length);
        }
        catch (Exception exception) { log.Error(exception, "DuckbillLedger: currency sheet unavailable; body quantity recording continues"); }
        return new Snapshot(valid.ToImmutable(), slots, kept.ToImmutable());
    });
}
