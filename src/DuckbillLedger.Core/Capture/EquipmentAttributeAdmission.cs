using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public sealed record EquipmentReadbackContract(ImmutableHashSet<uint> Gear,
    ImmutableDictionary<ushort, ImmutableHashSet<byte>> MateriaGrades, ImmutableHashSet<byte> Stains, ImmutableHashSet<uint> MateriaGear,
    ImmutableDictionary<uint, byte> DyeChannels, ImmutableDictionary<(ushort Type, byte Grade), uint>? MateriaItems = null,
    ImmutableDictionary<byte, string>? StainNames = null)
{
    public uint? MateriaItem(ushort type, byte grade) => MateriaItems is not null && MateriaItems.TryGetValue((type, grade), out var item) && item != 0 ? item : null;
}

public static class EquipmentAttributeAdmission
{
    public static bool Accept(AssetKey asset, EquipmentAttributes value, EquipmentReadbackContract contract)
    {
        if (!asset.IsValid || asset.Namespace != AssetNamespace.Item || asset.IsCollectable || !value.IsValid || !contract.Gear.Contains(asset.Id) ||
            value.GlamourId != 0 && !contract.Gear.Contains(value.GlamourId)) return false;
        if (!value.Materia.IsDefault)
        {
            if (!contract.MateriaGear.Contains(asset.Id)) return false;
            for (var i = 0; i < value.Materia.Length; i++)
                if (value.Materia[i] == 0 ? value.Grades[i] != 0 : !contract.MateriaGrades.TryGetValue(value.Materia[i], out var grades) || !grades.Contains(value.Grades[i])) return false;
        }
        return value.Stains.IsDefault || contract.DyeChannels.TryGetValue(asset.Id, out var channels) && channels == value.Stains.Length &&
            value.Stains.All(id => id == 0 || contract.Stains.Contains(id));
    }
}
