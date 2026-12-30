using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class ExpandedCauseScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9892);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var filter = new HistoryFilter(new(at.AddDays(-1), at.AddDays(1)));
        var path = Path.Combine(root, "expanded-causes", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        uint[] ids = [720, 1156, 1157, 1158, 1159, 1200, 3553, 4321, 5921];
        var index = 0;
        foreach (var id in ids)
        {
            index++;
            var cause = CauseLogContracts.Cause(id);
            var quantity = CauseLogContracts.HasQuantityParameter(id) ? 3 : 1;
            var asset = new AssetKey(AssetNamespace.Item, (uint)(4200 + index), isCollectable: id == 3553, collectability: id == 3553 ? 600u : null);
            var domain = new LedgerDomain("character", character.ContentId, 0);
            var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, index), Guid.NewGuid(), id,
                id is 720 or 1158 or 1159 or 5921 ? CauseActor.Unknown : CauseActor.Local, asset, quantity, 0, at, 1100);
            check(CauseLogContracts.IsValid(log) && !CauseLogContracts.IsValid(log with { Actor = CauseActor.Other }) &&
                !CauseLogContracts.IsValid(log with { Gil = 1 }), "Expanded cause actor/gil guards: " + id);
            if (log.Actor == CauseActor.Local)
                check(!CauseLogContracts.IsValid(log with { Actor = CauseActor.Unknown }), "Actor-bearing cause accepted unknown actor: " + id);
            var before = new CaptureEnvelope(character, new(session.Id, CharacterInventoryProjector.Source, index * 10), at.AddSeconds(-1), 0, "offline", "synthetic",
                [new(domain, index, true, true, [new(asset, "item", false, null, 100)])], []);
            var direction = CauseLogContracts.Direction(cause);
            var q = before with { Id = before.Id with { Sequence = index * 10 + 1 }, ObservedAt = at, MonotonicTicks = 1000,
                Updates = [new(domain, index, false, true, [new(asset, "item", false, 100, 100 + direction * quantity)])] };
            var matcher = new CharacterCauseMatcher(1000); matcher.Begin(session);
            check(matcher.AddLog(log) && matcher.AddQuantity(q) && matcher.Advance(2999).IsEmpty, "Expanded cause settled too early: " + id);
            var result = matcher.Advance(3000).Single() with { Id = new(session.Id, CauseLogContracts.FlowSource, index) };
            var leg = result.Flows.Single();
            check(leg.Cause == cause && leg.Confidence == Confidence.Estimated && leg.IsOutflow == (direction < 0) &&
                leg.Kind == (id == 720 ? FlowKind.Expenditure : FlowKind.Conversion) && leg.Quantity == quantity,
                "Expanded cause became income or reversed a conversion: " + id);
            matcher.Begin(session); matcher.AddLog(log); matcher.AddQuantity(q with { Updates = [new(domain, index, false, true, [new(asset, "item", false, 100, 100 - direction * quantity)])] });
            check(matcher.Advance(3000).IsEmpty, "Expanded cause matched opposite direction: " + id);
            if (id == 3553)
            {
                check(!CauseLogContracts.IsValid(log with { Asset = new(AssetNamespace.Item, asset.Id) }) &&
                    !CauseLogContracts.IsValid(log with { Asset = new(AssetNamespace.Item, asset.Id, isCollectable: true) }), "Reduction lost collectability identity.");
                matcher.Begin(session); matcher.AddLog(log with { Asset = new(AssetNamespace.Item, asset.Id, isCollectable: true, collectability: 601) }); matcher.AddQuantity(q);
                check(matcher.Advance(3000).IsEmpty, "Reduction crossed collectability ratings.");
            }
            var raw = new CaptureEnvelope(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
            foreach (var observation in new[] { before, q, raw, result })
                if (writer.TryEnqueue(observation) != AdmissionResult.Accepted) throw new InvalidOperationException("Expanded cause preparation rejected.");
            await writer.FlushAsync();
            var history = await reader.HistoryAsync(filter);
            var detail = await reader.DetailAsync(history.Items.Single(row => row.Id == result.Id).Commit);
            check(detail.FlowVerified.Single() && detail.Original!.Flows.Single().Kind == leg.Kind, "Expanded cause persisted proof failed: " + id);
            var forged = result with { Id = result.Id with { Sequence = index + 100 }, Flows = [leg with { Confidence = Confidence.Confirmed }] };
            if (writer.TryEnqueue(forged) != AdmissionResult.Accepted) throw new InvalidOperationException("Forged fixture rejected before proof stage.");
            await writer.FlushAsync(); history = await reader.HistoryAsync(filter);
            check(!(await reader.DetailAsync(history.Items.Single(row => row.Id == forged.Id).Commit)).FlowVerified.Single(), "Expanded cause promoted to confirmed: " + id);
        }
        var stats = await reader.StatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(stats.Rows.Where(row => row.Cause == FlowCause.CraftResult).Sum(row => row.Estimated.ConversionIn) == 8 &&
            stats.Rows.Where(row => row.Cause == FlowCause.MateriaExtraction).Sum(row => row.Estimated.ConversionIn) == 2 &&
            stats.Rows.Where(row => row.Cause == FlowCause.ReductionInput || row.Cause == FlowCause.DesynthesisInput).Sum(row => row.Estimated.ConversionOut) == 2 &&
            stats.Rows.Where(row => row.Cause == FlowCause.ItemDiscard).Sum(row => row.Estimated.Expended) == 3,
            "Expanded cause statistics changed transaction units/directions.");
        check((await reader.DashboardAsync(filter)).Totals.All(total => total.Acquired == 0 && total.Expended == 0 && total.ConversionIn == 0 && total.ConversionOut == 0),
            "Estimated transformations/discard entered confirmed totals.");
        Console.WriteLine("Expanded cause contracts, conversion directions, collectability, proof and statistics checks passed.");
    }
}
