using System.Collections.Immutable;
using System.Globalization;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public readonly record struct CabinetCatalogItem(uint Row, uint Item);
public sealed record CabinetReadbackContract(ImmutableArray<CabinetCatalogItem> Items)
{
    public bool IsValid => !Items.IsDefaultOrEmpty && Items.Length <= CharacterCabinetProjector.MaximumItems &&
        Items.All(item => item.Row <= 65535 && item.Item > 1) && Items.Select(item => item.Row).Distinct().Count() == Items.Length &&
        Items.Select(item => item.Item).Distinct().Count() == Items.Length;
}

/// <summary>Complete player armoire ownership readback. Default means unavailable; empty means
/// loaded and empty. This is a last-known location, never a receipt or an action classification.</summary>
public sealed class CharacterCabinetProjector
{
    public const string Source = "character-cabinet-view/v1";
    public const int Container = 40000; // Logical source identity, never cast to InventoryType.
    public const int MaximumItems = 4096;
    private LedgerSession session;
    private ImmutableHashSet<uint>? previous;
    private long epoch = 1, sequence;
    private LedgerDomain Domain => new("character", session.Character.ContentId, Container);
    public void Begin(LedgerSession value)
    {
        if (!value.IsValid) throw new ArgumentException("Valid character session required.");
        session = value; previous = null; epoch = 1; sequence = 0;
    }
    public ImmutableArray<LedgerDomain> Invalidate()
    {
        var domains = previous is null ? ImmutableArray<LedgerDomain>.Empty : [Domain];
        previous = null; epoch++; return domains;
    }
    public CharacterProjection Project(ImmutableArray<uint> storedItems, DateTimeOffset at, long monotonic)
    {
        if (!session.IsValid) throw new InvalidOperationException("Begin a character session first.");
        if (monotonic < 0) throw new ArgumentOutOfRangeException(nameof(monotonic));
        if (storedItems.IsDefault) return new(null, previous is null ? [] : Invalidate());
        if (storedItems.Length > MaximumItems || storedItems.Any(id => id <= 1) || storedItems.Distinct().Count() != storedItems.Length)
            throw new ArgumentException("Invalid complete armoire readback.");
        var next = storedItems.ToImmutableHashSet();
        if (previous is not null && previous.SetEquals(next)) return new(null, []);
        var keys = next.Union(previous ?? []).Order().ToArray();
        if (keys.Length > MaximumItems) return new(null, Invalidate());
        var values = keys.Where(id => previous is null || previous.Contains(id) != next.Contains(id)).Select(id =>
            new BalanceValue(new(AssetNamespace.Item, id), "Item " + id.ToString(CultureInfo.InvariantCulture), false,
                previous is null ? null : previous.Contains(id) ? 1 : 0, next.Contains(id) ? 1 : 0)).ToImmutableArray();
        var envelope = new CaptureEnvelope(session.Character, new(session.Id, Source, ++sequence), at, monotonic, Source,
            "PlayerArmoire; Cabinet.IsCabinetLoaded; complete static Cabinet row catalog; cached ownership last-known; no receipt/action/income inference",
            [new(Domain, epoch, previous is null, true, values)], []);
        if (!envelope.IsValid) throw new InvalidOperationException("Armoire observation exceeded ledger contract.");
        previous = next;
        return new(envelope, []);
    }

    // Only this complete single-location source may exceed the legacy 1024-value envelope limit.
    public static bool ValidEnvelope(CaptureEnvelope envelope) => envelope.ContractVersion == Source && envelope.Equipment is null &&
        envelope.Flows.IsEmpty && envelope.Updates.Length == 1 && envelope.Updates[0] is { } update &&
        update.Domain == new LedgerDomain("character", envelope.Character.ContentId, Container) && update.Verified && !update.Values.IsDefault &&
        update.Values.All(value => value is not null && value.Asset.Namespace == AssetNamespace.Item && value.Asset.Id > 1 &&
            !value.Asset.IsHq && !value.Asset.IsCollectable && !value.IsCurrency && value.Before is null or 0 or 1 && value.After is 0 or 1);
}
