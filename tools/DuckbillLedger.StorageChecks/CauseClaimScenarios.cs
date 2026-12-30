using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CauseClaimScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9949);
        var s = new LedgerSession(Guid.NewGuid(), character); var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var filter = new HistoryFilter(new(at.AddDays(-1), at.AddDays(1)));
        var a = new AssetKey(AssetNamespace.Item, 9920); var b = new AssetKey(AssetNamespace.Item, 9921);
        var domain = new LedgerDomain("character", character.ContentId, 0);
        var path = Path.Combine(root, "cause-claims", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, s, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        var baseline = new CaptureEnvelope(character, new(s.Id, CharacterInventoryProjector.Source, 1), at.AddSeconds(-1), 0, "offline", "claim baseline",
            [new(domain, 1, true, true, [new(a, "a", false, null, 0), new(b, "b", false, null, 0)])], []);
        var q = baseline with { Id = baseline.Id with { Sequence = 2 }, ObservedAt = at, MonotonicTicks = 1000,
            Updates = [new(domain, 1, false, true, [new(a, "a", false, 0, 1), new(b, "b", false, 0, 1)])] };
        var log = new CauseLog(new(s.Id, CauseLogContracts.LogSource, 1), Guid.NewGuid(), 4322, CauseActor.Unknown, a, 1, 0, at, 1100);
        CaptureEnvelope Raw(CauseLog e) => new(character, e.Id, e.ObservedAt, e.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(e), [], []);
        CaptureEnvelope Match(CaptureEnvelope quantity, CauseLog evidence, long sequence)
        {
            var m = new CharacterCauseMatcher(1000); m.Begin(s);
            if (!m.AddQuantity(quantity) || !m.AddLog(evidence)) throw new InvalidOperationException("Claim matcher setup.");
            return m.Advance(4000).Single() with { Id = new(s.Id, CauseLogContracts.FlowSource, sequence) };
        }
        async Task<bool> Store(CaptureEnvelope e)
        {
            if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Claim admission setup.");
            await writer.FlushAsync();
            return (await reader.DetailAsync((await reader.HistoryAsync(filter)).Items.Single(row => row.Id == e.Id).Commit)).FlowVerified.All(v => v);
        }
        foreach (var e in new[] { baseline, q, Raw(log) })
            if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Claim persistence setup.");
        var first = Match(q, log, 1);
        check(await Store(first), "Initial estimated interpretation failed its applied proof.");
        var duplicate = first with { Id = first.Id with { Sequence = 2 } };
        check(!await Store(duplicate), "Estimated cause receipt was counted twice under another observation ID.");
        var anotherLog = log with { Id = log.Id with { Sequence = 2 }, Receipt = Guid.NewGuid(), LogId = 3554 };
        if (writer.TryEnqueue(Raw(anotherLog)) != AdmissionResult.Accepted) throw new InvalidOperationException("Alternate original setup.");
        check(!await Store(Match(q, anotherLog, 3)), "Another log/cause receipt reinterpreted an already claimed quantity asset.");
        var independentLog = log with { Id = log.Id with { Sequence = 3 }, Receipt = Guid.NewGuid(), Asset = b };
        if (writer.TryEnqueue(Raw(independentLog)) != AdmissionResult.Accepted) throw new InvalidOperationException("Disjoint log setup.");
        check(await Store(Match(q, independentLog, 4)), "Quantity claim guard rejected an independent disjoint asset.");
        var laterQ = q with { Id = q.Id with { Sequence = 3 }, MonotonicTicks = 1200,
            Updates = [new(domain, 1, false, true, [new(a, "a", false, 1, 2)])] };
        if (writer.TryEnqueue(laterQ) != AdmissionResult.Accepted) throw new InvalidOperationException("Later quantity setup.");
        check(!await Store(Match(laterQ, log, 5)), "One original result log was reused against a second applied quantity parent.");
        var freshLog = log with { Id = log.Id with { Sequence = 4 }, Receipt = Guid.NewGuid(), MonotonicTicks = 1300 };
        if (writer.TryEnqueue(Raw(freshLog)) != AdmissionResult.Accepted) throw new InvalidOperationException("Fresh log setup.");
        check(await Store(Match(laterQ, freshLog, 6)), "Claim guard deduplicated equal legitimate later result quantities.");
        var stats = await reader.StatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(stats.Rows.Sum(row => row.Estimated.ConversionIn) == 3 && (await reader.DashboardAsync(filter)).Totals.IsEmpty,
            "Stored estimated duplicates inflated statistics or confirmed totals.");
        await writer.DisposeAsync();
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "DROP INDEX ix_cause_parent; DROP INDEX ix_cause_log;");
        var bytes = File.ReadAllBytes(path);
        check((await reader.StatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Utc)).Rows.Sum(row => row.Estimated.ConversionIn) == 3 &&
            bytes.SequenceEqual(File.ReadAllBytes(path)), "Read-only legacy claim history required or recreated optional indexes.");
        // The next writer restores optional indexes; historical rejected originals remain present.
        await using var reopened = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), character), LedgerPurpose.Offline);
        using (var db = SqliteRuntime.Open(path, true))
            check(SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE name IN ('ix_cause_parent','ix_cause_log')") == 2 &&
                SqliteRuntime.Long(db, "PRAGMA user_version") == 1, "Claim protection changed format1 or failed old-writer index recovery.");
        await ParentCompletenessAsync(Path.Combine(root, "cause-completeness"), check);
        Console.WriteLine("Estimated receipt/log and per-asset quantity claims, legitimate disjoint/later evidence, statistics and optional-index compatibility passed.");
    }

    private static async Task ParentCompletenessAsync(string folder, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9948); var s = new LedgerSession(Guid.NewGuid(), character);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1); var filter = new HistoryFilter(new(at.AddDays(-1), at.AddDays(1)));
        await using var writer = await LedgerWorkspace.OpenAsync(Path.Combine(folder, "ledger.db"), s, LedgerPurpose.Offline);
        var reader = new LedgerReader(writer.DatabasePath, character, LedgerPurpose.Offline);
        var index = 0;
        foreach (var label in new[] { "omitted location", "wrong currency unit", "partly unverified receipt", "raw clock binding" })
        {
            index++; var crystal = label == "wrong currency unit"; var multiple = label is "omitted location" or "partly unverified receipt";
            var asset = new AssetKey(AssetNamespace.Item, crystal ? 4u : 9960u + (uint)index);
            var domains = multiple ? new[] { 0, 1 } : new[] { crystal ? 2001 : 0 };
            var baseline = new CaptureEnvelope(character, new(s.Id, CharacterInventoryProjector.Source, index * 10), at.AddSeconds(-1), 0, "offline", label,
                domains.Select(type => new DomainUpdate(new("character", character.ContentId, type), index, true, true, [new(asset, label, false, null, 0)])).ToImmutableArray(), []);
            var q = baseline with { Id = baseline.Id with { Sequence = index * 10 + 1 }, ObservedAt = at, MonotonicTicks = 1000,
                Updates = baseline.Updates.Select(u => u with { IsBaseline = false, Values = [u.Values[0] with { Before = 0, After = 1 }] }).ToImmutableArray() };
            var qty = label == "partly unverified receipt" ? 2 : 1;
            var log = new CauseLog(new(s.Id, CauseLogContracts.LogSource, index), Guid.NewGuid(), qty == 2 ? 4323u : 4322u,
                CauseActor.Unknown, asset, qty, 0, at, 1100);
            var raw = new CaptureEnvelope(character, log.Id, at, label == "raw clock binding" ? 1200 : 1100, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
            var legs = domains.Take(label == "omitted location" ? 1 : domains.Length).Select((type, ordinal) =>
                new FlowLeg(new("character", character.ContentId, type), asset, label, crystal, FlowKind.Conversion, 1, Confidence.Estimated,
                    label != "partly unverified receipt" || ordinal == 0, label, false, log.Receipt, ordinal, FlowCause.DesynthesisResult, q.Id.ToString(), log.Id.ToString())).ToImmutableArray();
            var forged = new CaptureEnvelope(character, new(s.Id, CauseLogContracts.FlowSource, index), at, 1000, "quantity-log-match/v1", label, [], legs);
            foreach (var e in new[] { baseline, q, raw, forged })
                if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Parent completeness setup: " + label);
            await writer.FlushAsync();
            var history = await reader.HistoryAsync(filter);
            check((await reader.DetailAsync(history.Items.Single(row => row.Id == q.Id).Commit)).Decisions.All(reason => reason.EndsWith(": applied", StringComparison.Ordinal)) &&
                (await reader.DetailAsync(history.Items.Single(row => row.Id == forged.Id).Commit)).FlowVerified.All(v => !v),
                "Shared numeric/raw proof accepted incomplete or mismatched original: " + label);
        }
    }
}
