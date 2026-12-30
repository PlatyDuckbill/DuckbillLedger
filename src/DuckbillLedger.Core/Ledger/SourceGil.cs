using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

/// <summary>Common read-only projection for selecting an original. Each concrete
/// row retains either unresolved quantities or classified money and confidence.</summary>
public interface IRankedGilRecord
{
    long Commit { get; }
    DateTimeOffset ObservedAt { get; }
    long Increase { get; }
    long Decrease { get; }
}

public interface IGilReview
{
    const int MaximumPerDirection = 10;
    Guid Dataset { get; }
    Guid Revision { get; }
    long Fence { get; }
    HistoryFilter Filter { get; }
    long Records { get; }
    long Increases { get; }
    long Decreases { get; }
    IReadOnlyList<IRankedGilRecord> LargestIncreases { get; }
    IReadOnlyList<IRankedGilRecord> LargestDecreases { get; }
    bool Matches(DashboardSnapshot view, HistoryFilter filter);
}

public sealed record SourceGilRecord(long Commit, DateTimeOffset ObservedAt, MoneySourceRow Amount) : IRankedGilRecord
{
    long IRankedGilRecord.Increase => Amount.Income(true);
    long IRankedGilRecord.Decrease => Amount.Expense(true);
}

public sealed record SourceGilReview(Guid Dataset, Guid Revision, long Fence, HistoryFilter Filter,
    long Records, long Increases, long Decreases, MoneySourceRow Total,
    ImmutableArray<SourceGilRecord> LargestIncreases, ImmutableArray<SourceGilRecord> LargestDecreases) : IGilReview
{
    IReadOnlyList<IRankedGilRecord> IGilReview.LargestIncreases => LargestIncreases;
    IReadOnlyList<IRankedGilRecord> IGilReview.LargestDecreases => LargestDecreases;

    public bool Matches(DashboardSnapshot view, HistoryFilter filter) =>
        filter.MoneyScope is MoneyHistoryScope.ConfirmedSource or MoneyHistoryScope.SourceWithEstimates &&
        filter.Cause == Total.Cause && filter.Group == Total.Group && Filter == filter && Dataset == view.Dataset &&
        Revision == view.Revision && Fence == view.Fence;
}
