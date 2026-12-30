using System.Collections.Immutable;
using System.Globalization;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Complete current-character physical key-item quantities. EventItem IDs retain their
/// own namespace and are not converted into normal item IDs or quest progress/reward causes.</summary>
public sealed class CharacterKeyItemsProjector(int container = 2004)
{
    public const string Source = "character-keyitems-view/v1";
    public const int MaximumSlots = 256;
    private LedgerSession session;
    private Dictionary<AssetKey, long>? previous;
    private long epoch = 1, sequence;
    public bool NeedsView => previous is null;

    public void Begin(LedgerSession value)
    {
        if (!value.IsValid || container < 4) throw new ArgumentException("Valid character and independent key-item domain required.");
        session = value; previous = null; epoch = 1; sequence = 0;
    }

    public ImmutableArray<LedgerDomain> Invalidate()
    {
        var gaps = previous is null ? ImmutableArray<LedgerDomain>.Empty : [Domain];
        previous = null; epoch++; return gaps;
    }

    public CharacterProjection Project(CharacterBag? view, DateTimeOffset observedAt, long monotonicTicks)
    {
        if (!session.IsValid) throw new InvalidOperationException("Begin a character session first.");
        if (monotonicTicks < 0) throw new ArgumentException("Invalid observation time.");
        if (view is null) return new(null, previous is null ? [] : Invalidate());
        if (view.Container != container || view.Slots.IsDefaultOrEmpty || view.Slots.Length > MaximumSlots)
            throw new ArgumentException("Invalid key-item coverage.");
        var next = new Dictionary<AssetKey, long>();
        foreach (var slot in view.Slots)
        {
            if (!slot.IsValid || !slot.IsEmpty && (slot.Asset.Namespace != AssetNamespace.EventItem || slot.Asset.IsHq || slot.Asset.IsCollectable || slot.Quantity <= 0))
                throw new ArgumentException("Invalid physical EventItem quantity.");
            if (!slot.IsEmpty) next[slot.Asset] = checked(next.GetValueOrDefault(slot.Asset) + slot.Quantity);
        }
        var changed = ImmutableArray.CreateBuilder<BalanceValue>();
        foreach (var asset in next.Keys.Concat(previous is null ? Enumerable.Empty<AssetKey>() : previous.Keys).Distinct().OrderBy(LedgerKeys.Asset, StringComparer.Ordinal))
        {
            var before = previous?.GetValueOrDefault(asset) ?? 0;
            var after = next.GetValueOrDefault(asset);
            if (previous is not null && before == after) continue;
            changed.Add(new(asset, "EventItem " + asset.Id.ToString(CultureInfo.InvariantCulture), false, previous is null ? null : before, after));
        }
        if (previous is not null && changed.Count == 0) return new(null, []);
        var observation = new CaptureEnvelope(session.Character, new(session.Id, Source, ++sequence), observedAt, monotonicTicks, Source,
            "CurrentCharacterKeyItems; physical EventItem namespace; bounded net quantities; cause unclassified; no quest progress/reward assertion; not a server receipt",
            [new(Domain, epoch, previous is null, true, changed.ToImmutable())], []);
        if (!observation.IsValid) throw new InvalidOperationException("Key-item observation exceeded ledger contract.");
        previous = next;
        return new(observation, []);
    }

    private LedgerDomain Domain => new("character", session.Character.ContentId, container);
}
