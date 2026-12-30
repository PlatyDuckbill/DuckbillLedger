using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class TransformationResultScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9898);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var filter = new HistoryFilter(new(at.AddDays(-1), at.AddDays(1)));
        var path = Path.Combine(root, "transformation-results", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        var index = 0;
        foreach (var (id, quantity, item, hq) in new (uint, int, uint, bool)[]
            { (3554, 1, 9701, false), (3555, 12, 4, false), (4322, 1, 9702, true), (4323, 3, 9703, false) })
        {
            index++;
            var expectedCause = id < 4000 ? "ReductionResult" : "DesynthesisResult";
            check(CauseLogContracts.Cause(id).ToString() == expectedCause,
                "Result notification has no independent conversion-result contract: " + id);
            var binding = CauseLogContracts.Binding(id);
            check(binding.Item == 0 && binding.Quantity == (id is 3555 or 4323 ? 1 : null) && binding.Gil is null &&
                binding.CounterItem is null && !binding.WalletOnly && !binding.EventItem,
                "Result notification confused item/count with input, wallet or actor: " + id);
            var asset = new AssetKey(AssetNamespace.Item, item, hq);
            var domain = new LedgerDomain("character", character.ContentId, item == 4 ? 2001 : 0);
            var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, index), Guid.NewGuid(), id,
                CauseActor.Unknown, asset, quantity, 0, at, 1100);
            check(CauseLogContracts.IsValid(log) && !CauseLogContracts.IsValid(log with { Actor = CauseActor.Other }) &&
                !CauseLogContracts.IsValid(log with { Gil = 1 }) && !CauseLogContracts.IsValid(log with { Quantity = 0 }) &&
                !CauseLogContracts.IsValid(log with { Asset = new(AssetNamespace.Item, 1) }) &&
                !CauseLogContracts.IsValid(log with { Asset = new(AssetNamespace.EventItem, 2000001) }) &&
                !CauseLogContracts.IsValid(log with { Asset = new(AssetNamespace.Item, item, isCollectable: true, collectability: 600) }),
                "Result notification accepted foreign actor, invented gil/quantity/namespace or collectability: " + id);
            if (id is 3554 or 4322)
                check(!CauseLogContracts.IsValid(log with { Quantity = 2 }), "Scalar result accepted multiple units: " + id);
            var baseline = new CaptureEnvelope(character, new(session.Id, CharacterInventoryProjector.Source, index * 10),
                at.AddSeconds(-1), 0, "offline", "result-only baseline",
                [new(domain, index, true, true, [new(asset, "result item", item == 4, null, 100)])], []);
            var q = baseline with { Id = baseline.Id with { Sequence = index * 10 + 1 }, ObservedAt = at, MonotonicTicks = 1000,
                Updates = [new(domain, index, false, true, [new(asset, "result item", item == 4, 100, 100 + quantity)])] };
            CharacterCauseMatcher Matcher(CaptureEnvelope value, params CauseLog[] evidence)
            {
                var m = new CharacterCauseMatcher(1000); m.Begin(session);
                if (!m.AddQuantity(value)) throw new InvalidOperationException("Result quantity setup.");
                foreach (var e in evidence) if (!m.AddLog(e)) throw new InvalidOperationException("Result log setup.");
                return m;
            }
            var matcher = Matcher(q, log);
            check(matcher.Advance(2999).IsEmpty, "Result notification settled before full window: " + id);
            var result = matcher.Advance(3000).Single() with { Id = new(session.Id, CauseLogContracts.FlowSource, index) };
            var leg = result.Flows.Single();
            check(leg.Kind == FlowKind.Conversion && leg.Confidence == Confidence.Estimated && !leg.IsOutflow &&
                leg.Cause.ToString() == expectedCause && leg.Quantity == quantity && leg.Asset == asset &&
                leg.QuantityObservation == q.Id.ToString() && leg.CauseObservation == log.Id.ToString(),
                "Result-only evidence became external income, full recipe or another quality: " + id);
            check(Matcher(q with { Updates = [new(domain, index, false, true, [new(asset, "result item", item == 4, 100, 100 - quantity)])] }, log)
                .Advance(3000).IsEmpty, "Result matched an input decrease: " + id);
            check(item == 4 ? !CauseLogContracts.IsValid(log with { Asset = new(AssetNamespace.Item, item, true) }) :
                Matcher(q, log with { Asset = new(AssetNamespace.Item, item, !hq) }).Advance(3000).IsEmpty,
                "Result notification crossed HQ/NQ: " + id);
            check(Matcher(q, log with { MonotonicTicks = 2001 }).Advance(3000).IsEmpty,
                "Result notification matched outside time window: " + id);
            matcher = Matcher(q, log, log with { Id = log.Id with { Sequence = index + 100 }, Receipt = Guid.NewGuid() });
            check(matcher.Advance(3000).IsEmpty && matcher.Status.Ambiguous == 1,
                "Repeated result notifications were collapsed by matching numbers: " + id);
            matcher = Matcher(q, log); matcher.Invalidate();
            check(matcher.Advance(3000).IsEmpty, "Invalidated result evidence survived gap: " + id);
            var raw = new CaptureEnvelope(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
            foreach (var e in new[] { baseline, q, raw })
                if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Result persistence setup.");
            foreach (var forged in new[]
            {
                result with { Id = result.Id with { Sequence = index + 100 }, Flows = [leg with { Confidence = Confidence.Confirmed }] },
                result with { Id = result.Id with { Sequence = index + 200 }, Flows = [leg with { Kind = FlowKind.Acquisition }] },
                result with { Id = result.Id with { Sequence = index + 300 }, Flows = [leg with { Quantity = quantity + 1 }] },
                result with { Id = result.Id with { Sequence = index + 400 }, Flows = [leg with { Cause = FlowCause.Crafting }] },
            })
            {
                if (writer.TryEnqueue(forged) != AdmissionResult.Accepted) throw new InvalidOperationException("Forged result setup.");
                await writer.FlushAsync();
                var history = await reader.HistoryAsync(filter);
                check(!(await reader.DetailAsync(history.Items.Single(row => row.Id == forged.Id).Commit)).FlowVerified.Single(),
                    "Stored result proof accepted promoted income/full transaction or incorrect units: " + id);
            }
            if (writer.TryEnqueue(result) != AdmissionResult.Accepted) throw new InvalidOperationException("Valid result setup.");
            await writer.FlushAsync();
            var saved = await reader.HistoryAsync(filter);
            check((await reader.DetailAsync(saved.Items.Single(row => row.Id == result.Id).Commit)).FlowVerified.Single(),
                "Applied result quantity/raw log could not verify at writer: " + id);
        }
        var statistics = await reader.StatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(statistics.Rows.Where(row => row.Cause.ToString() == "ReductionResult").Sum(row => row.Estimated.ConversionIn) == 13 &&
            statistics.Rows.Where(row => row.Cause.ToString() == "DesynthesisResult").Sum(row => row.Estimated.ConversionIn) == 4 &&
            statistics.Rows.All(row => row.Estimated.Acquired == 0 && row.Confirmed.Acquired == 0),
            "Result statistics merged conversion units into acquisition.");
        check((await reader.DashboardAsync(filter)).Totals.IsEmpty, "Estimated result notifications entered confirmed totals.");
        var csv = Path.Combine(root, "transformation-results.csv");
        check(await LedgerDataManagement.ExportCsvAsync(reader, filter, csv) > 0 &&
            File.ReadAllText(csv).Contains("ReductionResult", StringComparison.Ordinal) &&
            File.ReadAllText(csv).Contains("DesynthesisResult", StringComparison.Ordinal), "Result-only causes are absent from CSV.");
        // Distinct reward notifications remain independent, including their receipts/log parents.
        var domain0 = new LedgerDomain("character", character.ContentId, 0);
        var a = new AssetKey(AssetNamespace.Item, 9801); var b = new AssetKey(AssetNamespace.Item, 9802);
        var combined = new CaptureEnvelope(character, new(session.Id, CharacterInventoryProjector.Source, 1000), at, 1000, "offline", "two rewards",
            [new(domain0, 1, false, true, [new(a, "a", false, 0, 1), new(b, "b", false, 0, 1)])], []);
        var first = new CauseLog(new(session.Id, CauseLogContracts.LogSource, 1000), Guid.NewGuid(), 4322, CauseActor.Unknown, a, 1, 0, at, 1100);
        var second = first with { Id = first.Id with { Sequence = 1001 }, Receipt = Guid.NewGuid(), Asset = b };
        var multi = new CharacterCauseMatcher(1000); multi.Begin(session); multi.AddQuantity(combined); multi.AddLog(first); multi.AddLog(second);
        var separate = multi.Advance(3000);
        check(separate.Length == 2 && separate.Select(e => e.Flows.Single().ReceiptId).Distinct().Count() == 2 &&
            separate.All(e => e.Evidence.Contains("complete reward receipt unknown", StringComparison.Ordinal)),
            "Distinct rewards were lost or inferred to form one complete server transaction.");
        multi.Begin(new(Guid.NewGuid(), character));
        check(!multi.AddLog(first) && !multi.AddQuantity(combined), "Result evidence crossed a session.");
        Console.WriteLine("Four result-only contracts, HQ/crystal quantities, ambiguity/gap/session guards, writer proof, statistics and CSV passed.");
    }
}
