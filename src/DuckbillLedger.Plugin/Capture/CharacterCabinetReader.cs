using System.Collections.Immutable;
using DuckbillLedger.Core.Capture;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework only. No request, game mutation, bitmap decoding, hook or pointer escapes.
/// Loaded cached ownership is last-known, not a server update/transaction receipt.</summary>
internal sealed unsafe class CharacterCabinetReader
{
    private const int MaximumBytes = 65536;
    private byte[]? previous;
    private ImmutableArray<uint> stored;
    public void Reset() { previous = null; stored = default; }
    public ImmutableArray<uint> Read(CabinetReadbackContract? contract)
    {
        if (contract is null || contract.Items.IsDefaultOrEmpty || contract.Items.Length > CharacterCabinetProjector.MaximumItems ||
            UIState.Addresses.Instance.Value == 0 || Cabinet.Addresses.IsItemInCabinet.Value == 0)
            return Unavailable();
        var state = UIState.Instance();
        if (state == null) return Unavailable();
        var cabinet = &state->Cabinet;
        if (!cabinet->IsCabinetLoaded()) return Unavailable();
        var vector = cabinet->UnlockedItems.WithOps;
        var first = (nuint)vector.First; var last = (nuint)vector.Last; var end = (nuint)vector.End;
        if (first == 0 || last <= first || end < last || end - first > MaximumBytes) return Unavailable();
        var length = checked((int)(last - first));
        var before = new ReadOnlySpan<byte>(vector.First, length).ToArray();
        var unchanged = previous is not null && before.AsSpan().SequenceEqual(previous);
        var result = stored;
        if (!unchanged)
        {
            var values = ImmutableArray.CreateBuilder<uint>();
            foreach (var item in contract.Items)
                if (cabinet->IsItemInCabinet(item.Row)) values.Add(item.Item);
            result = values.ToImmutable();
        }
        var after = cabinet->UnlockedItems.WithOps;
        if (!cabinet->IsCabinetLoaded() || after.First != vector.First || after.Last != vector.Last || after.End != vector.End ||
            !before.AsSpan().SequenceEqual(new ReadOnlySpan<byte>(after.First, length))) return Unavailable();
        previous = before; stored = result;
        return result;
    }
    private ImmutableArray<uint> Unavailable() { Reset(); return default; }
}
