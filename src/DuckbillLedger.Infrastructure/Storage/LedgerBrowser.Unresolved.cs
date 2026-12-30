using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerBrowser
{
    // Keep the unresolved-only API strict for callers that cannot display
    // classified amounts. Both modes share one pinned inspection at a time.
    public bool TryLoadUnresolvedReview(LedgerBrowserState expected) =>
        expected.Filter.UnresolvedMoneyOnly && TryLoadGilReview(expected);
    public bool TryCloseUnresolvedReview(LedgerBrowserState expected) =>
        expected.UnresolvedReview is not null && TryCloseGilReview(expected);
    public bool TryOpenUnresolvedOriginal(LedgerBrowserState expected,UnresolvedGilRecord row) =>
        expected.UnresolvedReview is not null && TryOpenGilOriginal(expected,row);
    public bool TryCloseUnresolvedOriginal(LedgerBrowserState expected) =>
        expected.UnresolvedReview is not null && TryCloseGilOriginal(expected);

    public bool TryLoadGilReview(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || expected.GilReview is not null ||
                expected.Dashboard is not { } view) return false;
            var source = expected.Filter.MoneyScope is MoneyHistoryScope.SourceWithEstimates or MoneyHistoryScope.ConfirmedSource;
            if (!expected.Filter.UnresolvedMoneyOnly && !source) return false;
            Start(async (s,token) =>
            {
                var reader = Reader(s);
                if (source) return s with
                {
                    SourceReview = await reader.SourceGilAsync(s.Filter,view.Fence,view.Dataset,view.Revision,token).ConfigureAwait(false),
                    ReviewOriginal = null
                };
                return s with
                {
                    UnresolvedReview = await reader.UnresolvedGilAsync(s.Filter,view.Fence,view.Dataset,view.Revision,token).ConfigureAwait(false),
                    ReviewOriginal = null
                };
            });
            return true;
        }
    }

    public bool TryCloseGilReview(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || expected.GilReview is null) return false;
            state = state with { UnresolvedReview = null, SourceReview = null, ReviewOriginal = null };
            return true;
        }
    }

    public bool TryOpenGilOriginal(LedgerBrowserState expected, IRankedGilRecord row)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || expected.GilReview is not { } review ||
                !review.Matches(expected.Dashboard!,expected.Filter) || row is null ||
                !(review.LargestIncreases.Any(item=>ReferenceEquals(item,row)) ||
                  review.LargestDecreases.Any(item=>ReferenceEquals(item,row)))) return false;
            state = state with { ReviewOriginal = null };
            Start(async (s, token) => s with
            {
                ReviewOriginal = await ReadOriginalAsync(s, row.Commit, token).ConfigureAwait(false)
            });
            return true;
        }
    }

    public bool TryCloseGilOriginal(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || expected.GilReview is null || expected.ReviewOriginal is null) return false;
            state = state with { ReviewOriginal = null };
            return true;
        }
    }
}
