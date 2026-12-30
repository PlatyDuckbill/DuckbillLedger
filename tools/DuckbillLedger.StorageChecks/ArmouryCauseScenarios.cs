using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class ArmouryCauseScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9549);
        var s = new LedgerSession(Guid.NewGuid(), character); var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var filter = new HistoryFilter(new(at.AddDays(-1), at.AddDays(1)));
        var gear = new AssetKey(AssetNamespace.Item, 9950, true);
        var domain = new LedgerDomain("character", character.ContentId, 3500);
        ImmutableArray<CharacterBag> Views(bool occupied) => [new(3500, occupied ? [new InventoryValue(gear, 1)] : [default])];
        var projector = new CharacterArmouryProjector(); projector.Begin(s);
        var baseline = projector.Project(Views(true), at.AddSeconds(-1), 0).Observations.Single();
        var q = projector.Project(Views(false), at, 1000).Observations.Single();
        var log = new CauseLog(new(s.Id, CauseLogContracts.LogSource, 1), Guid.NewGuid(), 4321, CauseActor.Local, gear, 1, 0, at, 1100);
        CharacterCauseMatcher Matcher(CaptureEnvelope value, CauseLog evidence)
        {
            var m = new CharacterCauseMatcher(1000); m.Begin(s);
            if (!m.AddQuantity(value) || !m.AddLog(evidence)) throw new InvalidOperationException("Armoury cause setup.");
            return m;
        }
        check(!CauseQuantityMatch.Forward(baseline) && CauseQuantityMatch.Forward(q) &&
            !CauseQuantityMatch.Forward(q with { Updates = [q.Updates[0] with { Verified = false }] }),
            "Armoury forwarding treated a baseline/unverified view as consumption.");
        var flow = Matcher(q, log).Advance(3000).Single();
        check(flow.Flows.Single() is { Cause: FlowCause.DesynthesisInput, IsOutflow: true, Kind: FlowKind.Conversion, Confidence: Confidence.Estimated } leg &&
            leg.Asset == gear && leg.Domain == domain && leg.QuantityObservation == q.Id.ToString(),
            "Physical armoury desynthesis input lost HQ/location or became confirmed expense.");
        foreach (var type in CharacterArmouryProjector.Containers)
        {
            var frame = q with { Updates = [q.Updates[0] with { Domain = domain with { Container = type } }] };
            check(Matcher(frame, log).Advance(3000).Length == 1, "Named physical armoury location was excluded: " + type);
        }
        foreach (var id in new uint[] { 535, 720, 1283 })
            check(Matcher(q, log with { LogId = id }).Advance(3000).IsEmpty, "Unapproved consumption contract classified armoury: " + id);
        var gain = q with { Updates = [new(domain, 1, false, true, [new(gear, "gear", false, 0, 1)])] };
        check(Matcher(gain, log with { LogId = 4322 }).Advance(3000).IsEmpty, "Armoury accepted a result/acquisition source.");
        var m = Matcher(q, log);
        var bodyMove = q with { Id = new(s.Id, CharacterInventoryProjector.Source, 1),
            Updates = [new(new("character", character.ContentId, 0), 1, false, true, [new(gear, "gear", false, 0, 1)])] };
        if (!m.AddQuantity(bodyMove)) throw new InvalidOperationException("Cross-source movement setup.");
        check(m.Advance(3000).IsEmpty, "Concurrent body increase plus armoury decrease was attributed to desynthesis.");
        m = Matcher(q, log);
        var youngerMove = bodyMove with { MonotonicTicks = 1500 };
        m.AddQuantity(youngerMove);
        check(m.Advance(3000).IsEmpty && m.Advance(4000).IsEmpty, "Cross-source younger movement escaped the full graph window.");
        var bodyDecrease = bodyMove with { Updates = [bodyMove.Updates[0] with { Values = [new(gear, "gear", false, 1, 0)] }] };
        m = Matcher(bodyDecrease, log); m.AddQuantity(gain);
        check(m.Advance(3000).IsEmpty, "Body decrease plus armoury increase escaped cross-source movement protection.");
        m = Matcher(bodyDecrease with { MonotonicTicks = 1500 }, log); m.AddQuantity(gain);
        check(m.Advance(3000).IsEmpty && m.Advance(4000).IsEmpty,
            "An older armoury increase expired and revived its conflicting younger body decrease.");
        var armouryMove = gain with { Id = gain.Id with { Sequence = 3 }, Updates = [gain.Updates[0] with { Domain = domain with { Container = 3200 } }] };
        m = Matcher(q with { MonotonicTicks = 1500 }, log); m.AddQuantity(armouryMove);
        check(m.Advance(3000).IsEmpty && m.Advance(4000).IsEmpty,
            "Moving the same gear between two armoury domains was classified after its older increase expired.");
        foreach (var type in new[] { 1000, 3204, 10000, 40000 })
            check(Matcher(q with { Updates = [q.Updates[0] with { Domain = domain with { Container = type } }] }, log).Advance(3000).IsEmpty,
                "Armoury cause admitted equipped/removed/retainer/logical storage: " + type);
        check(!CauseLogContracts.IsValid(log with { Actor = CauseActor.Unknown }) &&
            !CauseLogContracts.AllowsQuantity(gear, domain, character, CharacterInventoryProjector.Source, FlowCause.DesynthesisInput),
            "Armoury desynthesis lost actor/source isolation.");
        await using var writer = await LedgerWorkspace.OpenAsync(Path.Combine(root, "armoury-causes", "ledger.db"), s, LedgerPurpose.Offline);
        var reader = new LedgerReader(writer.DatabasePath, character, LedgerPurpose.Offline);
        var raw = new CaptureEnvelope(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
        foreach (var e in new[] { baseline, q, raw, flow })
            if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Armoury persistence setup.");
        await writer.FlushAsync();
        var history = await reader.HistoryAsync(filter);
        check((await reader.DetailAsync(history.Items.Single(row => row.Id == flow.Id).Commit)).FlowVerified.Single(), "Armoury applied source could not verify its stored original.");
        var page = await reader.ActivitiesAsync(filter);
        check(page.Items.Single(row => row.Cause == FlowCause.DesynthesisInput).EvidenceCount == 3,
            "Armoury log/derived evidence failed grouped-history linkage.");
        var stats = await reader.StatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(stats.Rows.Single(row => row.Cause == FlowCause.DesynthesisInput).Estimated.ConversionOut == 1 &&
            (await reader.DashboardAsync(filter)).Totals.IsEmpty, "Armoury desynthesis was duplicated/promoted in statistics.");
        // Key-item forwarding/grouping uses its own existing source, never the Item namespace.
        var key = new AssetKey(AssetNamespace.EventItem, 2000321); var keyDomain = new LedgerDomain("character", character.ContentId, 2004);
        var keyBase = baseline with { Id = new(s.Id, CharacterKeyItemsProjector.Source, 1), Updates = [new(keyDomain, 1, true, true, [new(key, "event", false, null, 1)])] };
        var keyQ = keyBase with { Id = keyBase.Id with { Sequence = 2 }, ObservedAt = at, MonotonicTicks = 1000, Updates = [new(keyDomain, 1, false, true, [new(key, "event", false, 1, 0)])] };
        var keyLog = log with { Id = log.Id with { Sequence = 2 }, Receipt = Guid.NewGuid(), LogId = 7972, Actor = CauseActor.Unknown, Asset = key };
        var keyFlow = Matcher(keyQ, keyLog).Advance(3000).Single() with { Id = flow.Id with { Sequence = 2 } };
        foreach (var e in new[] { keyBase, keyQ, raw with { Id = keyLog.Id, Evidence = JsonSerializer.Serialize(keyLog) }, keyFlow })
            if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Key grouping setup.");
        await writer.FlushAsync();
        check((await reader.ActivitiesAsync(filter)).Items.Single(row => row.Cause == FlowCause.ItemHandedOver).EvidenceCount == 3 &&
            !CauseQuantityMatch.Forward(keyBase), "Key-item structured handover failed independent grouped evidence or baseline guard.");
        Console.WriteLine("Armoury input-only desynthesis, all named domains, body movement/namespace guards, persisted source proof and armoury/key grouping passed.");
    }
}
