using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core.Capture;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

internal sealed class GameCabinetContracts(IDataManager data, IPluginLog log)
{
    private Task<CabinetReadbackContract?>? operation;
    public CabinetReadbackContract? Snapshot => operation?.IsCompletedSuccessfully == true ? operation.Result : null;
    public void Start() => operation ??= Task.Run(() =>
    {
        try
        {
            var items = data.GetExcelSheet<Item>();
            var catalog = new CabinetReadbackContract(data.GetExcelSheet<Cabinet>().Where(row => row.Item.RowId != 0)
                .Select(row => new CabinetCatalogItem(row.RowId, row.Item.RowId)).ToImmutableArray());
            if (!catalog.IsValid || catalog.Items.Any(row => !items.TryGetRow(row.Item, out _)))
                throw new InvalidDataException("Armoire catalog is incomplete, duplicate, unsupported or exceeds its bound.");
            return catalog;
        }
        catch (Exception e) { log.Warning(e, "DuckbillLedger: armoire catalog unavailable; other recording continues"); return null; }
    });
}
