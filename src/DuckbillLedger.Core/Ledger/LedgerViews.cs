using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

public sealed record ActivityAmount(AssetKey Asset, string Name, bool? IsCurrency, long? Change,
    long? StartingQuantity, bool Applied, bool LabelsComplete = true, bool FromQuantity = true)
{
    public bool MultipleUnits { get; init; }
}
public enum QuantityObservationKind { None, Baseline, Change, Mixed, Unknown }
/// <summary>An own item that went into the armoire or the dresser, or came out of it. StoreSide is the record of the store itself.</summary>
public readonly record struct StorageMove(bool Dresser, bool Put, bool StoreSide);
public sealed record LedgerActivity(long RootCommit, DateTimeOffset ObservedAt, string Kind,
    Confidence Confidence, bool HasGap, FlowCause Cause, FlowKind? FlowKind, int EvidenceCount,
    bool HasAdditionalChanges, ImmutableArray<ActivityAmount> Amounts)
{
    // Presentation of immutable originals, not flow confidence or a new stored classification.
    public QuantityObservationKind ObservationKind { get; init; }
    public ImmutableArray<FlowCause> Causes { get; init; } = [];
    /// <summary>The verified source of each item, when a record holds several items with sources of their own.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public ImmutableDictionary<AssetKey, FlowCause> ItemCauses { get; init; } = ImmutableDictionary<AssetKey, FlowCause>.Empty;
    /// <summary>Only the wallet legs counted in the selected dashboard source.
    /// Original simultaneous changes remain intact in Amounts and in the evidence.</summary>
    public MoneySourceRow? SelectedMoney { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public UnresolvedGil? UnresolvedAmount { get; init; }
    /// <summary>Everything that left one place was in another place of the same character in the same read:
    /// a job change, or equipment put away. Nothing was gained or lost.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool MovedOnly { get; init; }
    /// <summary>What a market purchase bought when the item arrived in another record. It is named by the notification and is not a change of this record.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public ActivityAmount? Bought { get; init; }
    /// <summary>The record in which that item arrived.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool BoughtArrival { get; init; }
    /// <summary>What the same exchange at a shop, or the same opened item, changed in other records. It is not a change of this record.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public ImmutableArray<ActivityAmount> Traded { get; init; } = [];
    /// <summary>Such another record. The one in which something was paid shows the whole exchange.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool TradedElsewhere { get; init; }
    /// <summary>What such an event was.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public FlowCause TradedAs { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public StorageMove? Storage { get; init; }
    /// <summary>Where the character stood. Older records have it only when gil changed.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public CapturePlace? Place { get; init; }
}
public sealed record ActivityPage(Guid Dataset, Guid Revision, long Fence,
    ImmutableArray<LedgerActivity> Items, HistoryCursor? Next);
public sealed record ActivityDetail(long RootCommit, long Fence, ImmutableArray<ObservationDetail> Records);

/// <summary>Sum over the queried observed locations only. Unknown/gapped locations never become zero.</summary>
public sealed record AssetHoldingTotal(AssetKey Asset, string Name, bool IsCurrency, long? KnownQuantity,
    bool Incomplete, ImmutableArray<Holding> Locations);

public static class LedgerViews
{
    /// <summary>A currency that can be read only at some places. Elsewhere its last seen amount is still shown, and named as such.</summary>
    public static bool LastSeen(Holding holding) => holding.Coverage == DomainCoverage.Gap && IsSeenAtPlace(holding.Domain);
    /// <summary>The game tells these only inside their content, or after the player opens the place.</summary>
    public static bool IsSeenAtPlace(LedgerDomain domain) => IsKept(domain) || domain.Kind == "character" &&
        domain.Container is Capture.CharacterCabinetProjector.Container or Capture.CharacterDresserProjector.Container;
    public static bool IsKept(LedgerDomain domain) => domain.Kind == "character" && Capture.CharacterCurrencyProjector.TryWallet(domain.Container, out var id) && Capture.KeptCurrencyContracts.IsSupported(id);

    public static ImmutableArray<AssetHoldingTotal> Holdings(DashboardSnapshot dashboard)
    {
        var incomplete = dashboard.Coverage.IsEmpty || dashboard.Coverage.Any(c => c.Coverage != DomainCoverage.LastKnown);
        return dashboard.Holdings.GroupBy(h => (h.Asset, h.IsCurrency)).Select(group =>
        {
            var locations = group.OrderBy(h => h.Domain.ToString(), StringComparer.Ordinal).ToImmutableArray();
            var known = locations.Where(h => h.Coverage == DomainCoverage.LastKnown || LastSeen(h)).ToArray();
            long? quantity = known.Length == 0 ? null : known.Aggregate(0L, (sum, h) => checked(sum + h.Quantity));
            return new AssetHoldingTotal(group.Key.Asset, locations[0].Name, group.Key.IsCurrency, quantity,
                incomplete || known.Length != locations.Length, locations);
        }).OrderByDescending(h => h.IsCurrency).ThenBy(h => LedgerKeys.Asset(h.Asset), StringComparer.Ordinal).ToImmutableArray();
    }
}
