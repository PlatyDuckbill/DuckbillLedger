using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

/// <summary>Only the verified, unreplaced wallet legs of the selected observation.
/// Opposite directions never cancel out here or become confirmed flows.</summary>
public readonly record struct UnresolvedGil(long Increase, long Decrease);

public sealed record UnresolvedGilRecord(long Commit, DateTimeOffset ObservedAt, UnresolvedGil Amount) : IRankedGilRecord
{
    long IRankedGilRecord.Increase => Amount.Increase;
    long IRankedGilRecord.Decrease => Amount.Decrease;
}

public sealed record UnresolvedGilReview(Guid Dataset, Guid Revision, long Fence, HistoryFilter Filter,
    long Records, long Increases, long Decreases, UnresolvedGil Total,
    ImmutableArray<UnresolvedGilRecord> LargestIncreases, ImmutableArray<UnresolvedGilRecord> LargestDecreases) : IGilReview
{
    public const int MaximumPerDirection = IGilReview.MaximumPerDirection;
    IReadOnlyList<IRankedGilRecord> IGilReview.LargestIncreases => LargestIncreases;
    IReadOnlyList<IRankedGilRecord> IGilReview.LargestDecreases => LargestDecreases;
    public bool Matches(DashboardSnapshot view, HistoryFilter filter) =>
        filter.UnresolvedMoneyOnly && Filter == filter && Dataset == view.Dataset &&
        Revision == view.Revision && Fence == view.Fence;
}
