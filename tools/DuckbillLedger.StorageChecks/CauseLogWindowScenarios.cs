using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CauseLogWindowScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "cause-log-window"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "ledger.db");
        var character = new CharacterKey(GameRegion.Korea, 9963);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        CaptureEnvelope Q(long seq, long? before, long after, DateTimeOffset time) => new(character,
            new(session.Id, CharacterInventoryProjector.Source, seq), time, seq * 1000,
            "character-current-view/v1", "Synthetic quantity original", [new(wallet, 1, before is null, true,
                [new(gil, "Gil", true, before, after)])], before is { } previous ?
                [new(wallet, gil, "Gil", true, FlowKind.Unknown, Math.Abs(after - previous), Confidence.Unclassified, true, "Synthetic unresolved quantity")] : []);
        CauseLog Log(long seq, uint id, long amount, DateTimeOffset time) => new(
            new(session.Id, CauseLogContracts.LogSource, seq), Guid.NewGuid(), id, CauseActor.Local,
            gil, amount, 0, time, 2000);
        CaptureEnvelope Raw(CauseLog log) => new(character, log.Id, log.ObservedAt, log.MonotonicTicks,
            "cause-log/v1", JsonSerializer.Serialize(log), [], []);
        var q = Q(2, 99939, 116259, at);
        var roulette = Log(1, 2246, 12000, at.AddMilliseconds(200));
        var role = Log(2, 2244, 4320, at.AddMilliseconds(300));
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        async Task Store(params CaptureEnvelope[] originals)
        {
            foreach (var original in originals)
                if (writer.TryEnqueue(original) != AdmissionResult.Accepted) throw new InvalidOperationException("Window fixture admission failed.");
            await writer.FlushAsync();
        }
        await Store(Q(1, null, 99939, at.AddSeconds(-10)), q, Raw(roulette), Raw(role),
            Raw(Log(3, 2163, 50, at.AddSeconds(-3))), Raw(Log(4, 1258, 25, at.AddSeconds(3))),
            Raw(Log(5, 2244, 1, at.AddSeconds(3).AddTicks(1))));
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        var filter = new HistoryFilter(new(at.AddDays(-1), at.AddDays(2)));
        var page = await reader.HistoryAsync(filter);
        var rootCommit = page.Items.Single(row => row.Id == q.Id).Commit;
        var baselineCommit = page.Items.Single(row => row.Id == q.Id with { Sequence = 1 }).Commit;
        var before = await reader.MoneyFlowAsync(filter.Range);
        var detail = await reader.DetailAsync(rootCommit);
        check(LedgerReader.CanInspectCauseLogs(detail), "Wallet original not eligible for independent saved-log inspection.");
        check(!LedgerReader.CanInspectCauseLogs(await reader.DetailAsync(baselineCommit)), "Baseline with no observed change offered log inspection.");
        var window = (await reader.CauseLogWindowAsync(rootCommit, page.Fence, page.Dataset, page.Revision))!;
        check(window.AnchorCommit == rootCommit && window.Anchor == q.Id && window.Dataset == page.Dataset &&
            window.Revision == page.Revision && window.Fence == page.Fence, "Saved-log window crossed its anchor/source snapshot.");
        check(window.Logs.Length == 4 && !window.HasMore && window.Logs.All(row => row.OriginalConsistent), "Saved-log bounds or original consistency failed.");
        check(window.Logs.Select(row => row.Log!.LogId).SequenceEqual(new uint[] { 2163, 2246, 2244, 1258 }), "Saved-log ordering or inclusive time edges changed.");
        check(window.WalletBefore == 99939 && window.WalletAfter == 116259, "Wallet numbers in diagnostic window changed.");
        check(window.Logs.Where(row => row.Log!.LogId is 2246 or 2244).Sum(row => row.Log!.Quantity) == 16320, "Combined bonus numeric originals lost.");
        check(await reader.CauseLogWindowAsync(baselineCommit, page.Fence, page.Dataset, page.Revision) is null, "Ineligible anchor produced an inspection window.");
        var matcher = new CharacterCauseMatcher(1000); matcher.Begin(session);
        matcher.AddQuantity(q); matcher.AddLog(roulette); matcher.AddLog(role);
        var interpretation = matcher.Advance(4000);
        check(interpretation.Length == 1 && interpretation[0].ContractVersion == MoneyBonusSet.Version &&
            interpretation[0].Flows.Length == 2 && interpretation[0].Flows.All(flow => flow.Confidence == Confidence.Estimated),
            "Complete Local bonus set lost the bounded v65 interpretation contract.");
        var after = await reader.MoneyFlowAsync(filter.Range);
        check(after.UnresolvedIn == before.UnresolvedIn && after.UnresolvedIn == 16320 && after.Income(true) == 0 &&
            after.LastBalance == before.LastBalance && after.Fence == before.Fence, "Read-only log inspection changed money flows, holdings or commits.");
        var support = window.SupportText();
        check(support.Contains("not-linked") && support.Contains("LogId=2244") && support.Contains("Quantity=4320") &&
            support.Contains("WalletBefore=99939") && support.Contains("AnchorMono=2000"), "Sanitized inspection report omitted numeric originals or qualification.");
        check(!support.Contains(session.Id.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
            !support.Contains(session.Id.ToString(), StringComparison.OrdinalIgnoreCase) &&
            !support.Contains(character.ContentId.ToString("x16")) && !support.Contains(path), "Inspection report leaked stable identities or database paths.");
        async Task Reject(Func<Task> action, string label)
        {
            var rejected = false;
            try { await action(); } catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or KeyNotFoundException) { rejected = true; }
            check(rejected, label);
        }
        await Reject(async () => { await reader.CauseLogWindowAsync(rootCommit, page.Fence, Guid.NewGuid(), page.Revision); }, "Foreign dataset admitted.");
        await Reject(async () => { await reader.CauseLogWindowAsync(rootCommit, page.Fence, page.Dataset, Guid.NewGuid()); }, "Stale revision admitted.");
        await Reject(async () => { await reader.CauseLogWindowAsync(rootCommit, page.Fence + 1, page.Dataset, page.Revision); }, "Future fence admitted.");
        await Reject(async () => { await reader.CauseLogWindowAsync(rootCommit, -1, page.Dataset, page.Revision); }, "Negative fence admitted.");
        await Reject(async () => { await reader.CauseLogWindowAsync(rootCommit, rootCommit - 1, page.Dataset, page.Revision); }, "Anchor outside fence admitted.");
        await Reject(async () => { await reader.CauseLogWindowAsync(987654321, page.Fence, page.Dataset, page.Revision); }, "Missing anchor admitted.");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel(); var observed = false;
            try { await reader.CauseLogWindowAsync(rootCommit, page.Fence, page.Dataset, page.Revision, cancelled.Token); }
            catch (OperationCanceledException) { observed = true; }
            check(observed, "Cancelled saved-log inspection continued reading.");
        }
        await Store(Raw(Log(6, 2244, 123, at.AddMilliseconds(250))));
        var frozen = (await reader.CauseLogWindowAsync(rootCommit, page.Fence, page.Dataset, page.Revision))!;
        var fresh = await reader.HistoryAsync(filter);
        var latest = (await reader.CauseLogWindowAsync(rootCommit, fresh.Fence, fresh.Dataset, fresh.Revision))!;
        check(frozen.Logs.Length == 4 && latest.Logs.Length == 5, "Late original leaked into frozen inspection or fresh inspection missed it.");
        using (var db = SqliteRuntime.Open(path, false))
        {
            using var tamper = SqliteRuntime.Command(db, "UPDATE Observations SET evidence='{' WHERE source=$s AND sequence=6", ("$s", CauseLogContracts.LogSource));
            tamper.ExecuteNonQuery();
        }
        var malformed = (await reader.CauseLogWindowAsync(rootCommit, fresh.Fence, fresh.Dataset, fresh.Revision))!;
        check(malformed.Logs.Count(row => row.Log is null && !row.OriginalConsistent) == 1 && malformed.Logs.Length == 5,
            "Malformed log either crashed the inspection, vanished or became valid proof.");
        using (var db = SqliteRuntime.Open(path, false))
        {
            using var tamper = SqliteRuntime.Command(db, "UPDATE Observations SET monotonic=monotonic+1 WHERE source=$s AND sequence=2", ("$s", CauseLogContracts.LogSource));
            tamper.ExecuteNonQuery();
        }
        var mismatched = (await reader.CauseLogWindowAsync(rootCommit, fresh.Fence, fresh.Dataset, fresh.Revision))!;
        check(mismatched.Logs.Single(row => row.Log?.Id == role.Id).OriginalConsistent == false, "Metadata/original mismatch was presented as validated.");
        // Ordinary browser selections automatically load this independent view, even under unresolved-only filters.
        var browser = new LedgerBrowser();
        try
        {
            browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
            browser.OpenUnresolvedMoneyHistory(browser.State.MoneyFlow!); await browser.PendingOperation;
            browser.ExpandActivity(rootCommit); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.ActivityDetail?.RootCommit == rootCommit &&
                browser.State.NearbyCauseLogs?.Logs.Length == 5 && browser.State.Filter.UnresolvedMoneyOnly,
                "Grouped unresolved detail hid independent logs or changed filters.");
            browser.Expand(rootCommit); await browser.PendingOperation;
            check(browser.State.Detail?.Item.Commit == rootCommit && browser.State.NearbyCauseLogs?.AnchorCommit == rootCommit,
                "Raw detail did not load the same fenced log window.");
            browser.Expand(baselineCommit); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.NearbyCauseLogs is null, "Ineligible selection retained old logs.");
            browser.Expand(rootCommit); await browser.PendingOperation;
            browser.Refresh(); await browser.PendingOperation;
            check(browser.State.NearbyCauseLogs is null && browser.State.Error is null, "Refresh retained old log inspection.");
            browser.Expand(rootCommit); browser.ResetFilters(); await browser.PendingOperation;
            check(browser.State.NearbyCauseLogs is null && browser.State.Error is null && !browser.State.Busy,
                "Replaced detail request published stale logs or poisoned refresh.");
        }
        finally { await browser.StopAsync(); }
        var empty = Q(3, 116259, 116260, at.AddSeconds(30)); await Store(empty);
        fresh = await reader.HistoryAsync(filter);
        var emptyCommit = fresh.Items.Single(row => row.Id == empty.Id).Commit;
        var emptyWindow = (await reader.CauseLogWindowAsync(emptyCommit, fresh.Fence, fresh.Dataset, fresh.Revision))!;
        check(emptyWindow.Logs.IsEmpty && !emptyWindow.HasMore, "No saved logs was turned into a fabricated reward or truncated result.");
        for (var i = 0; i < 70; i++) await Store(Raw(Log(100 + i, 2244, i + 1, at.AddMilliseconds(i))));
        fresh = await reader.HistoryAsync(filter);
        var capped = (await reader.CauseLogWindowAsync(rootCommit, fresh.Fence, fresh.Dataset, fresh.Revision))!;
        check(capped.Logs.Length == 64 && capped.HasMore, "Saved-log query failed its hard64 row bound or truncation indicator.");
        check(capped.SupportText().Contains("Truncated=True") && capped.SupportText().Split("Commit=").Length <= 66,
            "Bounded support copy concealed truncation or expanded all originals.");
        await writer.DisposeAsync();
        var otherSession = new LedgerSession(Guid.NewGuid(), character);
        await using (var other = await LedgerWorkspace.OpenAsync(path, otherSession, LedgerPurpose.Offline))
        {
            var log = Log(1, 2244, 777, at) with { Id = new(otherSession.Id, CauseLogContracts.LogSource, 1) };
            check(other.TryEnqueue(Raw(log)) == AdmissionResult.Accepted, "Other-session fixture admission failed.");
            await other.FlushAsync();
        }
        fresh = await reader.HistoryAsync(filter);
        var isolated = (await reader.CauseLogWindowAsync(emptyCommit, fresh.Fence, fresh.Dataset, fresh.Revision))!;
        check(isolated.Logs.IsEmpty, "Other-session originals leaked into selected session.");
        var oldSession = (await reader.CauseLogWindowAsync(rootCommit, fresh.Fence, fresh.Dataset, fresh.Revision))!;
        check(oldSession.Logs.All(row => row.Log?.Quantity != 777), "Other-session original entered capped inspection.");
    }
}
