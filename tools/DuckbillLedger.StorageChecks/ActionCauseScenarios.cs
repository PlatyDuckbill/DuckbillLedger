using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class ActionCauseScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9897);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly HistoryFilter Filter = new(new(At.AddDays(-1), At.AddDays(1)));
    private static CharacterCauseMatcher Matcher(LedgerSession s) { var m = new CharacterCauseMatcher(1000); m.Begin(s); return m; }
    private static CaptureEnvelope Raw(LedgerSession s, CauseLog log) => new(Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
    private static CaptureEnvelope Match(LedgerSession s, CaptureEnvelope q, CauseLog log)
    { var m = Matcher(s); if (!m.AddQuantity(q) || !m.AddLog(log)) throw new InvalidOperationException("Action matcher setup."); return m.Advance(3000).Single(); }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        check(CauseLogContracts.TryQuantity(1201, 0, out var one) && one == 1 && CauseLogContracts.TryQuantity(1201, 2, out var total) && total == 3 &&
            !CauseLogContracts.TryQuantity(1201, int.MaxValue, out _) && !CauseLogContracts.TryQuantity(1201, -1, out _) &&
            !CauseLogContracts.TryQuantity(1202, 0, out _) && CauseLogContracts.TryQuantity(1202, 2, out var loss) && loss == 2,
            "Meld success/loss normalization dropped the one successful unit or overflowed.");
        check(CauseLogContracts.Binding(1201) == new CauseLogBinding(Item: 1, Quantity: 2, QuantityOffset: 1) &&
            CauseLogContracts.Binding(1202) == new CauseLogBinding(Item: 1, Quantity: 2) &&
            CauseLogContracts.Binding(10508) == new CauseLogBinding(Item: 2) && !CauseLogContracts.HasQuantityParameter(10508) &&
            CauseLogContracts.Binding(7972).EventItem && CauseLogContracts.Binding(10921).WalletOnly,
            "Action selectors confuse materia with target gear, dye channel with quantity, or EventItem with Item.");
        var s = new LedgerSession(Guid.NewGuid(), Character); var path = Path.Combine(root, "action-causes", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, s, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var index = 0;
        foreach (var (id, qty) in new (uint, int)[] { (1201, 3), (1202, 2), (1283, 1), (4334, 4), (7972, 1), (10508, 1), (10920, 4), (10921, 17) })
        {
            index++; var keyItem = id == 7972; var wallet = id == 10921;
            var asset = keyItem ? new AssetKey(AssetNamespace.EventItem, 2000321) : new AssetKey(AssetNamespace.Item, wallet ? 1u : (uint)(9800 + index));
            var source = keyItem ? CharacterKeyItemsProjector.Source : CharacterInventoryProjector.Source;
            var domain = new LedgerDomain("character", Character.ContentId, keyItem ? 2004 : wallet ? 2000 : 0);
            var actor = id is 1201 or 1202 or 1283 ? CauseActor.Local : CauseActor.Unknown;
            var log = new CauseLog(new(s.Id, CauseLogContracts.LogSource, index), Guid.NewGuid(), id, actor, asset, qty, 0, At, 1100,
                MeldLosses: id == 1201 ? qty - 1 : id == 1202 ? qty : null);
            check(CauseLogContracts.IsValid(log) && !CauseLogContracts.IsValid(log with { Actor = CauseActor.Other }) &&
                !CauseLogContracts.IsValid(log with { Gil = 1 }), "Action actor/gil guards failed: " + id);
            if (actor == CauseActor.Local) check(!CauseLogContracts.IsValid(log with { Actor = CauseActor.Unknown }), "Actor-specific action accepted unknown source: " + id);
            if (id is 1201 or 1202)
                check(!CauseLogContracts.IsValid(log with { MeldLosses = null }) && !CauseLogContracts.IsValid(log with { MeldLosses = qty + 1 }) &&
                    JsonSerializer.Deserialize<CauseLog>(JsonSerializer.Serialize(log))!.MeldLosses == log.MeldLosses,
                    "Meld log lost its original reported failure count: " + id);
            var baseline = new CaptureEnvelope(Character, new(s.Id, source, index * 10), At.AddSeconds(-1), 0, source, "offline action baseline",
                [new(domain, index, true, true, [new(asset, "action item", wallet, null, 100)])], []);
            var q = baseline with { Id = baseline.Id with { Sequence = index * 10 + 1 }, ObservedAt = At, MonotonicTicks = 1000,
                Updates = [new(domain, index, false, true, [new(asset, "action item", wallet, 100, 100 - qty)])] };
            var result = Match(s, q, log) with { Id = new(s.Id, CauseLogContracts.FlowSource, index) };
            var leg = result.Flows.Single(); var conversion = id is 1201 or 10508;
            check(leg.Cause == CauseLogContracts.Cause(id) && leg.Kind == (conversion ? FlowKind.Conversion : FlowKind.Expenditure) &&
                leg.Quantity == qty && leg.IsOutflow && leg.Confidence == Confidence.Estimated && leg.Asset == asset,
                "Action quantity/kind/namespace became confirmed or inverted: " + id);
            var m = Matcher(s); m.AddLog(log); m.AddQuantity(q with { Updates = [new(domain, index, false, true, [new(asset, "action item", wallet, 100, 100 + qty)])] });
            check(m.Advance(3000).IsEmpty, "Positive movement was attributed to a consuming action: " + id);
            if (keyItem)
            {
                var wrong = q with { Id = q.Id with { Source = CharacterInventoryProjector.Source } };
                m = Matcher(s); m.AddLog(log); m.AddQuantity(wrong);
                check(m.Advance(3000).IsEmpty && !CauseLogContracts.IsValid(log with { Asset = new(AssetNamespace.Item, asset.Id) }) &&
                    !CauseLogContracts.AllowsQuantity(asset, new("character", Character.ContentId, 0), Character, CharacterKeyItemsProjector.Source),
                    "EventItem handover crossed same-number Item/source/location namespaces.");
            }
            foreach (var e in new[] { baseline, q, Raw(s, log) })
                if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Action persistence setup.");
            // Check proof rejection before the valid receipt exists.
            var invalid = result with { Id = result.Id with { Sequence = index + 100 }, Flows = [leg with { Quantity = qty + 1 }] };
            var promoted = result with { Id = result.Id with { Sequence = index + 200 }, Flows = [leg with { Confidence = Confidence.Confirmed }] };
            foreach (var e in new[] { invalid, promoted })
                if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Action invalid setup.");
            await writer.FlushAsync(); var history = await reader.HistoryAsync(Filter);
            check(!(await reader.DetailAsync(history.Items.Single(row => row.Id == invalid.Id).Commit)).FlowVerified.Single() &&
                !(await reader.DetailAsync(history.Items.Single(row => row.Id == promoted.Id).Commit)).FlowVerified.Single(),
                "Action amount/confirmed promotion was accepted before its valid receipt: " + id);
            if (writer.TryEnqueue(result) != AdmissionResult.Accepted) throw new InvalidOperationException("Action valid setup.");
            await writer.FlushAsync(); history = await reader.HistoryAsync(Filter);
            check((await reader.DetailAsync(history.Items.Single(row => row.Id == result.Id).Commit)).FlowVerified.Single(), "Action exact source proof failed: " + id);
        }
        var stats = await reader.StatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(stats.Rows.Where(row => row.Cause == FlowCause.MateriaMeld || row.Cause == FlowCause.DyeUse).Sum(row => row.Estimated.ConversionOut) == 4 &&
            stats.Rows.Where(row => row.Cause == FlowCause.MateriaLoss || row.Cause == FlowCause.ItemHandedOver).Sum(row => row.Estimated.Expended) == 29 &&
            stats.Rows.Single(row => row.Asset.Namespace == AssetNamespace.EventItem).Estimated.Expended == 1 &&
            stats.Rows.Single(row => row.Cause == FlowCause.ItemHandedOver && row.Asset.Id == 1).Estimated.Expended == 17,
            "Action statistics lost loss/success units, EventItem or gil separation.");
        check((await reader.DashboardAsync(Filter)).Totals.IsEmpty, "Action estimated consumption entered confirmed totals.");
        var plain = new CauseLog(new(s.Id, CauseLogContracts.LogSource, 999), Guid.NewGuid(), 535, CauseActor.Local, new(AssetNamespace.Item, 42), 1, 0, At, 1);
        check(!JsonSerializer.Serialize(plain).Contains("MeldLosses") && JsonSerializer.Deserialize<CauseLog>(JsonSerializer.Serialize(plain)) == plain,
            "New action metadata changed old raw cause payloads.");
        await WrongEventParentAsync(Path.Combine(root, "action-wrong-event-parent"), check);
        Console.WriteLine("Eight handover/meld/loss/dye contracts, quantity offset/original losses, Item/EventItem/gil source isolation, rejected promotions and saved statistics passed.");
    }

    private static async Task WrongEventParentAsync(string folder, Action<bool, string> check)
    {
        var s = new LedgerSession(Guid.NewGuid(), Character); var asset = new AssetKey(AssetNamespace.EventItem, 2000321);
        var domain = new LedgerDomain("character", Character.ContentId, 0); // Deliberately applied under the wrong location.
        var baseline = new CaptureEnvelope(Character, new(s.Id, CharacterKeyItemsProjector.Source, 1), At, 0, "offline", "wrong source fixture",
            [new(domain, 1, true, true, [new(asset, "event", false, null, 2)])], []);
        var q = baseline with { Id = baseline.Id with { Sequence = 2 }, MonotonicTicks = 1000,
            Updates = [new(domain, 1, false, true, [new(asset, "event", false, 2, 1)])] };
        var log = new CauseLog(new(s.Id, CauseLogContracts.LogSource, 1), Guid.NewGuid(), 7972, CauseActor.Unknown, asset, 1, 0, At, 1100);
        var forged = new CaptureEnvelope(Character, new(s.Id, CauseLogContracts.FlowSource, 1), At, 1000, "quantity-log-match/v1", "wrong event location",
            [], [new(domain, asset, "event", false, FlowKind.Expenditure, 1, Confidence.Estimated, true, "forged", true, log.Receipt, 0,
                FlowCause.ItemHandedOver, q.Id.ToString(), log.Id.ToString())]);
        await using var writer = await LedgerWorkspace.OpenAsync(Path.Combine(folder, "ledger.db"), s, LedgerPurpose.Offline);
        foreach (var e in new[] { baseline, q, Raw(s, log), forged })
            if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Wrong EventItem fixture admission.");
        await writer.FlushAsync(); var reader = new LedgerReader(writer.DatabasePath, Character, LedgerPurpose.Offline);
        var history = await reader.HistoryAsync(Filter);
        check((await reader.DetailAsync(history.Items.Single(row => row.Id == q.Id).Commit)).Decisions.Single().EndsWith(": applied", StringComparison.Ordinal) &&
            !(await reader.DetailAsync(history.Items.Single(row => row.Id == forged.Id).Commit)).FlowVerified.Single(),
            "Wrong EventItem location was only rejected incidentally or accepted as a valid quantity proof.");
    }
}
