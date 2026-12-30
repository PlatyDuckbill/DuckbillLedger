using System.Collections.Immutable;
using System.Text.Json.Serialization;
using DuckbillLedger.Core.Capture;

namespace DuckbillLedger.Core.Ledger;

/// <summary>Raw named-member values. No durability/spiritbond ticks, inferred action or physical
/// instance identity. Null attributes are unknown; observed zero fields remain actual zeros.</summary>
public sealed record EquipmentAttributes([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<ushort> Materia,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<byte> Grades,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<byte> Stains, uint GlamourId)
{
    public bool IsValid => (Materia.IsDefault && Grades.IsDefault || !Materia.IsDefault && Materia.Length == 5 && !Grades.IsDefault && Grades.Length == 5) &&
        (Stains.IsDefault || Stains.Length is 1 or 2);
    public bool SameValues(EquipmentAttributes other) => GlamourId == other.GlamourId && Materia.AsSpan().SequenceEqual(other.Materia.AsSpan()) &&
        Grades.AsSpan().SequenceEqual(other.Grades.AsSpan()) && Stains.AsSpan().SequenceEqual(other.Stains.AsSpan());
}
public sealed record EquipmentSlotSnapshot(int Slot, AssetKey? Asset, EquipmentAttributes? Attributes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsNonEquipment = false);
public sealed record EquipmentContainerSnapshot(int Container, ImmutableArray<EquipmentSlotSnapshot> Slots);
public sealed record EquipmentObservation(LedgerDomain Domain, long Epoch, bool IsBaseline, bool Available,
    ImmutableArray<EquipmentSlotSnapshot> Slots)
{
    public const string Source = "character-equipped-attributes/v1";
    public const int Container = 1000, MaximumSlots = 14;
    public static ImmutableArray<int> Containers { get; } = [0, 1, 2, 3, Container, .. CharacterArmouryProjector.Containers];
    public static int MaximumSlotsFor(int container) => container is >= 0 and <= 3 ? 60 : container == Container ? MaximumSlots :
        CharacterArmouryProjector.Containers.Contains(container) ? CharacterArmouryProjector.MaximumSlots : 0;
    public bool IsValid
    {
        get
        {
            var maximum = MaximumSlotsFor(Domain.Container);
            if (!Domain.IsValid || Domain.Kind != "character" || maximum == 0 || Epoch <= 0 || Slots.IsDefault) return false;
            if (!Available) return Slots.IsEmpty && !IsBaseline;
            if (Slots.Length == 0 || Slots.Length > maximum) return false;
            for (var i = 0; i < Slots.Length; i++)
            {
                var slot = Slots[i];
                if (slot is null || slot.Slot != i || (slot.IsNonEquipment ? slot.Asset is not null || slot.Attributes is not null :
                    slot.Asset is null ? slot.Attributes is not null : !slot.Asset.Value.IsValid || slot.Asset.Value.Namespace != AssetNamespace.Item ||
                    slot.Attributes is not null && (slot.Asset.Value.IsCollectable || !slot.Attributes.IsValid))) return false;
            }
            return true;
        }
    }
}
public sealed record EquipmentSavedObservation(long Commit, DateTimeOffset ObservedAt, LedgerDomain Domain, long Epoch,
    bool IsBaseline, bool Available, bool Applied, string Reason, EquipmentObservation? Original);
public sealed record EquipmentHistoryPage(Guid Dataset, Guid Revision, long Fence, HistoryRange Range,
    EquipmentSavedObservation? Current, ImmutableArray<EquipmentSavedObservation> Rows, HistoryCursor? Next, LedgerDomain? Selection = null);
