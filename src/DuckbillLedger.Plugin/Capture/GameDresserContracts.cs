using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core.Capture;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

internal sealed class GameDresserContracts(IDataManager data, IPluginLog log)
{
    private Task<DresserReadbackContract?>? operation;
    public DresserReadbackContract? Snapshot => operation?.IsCompletedSuccessfully == true ? operation.Result : null;
    public void Start() => operation ??= Task.Run(() =>
    {
        try
        {
            var items = data.GetExcelSheet<Item>();
            var gear = items.Where(row => row.EquipSlotCategory.RowId != 0).Select(row => row.RowId).ToImmutableHashSet();
            var sets = data.GetExcelSheet<MirageStoreSetItem>().Where(row => row.RowId > 1).Select(row => (row.RowId,
                Parts: ImmutableArray.Create(row.MainHand.RowId, row.OffHand.RowId, row.Head.RowId, row.Body.RowId, row.Hands.RowId, row.Legs.RowId,
                    row.Feet.RowId, row.Earrings.RowId, row.Necklace.RowId, row.Bracelets.RowId, row.Ring.RowId)))
                .Where(row => row.Parts.Any(id => id != 0)).ToImmutableDictionary(row => row.RowId, row => row.Parts);
            var contract = new DresserReadbackContract(gear, sets);
            if (!contract.IsValid || sets.Keys.Any(id => !items.TryGetRow(id, out _))) throw new InvalidDataException("Dresser set/gear catalog needs review.");
            return contract;
        }
        catch (Exception e) { log.Warning(e, "DuckbillLedger: dresser catalog unavailable; other recording continues"); return null; }
    });
}
