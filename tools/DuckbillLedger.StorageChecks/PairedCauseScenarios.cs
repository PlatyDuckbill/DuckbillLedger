using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class PairedCauseScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9894); var s = new LedgerSession(Guid.NewGuid(), character);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1); var filter = new HistoryFilter(new(at.AddDays(-1), at.AddDays(1)));
        var path = Path.Combine(root, "paired-causes", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, s, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        var index = 0;
        foreach (var id in new uint[] { 27, 28, 1215, 1946, 4298, 11580 })
        {
            index++; var binding = CauseLogContracts.Binding(id); var exchange = CauseLogContracts.Cause(id) == FlowCause.ItemExchange;
            var asset = id is 28 or 11580 ? new AssetKey(AssetNamespace.Item, 1) : new AssetKey(AssetNamespace.Item, (uint)(4500 + index), id == 27);
            AssetKey? other = !exchange ? null : id == 1946 ? new(AssetNamespace.Item, 2) : id == 4298 ? new(asset.Namespace, asset.Id, true) : new(AssetNamespace.Item, (uint)(5500 + index));
            var qty = id == 28 ? 17 : binding.Quantity is null ? 1 : 3;
            var otherQty = !exchange ? 0 : binding.CounterQuantity is null ? 1 : 5;
            var log = new CauseLog(new(s.Id, CauseLogContracts.LogSource, index), Guid.NewGuid(), id, CauseActor.Unknown, asset, qty, 0, at, 1100, other, otherQty);
            check(CauseLogContracts.IsValid(log) && !CauseLogContracts.IsValid(log with { Actor = CauseActor.Other }), "Mail/exchange contract actor invalid: " + id);
            LedgerDomain Domain(AssetKey key, int bag) => new("character", character.ContentId, key.Id == 1 ? 2000 : key.Id is >= 2 and <= 19 ? 2001 : bag);
            var direction = exchange ? -1 : 1;
            var updates = ImmutableArray.CreateBuilder<DomainUpdate>();
            updates.Add(new(Domain(asset, 0), index, false, true, [new(asset, "primary", CauseLogContracts.IsCurrency(asset), 100, 100 + direction * qty)]));
            if (other is { } counter) updates.Add(new(Domain(counter, 1), index, false, true, [new(counter, "counter", CauseLogContracts.IsCurrency(counter), 100, 100 + otherQty)]));
            var q = new CaptureEnvelope(character, new(s.Id, CharacterInventoryProjector.Source, index * 10 + 1), at, 1000, "offline", "synthetic", updates.ToImmutable(), []);
            var baseline = q with { Id = q.Id with { Sequence = index * 10 }, MonotonicTicks = 0, ObservedAt = at.AddSeconds(-1),
                Updates = q.Updates.Select(u => u with { IsBaseline = true, Values = u.Values.Select(v => v with { Before = null, After = 100 }).ToImmutableArray() }).ToImmutableArray() };
            CharacterCauseMatcher Matcher() { var m = new CharacterCauseMatcher(1000); m.Begin(s); return m; }
            var matcher = Matcher(); matcher.AddLog(log); matcher.AddQuantity(q);
            var result = matcher.Advance(3000).Single() with { Id = new(s.Id, CauseLogContracts.FlowSource, index) };
            check(result.Flows.Length == (exchange ? 2 : 1) && result.Flows.All(f => f.Confidence == Confidence.Estimated &&
                f.Kind == (exchange ? FlowKind.Conversion : FlowKind.Acquisition)) && result.Flows.Single(f => f.Asset == asset).IsOutflow == exchange,
                "Mail/exchange inverted directions or became confirmed income: " + id);
            if (exchange)
            {
                matcher = Matcher(); matcher.AddLog(log); matcher.AddQuantity(q with { Updates = [q.Updates[0]] });
                check(matcher.Advance(3000).IsEmpty, "One-sided exchange accepted: " + id);
                matcher = Matcher(); matcher.AddLog(log with { CounterAsset = new(AssetNamespace.Item, 99999) }); matcher.AddQuantity(q);
                check(matcher.Advance(3000).IsEmpty && !CauseLogContracts.IsValid(log with { CounterAsset = asset }) &&
                    !CauseLogContracts.IsValid(log with { CounterQuantity = 0 }), "Exchange crossed assets or accepted zero/same counterpart: " + id);
            }
            else check(!CauseLogContracts.IsValid(log with { CounterAsset = new(AssetNamespace.Item, 99999), CounterQuantity = 1 }), "Mail accepted an invented counterpart.");
            var raw = new CaptureEnvelope(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
            foreach (var observation in new[] { baseline, q, raw })
                if (writer.TryEnqueue(observation) != AdmissionResult.Accepted) throw new InvalidOperationException("Paired cause preparation rejected.");
            // Reject before writing the valid receipt, so a duplicate-receipt guard cannot hide a proof failure.
            var bad = result with { Id = result.Id with { Sequence = index + 100 }, Flows = exchange ? [result.Flows.Single(f => f.Asset == asset)] : [result.Flows[0] with { Kind = FlowKind.Conversion }] };
            if (writer.TryEnqueue(bad) != AdmissionResult.Accepted) throw new InvalidOperationException("Paired invalid fixture admission.");
            await writer.FlushAsync();
            var rows = await reader.HistoryAsync(filter);
            check((await reader.DetailAsync(rows.Items.Single(row => row.Id == bad.Id).Commit)).FlowVerified.All(v => !v), "Incomplete/wrong-kind cause proof accepted before valid receipt: " + id);
            if (writer.TryEnqueue(result) != AdmissionResult.Accepted) throw new InvalidOperationException("Paired valid fixture admission.");
            await writer.FlushAsync(); rows = await reader.HistoryAsync(filter);
            check((await reader.DetailAsync(rows.Items.Single(row => row.Id == result.Id).Commit)).FlowVerified.All(v => v), "Valid complete mail/exchange receipt failed: " + id);
        }
        var stats = await reader.StatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(stats.Rows.Where(row => row.Cause == FlowCause.MailReceived).Sum(row => row.Estimated.Acquired) == 20 &&
            stats.Rows.Where(row => row.Cause == FlowCause.ItemExchange).Sum(row => row.Estimated.ConversionOut) == 10 &&
            stats.Rows.Where(row => row.Cause == FlowCause.ItemExchange).Sum(row => row.Estimated.ConversionIn) == 12,
            "Mail/exchange statistics lost primary or counterpart units.");
        check((await reader.DashboardAsync(filter)).Totals.IsEmpty, "Estimated mail or exchange entered confirmed totals.");
        var legacy = new CauseLog(new(s.Id, CauseLogContracts.LogSource, 1000), Guid.NewGuid(), 535, CauseActor.Local, new(AssetNamespace.Item, 42), 1, 0, at, 1);
        var json = JsonSerializer.Serialize(legacy);
        check(!json.Contains("CounterAsset") && !json.Contains("CounterQuantity") && JsonSerializer.Deserialize<CauseLog>(json) == legacy, "Optional paired evidence changed old cause JSON.");
        check(CauseLogContracts.Binding(1215) == new CauseLogBinding(CounterItem: 1, CounterQuantity: 2) &&
            CauseLogContracts.Binding(1946) == new CauseLogBinding(Quantity: 1, CounterItem: 2, CounterQuantity: 3) &&
            CauseLogContracts.Binding(4298) == new CauseLogBinding(Item: 1, Quantity: 2, CounterItem: 0) &&
            CauseLogContracts.Binding(11580) == new CauseLogBinding(Quantity: 1, CounterItem: 2) && CauseLogContracts.Binding(28).WalletOnly,
            "Structured log selectors differ from reviewed KR local-parameter contracts.");
        Console.WriteLine("Mail item/gil and four paired exchange contracts, full-counterpart proof, HQ/crystals/wallet, legacy JSON and statistics passed.");
    }
}
