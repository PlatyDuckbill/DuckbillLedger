using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class FilterCandidateScenarios
{
    public static async Task RunAsync(string path, CharacterKey character, Action<bool, string> check)
    {
        var all = new HistoryFilter(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
        var item = all with { ItemId = 12042 };
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        using (var db = SqliteRuntime.Open(path, true))
        {
            foreach (var grouped in new[] { false, true })
            {
                var exact = LedgerReader.FilterCandidates(db, item, 6143, grouped);
                check(exact is not null && JsonSerializer.Deserialize<long[]>(exact)!.Length == LedgerReader.FilterCandidateLimit,
                    "Exact candidate bound prematurely discarded the narrow filter path.");
                check(LedgerReader.FilterCandidates(db, item, 6145, grouped) is null,
                    "Candidate overrun did not fall back to the complete query.");
                check(LedgerReader.FilterCandidates(db, all with { ItemId = uint.MaxValue }, 30001, grouped) == "[]",
                    "Missing item candidate preflight invented observations.");
            }
            var confirmed = LedgerReader.FilterCandidates(db, all with { Confidence = Confidence.Confirmed }, 4, true);
            check(confirmed is not null && JsonSerializer.Deserialize<long[]>(confirmed)!.ToHashSet().SetEquals([2, 4]),
                "A confidence match on a derived record failed to retain its quantity parent.");
            var raw = LedgerReader.FilterCandidates(db, all with { Confidence = Confidence.Confirmed }, 4, false);
            check(raw is not null && JsonSerializer.Deserialize<long[]>(raw)!.SequenceEqual([4]),
                "Raw confidence filtering included the derived record's quantity parent.");
        }
        var early = await reader.ActivitiesAsync(item, fence: 6143);
        var late = await reader.ActivitiesAsync(item, fence: 6145);
        check(early.Items.Length == 200 && early.Items[0].RootCommit == 6143 && early.Items[0].EvidenceCount == 1 &&
            late.Items[0].RootCommit == 6143 && late.Items[0].EvidenceCount == 3,
            "Candidate threshold/late classification changed frozen root or evidence rules.");
        var confirmedEarly = await reader.ActivitiesAsync(all with { Confidence = Confidence.Confirmed }, fence: 6143);
        check(confirmedEarly.Items.Length == 200 && confirmedEarly.Items[0].RootCommit == 6140,
            "Effective-confidence candidate mapping lost or promoted an unfinished quantity root.");
        var filters = new[] { item, all with { ItemId = uint.MaxValue }, all with { Domain = new LedgerDomain("character", character.ContentId, 99999).ToString() },
            all with { Confidence = Confidence.Confirmed }, all with { Confidence = Confidence.Estimated }, all with { GapsOnly = true },
            all with { Confidence = Confidence.Confirmed, GapsOnly = true } };
        var expected = new List<(string Raw, string Grouped)>();
        foreach (var filter in filters)
            expected.Add((JsonSerializer.Serialize((await reader.HistoryAsync(filter, fence: 4)).Items),
                JsonSerializer.Serialize((await reader.ActivitiesAsync(filter, fence: 4)).Items)));
        using (var db = SqliteRuntime.Open(path, false))
            SqliteRuntime.Execute(db, "DROP INDEX ix_history_confidence; DROP INDEX ix_history_gap");
        try
        {
            for (var i = 0; i < filters.Length; i++)
            {
                check(JsonSerializer.Serialize((await reader.HistoryAsync(filters[i], fence: 4)).Items) == expected[i].Raw,
                    "Optional filter indexes changed raw period/confidence/gap results.");
                check(JsonSerializer.Serialize((await reader.ActivitiesAsync(filters[i], fence: 4)).Items) == expected[i].Grouped,
                    "Read-only filter-index fallback changed grouped results.");
            }
            using var db = SqliteRuntime.Open(path, true);
            check(SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE name IN('ix_history_confidence','ix_history_gap')") == 0,
                "Read-only browse created optional history indexes.");
        }
        finally
        {
            using var db = SqliteRuntime.Open(path, false);
            var revision = LedgerReader.Revision(db);
            var count = SqliteRuntime.Long(db, "SELECT count(*) FROM Observations");
            LedgerSchema.Initialize(db, character, LedgerPurpose.Offline, existed: true);
            check(LedgerReader.Revision(db) == revision && SqliteRuntime.Long(db, "PRAGMA user_version") == 1 &&
                SqliteRuntime.Long(db, "SELECT count(*) FROM Observations") == count,
                "Filter-index upgrade changed source data or schema identity.");
        }
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); var observed = false;
        try { await reader.ActivitiesAsync(item, cancellationToken: cancelled.Token); }
        catch (OperationCanceledException) { observed = true; }
        check(observed, "Candidate lookup bypassed cancelled read admission.");
        Console.WriteLine("Filter candidate bounds, derived confidence, frozen fences and read-only legacy parity passed.");
    }
}
