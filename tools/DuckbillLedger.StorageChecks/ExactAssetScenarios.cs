using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.VisualBasic.FileIO;

internal static class ExactAssetScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "exact-asset"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "ledger.db");
        var character = new CharacterKey(GameRegion.Korea, 9968);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var domain = new LedgerDomain("character", character.ContentId, 0);
        var start = DateTimeOffset.Parse("2026-12-28T00:00:00Z");
        var range = new HistoryRange(start.AddMinutes(-1), start.AddDays(1));
        AssetKey[] assets = [new(AssetNamespace.Item, 42), new(AssetNamespace.Item, 42, true),
            new(AssetNamespace.Item, 42, isCollectable: true, collectability: 100),
            new(AssetNamespace.Item, 42, isCollectable: true, collectability: 200),
            new(AssetNamespace.EventItem, 42), new(AssetNamespace.ContentResource, 42, resourceScope: 1),
            new(AssetNamespace.ContentResource, 42, resourceScope: 2)];
        var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        long sequence = 0;
        void Add(ImmutableArray<BalanceValue> values, ImmutableArray<FlowLeg> flows, bool baseline = false)
        {
            var next = ++sequence;
            var value = new CaptureEnvelope(character, new(session.Id, "synthetic-exact/v1", next), start.AddMinutes(next), next,
                "synthetic/v1", "isolated exact-identity fixture", [new(domain, 1, baseline, true, values)], flows);
            if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Exact identity fixture rejected.");
        }
        try
        {
            Add(assets.Select(a => new BalanceValue(a, "Synthetic " + LedgerKeys.Asset(a), false, null, 100)).ToImmutableArray(), [], true);
            for (var i = 0; i < assets.Length; i++)
                Add([new(assets[i], "Synthetic", false, 100, 110 + i)],
                    [new(domain, assets[i], "Synthetic", false, FlowKind.Acquisition, 10 + i, Confidence.Confirmed, true, "synthetic exact flow", Cause: FlowCause.NpcSale)]);
            await writer.FlushAsync();
            var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
            var numeric = new HistoryFilter(range, 42);
            var broad = await reader.HistoryAsync(numeric);
            check(broad.Items.Length == 8 && (await reader.DashboardAsync(numeric)).Totals.Length == 7,
                "Legacy numeric-only filtering stopped including quality/namespace/scope variants.");
            Console.WriteLine("Numeric-only pre-fix navigation contract reproduced: 8 originals / 7 distinct identities for ID42.");
            for (var i = 0; i < assets.Length; i++)
            {
                var asset = assets[i]; var filter = numeric with { ExactAsset = asset };
                var page = await reader.HistoryAsync(filter, pageSize: 1);
                var second = await reader.HistoryAsync(filter, pageSize: 1, cursor: page.Next, fence: page.Fence, dataset: page.Dataset, revision: page.Revision);
                check(page.Items.Length == 1 && second.Items.Length == 1 && second.Next is null && page.Items[0].Commit == i + 2 && second.Items[0].Commit == 1,
                    "Exact raw pagination included another identity: " + LedgerKeys.Asset(asset));
                var grouped = await reader.ActivitiesAsync(filter, pageSize: 1);
                var groupedNext = await reader.ActivitiesAsync(filter, pageSize: 1, cursor: grouped.Next, fence: grouped.Fence, dataset: grouped.Dataset, revision: grouped.Revision);
                check(grouped.Items.Single().RootCommit == i + 2 && groupedNext.Items.Single().RootCommit == 1 && groupedNext.Next is null,
                    "Exact grouped candidate selection lost or broadened an identity.");
                var dashboard = await reader.DashboardAsync(filter);
                check(dashboard.Holdings.Single().Asset == asset && dashboard.Holdings[0].Quantity == 110 + i &&
                    dashboard.Totals.Single().Asset == asset && dashboard.Totals[0].Acquired == 10 + i,
                    "Exact dashboard holdings or totals included sibling identities.");
                var financial = await reader.StatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
                var quantities = await reader.QuantityStatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
                check(financial.Rows.Single().Asset == asset && financial.Rows[0].Confirmed.Acquired == 10 + i &&
                    quantities.Rows.Single().Asset == asset && quantities.Rows[0].ObservedNet == 10 + i,
                    "Exact asset filter only selected records, not individual statistics legs.");
            }
            // One observation can carry multiple identities. Matching the observation must not
            // pull another asset's cause or amount into filtered financial summaries.
            Add([new(assets[0], "NQ", false, 110, 111), new(assets[1], "HQ", false, 111, 112)],
                [new(domain, assets[0], "NQ", false, FlowKind.Acquisition, 1, Confidence.Confirmed, true, "synthetic NQ cause", Cause: FlowCause.NpcSale),
                 new(domain, assets[1], "HQ", false, FlowKind.Acquisition, 1, Confidence.Confirmed, true, "synthetic HQ cause", Cause: FlowCause.NpcPurchase)]);
            await writer.FlushAsync();
            var wrongCause = numeric with { ExactAsset = assets[0], Cause = FlowCause.NpcPurchase };
            check((await reader.HistoryAsync(wrongCause)).Items.IsEmpty && (await reader.ActivitiesAsync(wrongCause)).Items.IsEmpty &&
                (await reader.StatisticsAsync(wrongCause, StatisticsPeriod.Day, TimeZoneInfo.Utc)).Rows.IsEmpty,
                "A sibling identity supplied a selected asset's automatic cause.");
            var rightCause = numeric with { ExactAsset = assets[1], Cause = FlowCause.NpcPurchase };
            check((await reader.HistoryAsync(rightCause)).Items.Single().Commit == 9 &&
                (await reader.DashboardAsync(rightCause)).Totals.Single().Acquired == 1,
                "Exact cause predicate rejected the matching sibling or summed another flow.");
            var exact = numeric with { ExactAsset = assets[2] };
            var browser = new LedgerBrowser(); browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
            browser.Refresh(exact, false); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Filter.ExactAsset == assets[2] && browser.State.Rows.Length == 2,
                "Browser refresh dropped exact identity.");
            browser.LoadStatistics(StatisticsPeriod.Day); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Statistics!.Rows.Single().Asset == assets[2],
                "Browser statistics request dropped exact identity.");
            var frozen = browser.State.ActivitiesPage!;
            var frozenStatistics = browser.State.Statistics!;
            var frozenQuantities = await reader.QuantityStatisticsAsync(exact, StatisticsPeriod.Day, TimeZoneInfo.Utc,
                fence: frozen.Fence, dataset: frozen.Dataset, revision: frozen.Revision);
            Add([new(assets[2], "later", false, 112, 113)], [new(domain, assets[2], "later", false, FlowKind.Acquisition, 1, Confidence.Confirmed, true, "later", Cause: FlowCause.NpcSale)]);
            await writer.FlushAsync();
            var groupedCsv = Path.Combine(folder, "grouped.csv");
            await LedgerDataManagement.ExportActivitiesCsvAsync(reader, exact, frozen, groupedCsv);
            var exported = Csv(groupedCsv);
            check(exported.Skip(1).Select(row => long.Parse(row[3])).Distinct().Order().SequenceEqual(new long[] { 1, 4 }),
                "Frozen grouped CSV selected another identity or a later matching record.");
            var rawCsv = Path.Combine(folder, "raw.csv");
            await LedgerDataManagement.ExportCsvAsync(reader, exact, rawCsv);
            var raw = Csv(rawCsv);
            check(raw.Skip(1).Select(row => long.Parse(row[1])).Distinct().Order().SequenceEqual(new long[] { 1, 4, 10 }),
                "Raw CSV ignored the exact identity record filter.");
            var statisticsCsv = Path.Combine(folder, "financial.csv");
            await LedgerDataManagement.ExportStatisticsCsvAsync(reader, exact, frozenStatistics, statisticsCsv);
            var statisticsRows = Csv(statisticsCsv);
            check(statisticsRows.Length == 2 && statisticsRows[1][9] == LedgerKeys.Asset(assets[2]) && statisticsRows[1][13] == "12",
                "Frozen financial CSV broadened identity or included a later matching amount.");
            var quantitiesCsv = Path.Combine(folder, "quantities.csv");
            await LedgerDataManagement.ExportQuantityStatisticsCsvAsync(reader, exact, frozenQuantities, quantitiesCsv);
            var quantityRows = Csv(quantitiesCsv);
            check(quantityRows.Length == 2 && quantityRows[1][9] == LedgerKeys.Asset(assets[2]) && quantityRows[1][12] == "12",
                "Frozen quantity CSV broadened identity or included a later matching amount.");
            Add([new(assets[1], "rejected HQ", false, 999, 1000)],
                [new(domain, assets[1], "rejected HQ", false, FlowKind.Acquisition, 1, Confidence.Confirmed, true, "synthetic mismatch", Cause: FlowCause.NpcSale)]);
            await writer.FlushAsync();
            var nqStatus = await reader.DashboardAsync(numeric with { ExactAsset = assets[0] });
            var hqStatus = await reader.DashboardAsync(numeric with { ExactAsset = assets[1] });
            check(nqStatus.UnverifiedUpdates == 0 && nqStatus.UnconfirmedFlows == 0 && hqStatus.UnverifiedUpdates == 1 && hqStatus.UnconfirmedFlows == 1,
                "An unapplied sibling quantity/flow polluted exact asset quality counters.");
            browser.ResetFilters(); await browser.PendingOperation;
            check(browser.State.Filter.ExactAsset is null && browser.State.Filter.ItemId is null && browser.State.Error is null,
                "Reset left a hidden exact identity restriction.");
            await browser.StopAsync();
            foreach (var bad in new[] { numeric with { ExactAsset = default(AssetKey) }, numeric with { ExactAsset = new(AssetNamespace.Item, 43) },
                new HistoryFilter(range) { ExactAsset = assets[0] }, new HistoryFilter(range, 1, new LedgerDomain("character", character.ContentId, 2000).ToString(), UnresolvedMoneyOnly: true) { ExactAsset = new(AssetNamespace.EventItem, 1) } })
            {
                var rejected = false;
                try { await reader.HistoryAsync(bad); } catch (ArgumentException) { rejected = true; }
                check(rejected, "Invalid or inconsistent exact identity filter was accepted.");
            }
            var legacy = new HistoryFilter(range, 42, domain.ToString(), Confidence.Confirmed, false, FlowCause.NpcSale, false);
            var (r, id, d, c, gaps, cause, unresolved) = legacy;
            check(r == range && id == 42 && d == domain.ToString() && c == Confidence.Confirmed && !gaps && cause == FlowCause.NpcSale && !unresolved && legacy.ExactAsset is null,
                "Exact identity changed legacy constructor/deconstruction.");
            check((numeric with { ExactAsset = assets[0] }) != (numeric with { ExactAsset = assets[1] }) &&
                (numeric with { ExactAsset = assets[0] }) with { Range = range } == numeric with { ExactAsset = assets[0] },
                "Filter equality or with-copy lost the selected identity.");
        }
        finally { await writer.DisposeAsync(); }
        var before = await File.ReadAllBytesAsync(path);
        var closed = new LedgerReader(path, character, LedgerPurpose.Offline);
        await closed.HistoryAsync(new(range, 42) { ExactAsset = assets[0] });
        await closed.ActivitiesAsync(new(range, 42) { ExactAsset = assets[0] });
        var after = await File.ReadAllBytesAsync(path);
        check(before.SequenceEqual(after), "Exact read-only queries modified the closed synthetic ledger.");
        var legacyPath = Path.Combine(folder, "without-optional-indexes.db"); File.Copy(path, legacyPath);
        using (var db = SqliteRuntime.Open(legacyPath, false))
        {
            using var command = SqliteRuntime.Command(db, "SELECT name FROM sqlite_master WHERE type='index' AND sql IS NOT NULL");
            var indexes = new List<string>(); using (var rows = command.ExecuteReader()) while (rows.Read()) indexes.Add(rows.GetString(0));
            foreach (var index in indexes) SqliteRuntime.Execute(db, "DROP INDEX \"" + index.Replace("\"", "\"\"") + "\"");
        }
        var legacyReader = new LedgerReader(legacyPath, character, LedgerPurpose.Offline);
        foreach (var asset in assets)
        {
            var filter = new HistoryFilter(range, 42) { ExactAsset = asset };
            var indexed = await closed.ActivitiesAsync(filter); var fallback = await legacyReader.ActivitiesAsync(filter);
            check(indexed.Items.Select(a => a.RootCommit).SequenceEqual(fallback.Items.Select(a => a.RootCommit)),
                "Exact grouped identity changed without optional indexes.");
        }
        await LinkedIdentityAsync(folder, check);
        Console.WriteLine("Exact identity raw/grouped pages, summaries/statistics, causes, frozen CSV, browser/reset, compatibility and read-only preservation passed.");
    }

    private static string[][] Csv(string path)
    {
        using var parser = new TextFieldParser(path); parser.TextFieldType = FieldType.Delimited; parser.SetDelimiters(",");
        var rows = new List<string[]>(); while (!parser.EndOfData) rows.Add(parser.ReadFields()!); return rows.ToArray();
    }

    private static async Task LinkedIdentityAsync(string folder, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9969); var session = new LedgerSession(Guid.NewGuid(), character);
        var path = Path.Combine(folder, "linked.db"); var domain = new LedgerDomain("character", character.ContentId, 0);
        var asset = new AssetKey(AssetNamespace.Item, 42); var sibling = new AssetKey(AssetNamespace.Item, 42, true);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        CaptureEnvelope Q(long seq, long mono, bool baseline, ImmutableArray<BalanceValue> values) => new(character,
            new(session.Id, DuckbillLedger.Core.Capture.CharacterInventoryProjector.Source, seq), at.AddMilliseconds(mono), mono,
            "current-view", "Synthetic linked identity", [new(domain, 1, baseline, true, values)], []);
        var baseline = Q(1, 0, true, [new(asset, "NQ", false, null, 10), new(sibling, "HQ", false, null, 10)]);
        var quantity = Q(2, 1000, false, [new(asset, "NQ", false, 10, 9), new(sibling, "HQ", false, 10, 11)]);
        var log = new DuckbillLedger.Core.Capture.CauseLog(new(session.Id, DuckbillLedger.Core.Capture.CauseLogContracts.LogSource, 1),
            Guid.NewGuid(), 535, DuckbillLedger.Core.Capture.CauseActor.Local, asset, 1, 0, quantity.ObservedAt.AddMilliseconds(100), 1100);
        var matcher = new DuckbillLedger.Core.Capture.CharacterCauseMatcher(1000); matcher.Begin(session); matcher.AddQuantity(quantity); matcher.AddLog(log);
        var classification = matcher.Advance(3000).Single();
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        foreach (var envelope in new[] { baseline, quantity,
            new CaptureEnvelope(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", System.Text.Json.JsonSerializer.Serialize(log), [], []), classification })
            if (writer.TryEnqueue(envelope) != AdmissionResult.Accepted) throw new InvalidOperationException("Linked identity fixture rejected.");
        await writer.FlushAsync(); var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        var filter = new HistoryFilter(new(at.AddSeconds(-1), at.AddHours(1)), 42) { ExactAsset = asset };
        var grouped = await reader.ActivitiesAsync(filter with { Cause = FlowCause.ItemUse });
        check(grouped.Items.Single() is { RootCommit: 2, EvidenceCount: 3 }, "Exact linked interpretation lost its quantity/log/cause group.");
        check((await reader.ActivitiesAsync(filter with { ExactAsset = sibling, Cause = FlowCause.ItemUse })).Items.IsEmpty &&
            (await reader.HistoryAsync(filter with { ExactAsset = sibling, Cause = FlowCause.ItemUse })).Items.IsEmpty,
            "A derived interpretation of NQ supplied an HQ automatic cause.");
        check((await reader.ActivitiesAsync(filter with { ExactAsset = sibling })).Items.Select(a => a.RootCommit).Order().SequenceEqual(new long[] { 1, 2 }),
            "Exact sibling quantity disappeared because another identity had a linked interpretation.");
    }
}
