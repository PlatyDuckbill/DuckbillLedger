using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed record OriginalLookup(Guid Dataset, Guid Revision, long Fence, long Commit,
    ObservationDetail? Detail, CauseLogWindow? Logs);

public sealed partial class LedgerBrowser
{
    /// <summary>Inspect one saved original in the current source/fence, independently of list
    /// filters and pagination. Rejection never cancels a newer task or changes prepared views.</summary>
    public bool TryOpenOriginal(DashboardSnapshot expected, long commit)
    {
        lock (gate)
        {
            if (stopped || state.Busy || state.Restore is not null || state.Path is null || stateDataEpoch != dataEpoch || expected is null ||
                !ReferenceEquals(state.Dashboard, expected) || commit < 1 || commit > expected.Fence) return false;
            state = state with { OriginalLookup = null };
            Start(async (snapshot, token) => snapshot with
            {
                OriginalLookup = await ReadOriginalAsync(snapshot, commit, token).ConfigureAwait(false)
            });
            return true;
        }
    }

    private static async Task<OriginalLookup> ReadOriginalAsync(LedgerBrowserState snapshot, long commit, CancellationToken token)
    {
        var expected = snapshot.Dashboard!;
        var reader = Reader(snapshot);
        ObservationDetail? detail;
        try { detail = await reader.DetailAsync(commit, token, expected.Dataset, expected.Revision, expected.Fence).ConfigureAwait(false); }
        catch (KeyNotFoundException) { detail = null; }
        var logs = detail is not null && LedgerReader.CanInspectCauseLogs(detail)
            ? await reader.CauseLogWindowAsync(commit, expected.Fence, expected.Dataset, expected.Revision, token).ConfigureAwait(false) : null;
        return new(expected.Dataset, expected.Revision, expected.Fence, commit, detail, logs);
    }
}
