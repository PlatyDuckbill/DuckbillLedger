using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Runs the projections once with made-up values, so that the code is ready before the first real read. Nothing of it is kept, shown or saved.</summary>
public static class CaptureRehearsal
{
    /// <returns>The number of made-up observations. It only tells that the rehearsal reached its end.</returns>
    public static int Run()
    {
        var logs = 0L; var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 1));
        var body = new CharacterInventoryProjector(10); var armoury = new CharacterArmouryProjector(); var wallets = new CharacterCurrencyProjector();
        var key = new CharacterKeyItemsProjector(); var gear = new CharacterEquipmentProjector();
        var bags = new ItemMoveTracker(OwnStore.Saddlebag, 1000); var retry = new EquipmentReadRetry();
        var followers = new Followers(() => new(session.Id, CauseLogContracts.LogSource, ++logs));
        body.Begin(session); armoury.Begin(session); wallets.Begin(session, []); key.Begin(session); gear.Begin(session);
        var seen = 0; var at = DateTimeOffset.UnixEpoch;
        // A first look, a change, and the same again after the view was lost.
        for (var step = 0; step < 4; step++)
        {
            if (step == 3) { body.Invalidate(true); armoury.Invalidate(); wallets.Invalidate(); wallets.Kept.Pause(); key.Invalidate(); gear.InvalidateDomains(); bags.Reset(); followers.Reset(); }
            var ticks = 2000L * (step + 1); var frame = Frame(step); at = at.AddSeconds(2);
            retry.ShouldRetry(frame, false, 0, ticks);
            var main = body.Project(frame, at, ticks); var side = armoury.Project(frame.Armoury, at, ticks);
            var money = wallets.Project(frame.Currencies, at, ticks); var keys = key.Project(frame.KeyItems, at, ticks);
            var kept = wallets.Kept.Project([new(KeptCurrencyContracts.Cosmocredit, 5 + step)], at, ticks);
            foreach (var observation in side.Observations.AddRange(money.Observations).AddRange(kept).Concat(new[] { main.Observation, keys.Observation }.OfType<CaptureEnvelope>()))
            {
                seen++; _ = observation.IsValid; _ = observation.EstimatedBytes;
                _ = observation with { Place = observation.Updates.Any(update => !update.IsBaseline) ? new CapturePlace(1, 0) : null };
                if (CauseQuantityMatch.Forward(observation)) { bags.Changed(observation); followers.Changed(observation, ticks); }
            }
            foreach (var view in frame.EquipmentContainers) if (gear.Project(view.Container, view.Slots, at, ticks) is { } worn) { seen++; _ = worn.IsValid; _ = worn.EstimatedBytes; }
            followers.Follow(ticks, at);
            bags.Observe(1, new StoreContents(3, new Dictionary<AssetKey, long> { [new(AssetNamespace.Item, 5000)] = 9 - step }), ticks);
            foreach (var move in bags.Take(ticks, () => new(session.Id, CauseLogContracts.LogSource, ++logs))) _ = move.IsValid();
        }
        var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++logs), Guid.NewGuid(), CauseLogContracts.Expected.Keys.First(), CauseActor.Local, new(AssetNamespace.Item, 5000), 1, 0, at, 1, null, 0, null, null, null);
        _ = CauseLogContracts.IsValid(log); _ = JsonSerializer.Serialize(log);
        return seen;
    }

    // Everything that is asked in each frame or beside each read, with nothing to find.
    private sealed class Followers(Func<ObservationId> next)
    {
        private readonly RetainerGilTracker gil = new(1000); private readonly MarketListingTracker listings = new(1000); private readonly ItemNoticeTracker notices = new(1000); private readonly QuestGil quests = new(1000);
        private readonly ShopTradeTracker trades = new(1000); private readonly ItemLearnedTracker learned = new(1000); private readonly ItemOpenedTracker opened = new(1000); private readonly ItemUseTracker uses = new(1000); private readonly EnemyDrops enemies = new(1000);
        private readonly TeleportTracker teleports = new(1000); private readonly RepairTracker repairs = new(1000); private readonly DutyVisit visit = new(); private readonly DutyLoot loot = new(1000);
        private readonly RetainerEvidenceTracker evidence = new(); private readonly BozjaTracker bozja = new(); private readonly ServiceTracker services = new(1000);

        public void Changed(CaptureEnvelope quantity, long ticks)
        { loot.Changed(ticks); listings.Changed(quantity); notices.Changed(quantity); repairs.Paid(quantity); trades.Changed(quantity); learned.Changed(quantity); opened.Changed(quantity); uses.Changed(quantity, _ => new UseWay(0, 0, 0, 1, 1), _ => (0, 1)); _ = teleports.Paid(quantity); services.Changed(quantity); }

        // The first thing that a new recording does.
        public void Reset()
        { gil.Reset(); listings.Reset(); notices.Reset(); quests.Reset(); trades.Reset(); learned.Reset(); opened.Reset(); uses.Reset(); enemies.Reset(); teleports.Reset(); repairs.Reset(); visit.Reset(); loot.Reset(); evidence.Reset(); bozja.Reset(); services.Reset(); }

        public void Follow(long ticks, DateTimeOffset at)
        {
            var item = new AssetKey(AssetNamespace.Item, 5000);
            gil.Observe(1, 100, 50, at, ticks); listings.Observe(1, new Dictionary<AssetKey, long> { [item] = 1 }, ticks); _ = listings.Take(ticks); _ = notices.Take(ticks, next); _ = quests.Release(ticks);
            trades.Told(item, false, ticks); opened.Told(item, FlowCause.ItemUse, ticks); learned.Told(item, ticks); uses.Told(item, ticks); uses.Casting(5000, ticks); uses.Effects([new(UseWay.Food, 1, 1)], ticks); _ = uses.Take(ticks, next); learned.Carried(5000, false);
            _ = trades.Take(ticks, ImmutableDictionary<AssetKey, ImmutableArray<ShopOffer>>.Empty, next); _ = learned.Take(ticks, _ => false, next); _ = opened.Take(ticks, ImmutableDictionary<uint, ImmutableArray<Openable>>.Empty, next);
            loot.Here(visit.At(new CapturePlace(1, 0), at), true, ticks); loot.Coffers([], ticks); enemies.Seen([new(1, false, true)], ticks); _ = loot.Release(ticks, false, enemies.Near).Concat(quests.Release(ticks)).Count();
            teleports.Here(false, 0, 0, () => [], ticks); repairs.Observe(null, ticks); _ = repairs.Take(ticks); services.Here(1, ticks); services.Told(ticks); _ = services.Take(ticks, _ => [], next);
            evidence.Observe(0, new(RetainerEvidenceState.Unavailable), at, ticks); bozja.Observe(BozjaReading.None, at);
            _ = CurrencyReadbackAdmission.Inspect([new(28, 1, 10, 0, 0, false, 0, 1, null)], new HashSet<uint> { 28 }, 10).Values.Length;
            var sources = new KeptSources(new HashSet<uint> { KeptCurrencyContracts.Cosmocredit }); sources.Count(KeptCurrencyContracts.Cosmocredit, 1); _ = sources.Take();
        }
    }

    private static CharacterInventoryFrame Frame(int step)
    {
        static InventoryValue Item(uint id, int quantity = 1) => new(new(AssetNamespace.Item, id), quantity);
        static CharacterBag Bag(int container, int size, params InventoryValue[] values) => new(container, [.. values, .. Enumerable.Repeat(default(InventoryValue), size - values.Length)]);
        var worn = Bag(EquipmentObservation.Container, 14, Item(4000)); var slots = worn.Slots.Select((value, index) => new EquipmentSlotSnapshot(index, value.IsEmpty ? null : value.Asset, null)).ToImmutableArray();
        return new([.. Enumerable.Range(0, 4).Select(type => Bag(type, 35, Item(5000, 2 + step), Item(5001)))], 100 + step,
            new(2001, [.. Enumerable.Range(2, CharacterInventoryProjector.CrystalSlots).Select(id => Item((uint)id, 1 + step))]), worn,
            [.. CharacterArmouryProjector.Containers.Select(type => Bag(type, 35, Item(4001u + (uint)(step & 1))))], [Item(28, 1 + step), Item(29, 2)],
            Bag(2004, 10, new InventoryValue(new(AssetNamespace.EventItem, 2_000_001), 1 + step)), slots, [new(EquipmentObservation.Container, slots)]);
    }
}
