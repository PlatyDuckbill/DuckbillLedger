using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core.Capture;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Static equip eligibility only, prepared once away from Framework. Does not infer
/// item ownership, native freshness, a materia action or physical item continuity.</summary>
internal sealed class GameEquipmentContracts(IDataManager data, IPluginLog log)
{
    private Task<EquipmentReadbackContract?>? operation;
    public EquipmentReadbackContract? Snapshot => operation?.IsCompletedSuccessfully == true ? operation.Result : null;
    public void Start() => operation ??= Task.Run(() =>
    {
        try
        {
            var gear = data.GetExcelSheet<Item>().Where(row => row.EquipSlotCategory.RowId != 0).Select(row => row.RowId).ToImmutableHashSet();
            var materiaGear = data.GetExcelSheet<Item>().Where(row => row.EquipSlotCategory.RowId != 0 && row.MateriaSlotCount > 0).Select(row => row.RowId).ToImmutableHashSet();
            var dyeChannels = data.GetExcelSheet<Item>().Where(row => row.EquipSlotCategory.RowId != 0 && row.DyeCount is 1 or 2)
                .ToImmutableDictionary(row => row.RowId, row => row.DyeCount);
            var materia = data.GetExcelSheet<Materia>().Where(row => row.RowId is > 0 and <= ushort.MaxValue).ToImmutableDictionary(row => (ushort)row.RowId,
                row => row.Item.Select((item, grade) => (item.RowId, Grade: grade)).Where(pair => pair.RowId != 0 && pair.Grade <= byte.MaxValue)
                    .Select(pair => (byte)pair.Grade).ToImmutableHashSet());
            var stains = data.GetExcelSheet<Stain>().Where(row => row.RowId is > 0 and <= byte.MaxValue).Select(row => (byte)row.RowId).ToImmutableHashSet();
            ImmutableDictionary<(ushort, byte), uint>? materiaItems = null;
            ImmutableDictionary<byte, string>? stainNames = null;
            try
            {
                materiaItems = data.GetExcelSheet<Materia>().Where(row => row.RowId is > 0 and <= ushort.MaxValue)
                    .SelectMany(row => row.Item.Select((item, grade) => (Type: (ushort)row.RowId, Grade: grade, Item: item.RowId)))
                    .Where(pair => pair.Item != 0 && pair.Grade <= byte.MaxValue).ToImmutableDictionary(pair => (pair.Type, (byte)pair.Grade), pair => pair.Item);
                stainNames = data.GetExcelSheet<Stain>().Where(row => row.RowId is > 0 and <= byte.MaxValue)
                    .ToImmutableDictionary(row => (byte)row.RowId, row => row.Name.ExtractText());
            }
            catch (Exception e) { log.Warning(e, "DuckbillLedger: equipment display names unavailable; raw attribute capture continues"); }
            if (gear.IsEmpty || materia.IsEmpty || stains.IsEmpty) throw new InvalidDataException("Equipment sheet contract is empty.");
            return new EquipmentReadbackContract(gear, materia, stains, materiaGear, dyeChannels, materiaItems, stainNames);
        }
        catch (Exception e) { log.Warning(e, "DuckbillLedger: equipment attribute eligibility unavailable; quantity capture continues"); return null; }
    });
}
