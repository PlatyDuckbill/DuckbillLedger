using System.Collections.Immutable;
using System.Text;

namespace DuckbillLedger.Core.Inventory;

public enum RetainerEvidenceState
{
    NotObserved, Unavailable, NoCandidate, CharacterMismatch, CacheMissing, PreviousSessionCache,
    PhysicalUnavailable, ContextChanged, InvalidShape, UnsupportedAsset, ValuesDiffer, ValuesMatch,
}

/// <summary>Comparison evidence, deliberately incapable of issuing a VerifiedReceipt or ledger update.</summary>
public readonly record struct RetainerComparison(RetainerEvidenceState State, bool CurrentSessionCache = false,
    int CacheSlots = 0, int PhysicalSlots = 0, int MatchingAssets = 0, int DifferentAssets = 0,
    int UnsupportedAssets = 0, bool? GilMatches = null, string Pages = "");
public sealed record RetainerEvidenceSample(int Alias, DateTimeOffset At, long MonotonicTicks, RetainerComparison Comparison);
public sealed record RetainerEvidenceSnapshot(RetainerEvidenceSample? Current, ImmutableArray<RetainerEvidenceSample> Recent);

public static class RetainerEvidence
{
    public const int Slots = 175;

    public static RetainerComparison Compare(ulong character, ulong cacheCharacter, ulong candidate, ulong cacheOwner,
        bool currentSessionCache, ImmutableArray<InventoryValue> cache, ImmutableArray<InventoryValue> physical,
        bool? gilMatches = null)
    {
        if (character == 0 || character != cacheCharacter) return new(RetainerEvidenceState.CharacterMismatch);
        if (candidate == 0) return new(RetainerEvidenceState.NoCandidate);
        if (candidate != cacheOwner || cache.IsDefault) return new(RetainerEvidenceState.CacheMissing);
        if (cache.Length != Slots || cache.Any(v => !Valid(v))) return new(RetainerEvidenceState.InvalidShape);
        if (!currentSessionCache) return new(RetainerEvidenceState.PreviousSessionCache, CacheSlots: cache.Length);
        if (physical.IsDefault) return new(RetainerEvidenceState.PhysicalUnavailable, true, cache.Length);
        if (physical.Length != Slots || physical.Any(v => !Valid(v))) return new(RetainerEvidenceState.InvalidShape, true, cache.Length, physical.Length);
        var unsupported = cache.Count(Unsupported) + physical.Count(Unsupported);
        var a = Aggregate(cache); var b = Aggregate(physical);
        var keys = a.Keys.Union(b.Keys).ToArray();
        var equal = keys.Count(key => a.TryGetValue(key, out var x) && b.TryGetValue(key, out var y) && x == y);
        var different = keys.Length - equal;
        return new(unsupported > 0 ? RetainerEvidenceState.UnsupportedAsset : different > 0 || gilMatches == false
            ? RetainerEvidenceState.ValuesDiffer : RetainerEvidenceState.ValuesMatch,
            true, cache.Length, physical.Length, equal, different, unsupported, gilMatches,
            // Filled slots of each page: comparable with the number of items that were received for it.
            string.Join('/', physical.Chunk(Slots / 7).Select(page => page.Count(v => !v.IsEmpty))));
    }

    private static bool Valid(InventoryValue v) => v.IsEmpty || v.Asset.IsValid && v.Quantity is > 0 and <= int.MaxValue;
    private static bool Unsupported(InventoryValue v) => !v.IsEmpty && (v.Asset.IsCollectable || v.Asset.Namespace != AssetNamespace.Item);
    private static Dictionary<AssetKey, long> Aggregate(ImmutableArray<InventoryValue> slots)
    {
        var result = new Dictionary<AssetKey, long>();
        foreach (var value in slots.Where(v => !v.IsEmpty && !Unsupported(v)))
        { result.TryGetValue(value.Asset, out var old); result[value.Asset] = checked(old + value.Quantity); }
        return result;
    }

    public static string Report(RetainerEvidenceSnapshot snapshot)
    {
        var output = new StringBuilder("RetainerEvidence/v2; diagnostic-only; ReceiptAdapter=unavailable; DurableHistory=false\n" +
            "CurrentSessionCache=called-this-login-not-this-receipt; ValuesMatch=quantity-comparison-not-owner-or-full-receipt-proof; At=local-read-time\n");
        if (snapshot.Current is { } current) output.AppendLine(FormattableString.Invariant($"LastRead={current.At:O} Mono={current.MonotonicTicks}"));
        foreach (var value in snapshot.Recent.TakeLast(16))
        {
            var c = value.Comparison;
            output.AppendLine(FormattableString.Invariant($"{value.At:O} Mono={value.MonotonicTicks} R{value.Alias} State={c.State} CurrentSessionCache={c.CurrentSessionCache} Slots={c.CacheSlots}/{c.PhysicalSlots} MatchingAssets={c.MatchingAssets} DifferentAssets={c.DifferentAssets} Unsupported={c.UnsupportedAssets} GilMatches={c.GilMatches?.ToString() ?? "unknown"} Pages={(string.IsNullOrEmpty(c.Pages) ? "unknown" : c.Pages)}"));
        }
        return output.ToString();
    }
}

/// <summary>Bounded redacted transitions. Equal values never become freshness/receipt evidence.</summary>
public sealed class RetainerEvidenceTracker
{
    private readonly Dictionary<ulong, int> aliases = new(10);
    public RetainerEvidenceSnapshot Snapshot { get; private set; } = new(null, []);
    public void Reset() { aliases.Clear(); Snapshot = new(null, []); }
    public void Observe(ulong candidate, RetainerComparison comparison, DateTimeOffset at, long mono)
    {
        var alias = 0;
        if (candidate != 0 && !aliases.TryGetValue(candidate, out alias))
        {
            if (aliases.Count == 10) comparison = new(RetainerEvidenceState.InvalidShape);
            else { alias = aliases.Count + 1; aliases.Add(candidate, alias); }
        }
        var sample = new RetainerEvidenceSample(alias, at, mono, comparison);
        var history = Snapshot.Recent;
        if (Snapshot.Current is not { } previous || previous.Alias != alias || previous.Comparison != comparison)
        {
            if (history.Length == 16) history = history.RemoveAt(0);
            history = history.Add(sample);
        }
        Snapshot = new(sample, history);
    }
}
