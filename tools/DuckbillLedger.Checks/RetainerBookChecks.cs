using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

internal static class RetainerBookChecks
{
    public static void Run(Action<bool, string> check)
    {
        const ulong a = 0xa1, b = 0xb2; var clock = new DateTimeOffset(2026, 12, 30, 11, 32, 0, TimeSpan.Zero); var now = clock;
        var ore = new AssetKey(AssetNamespace.Item, 5111); var cloth = new AssetKey(AssetNamespace.Item, 5333, true); var shard = new AssetKey(AssetNamespace.Item, 8);
        ImmutableArray<RetainerItem> ofA = [new(RetainerPart.Bag, ore, 40), new(RetainerPart.Crystal, shard, 900)], ofB = [new(RetainerPart.Bag, cloth, 3)];
        ImmutableArray<RetainerListEntry> List(long gilA, long gilB, bool known = true) => [new(a, "A", gilA, known), new(b, "B", gilB, known)];
        RetainerView View(ulong selected, bool matches, long gil, ImmutableArray<RetainerItem> items, bool open = false) => new(selected, matches, open, gil, items);
        var tracker = new RetainerBookTracker(); RetainerStock Row(ulong id) => tracker.Book.Retainers.Single(r => r.Id == id);
        bool See(ImmutableArray<RetainerListEntry> list, RetainerView? view = null, int times = 2) { var changed = false; for (var i = 0; i < times; i++) { now = now.AddSeconds(1); changed |= tracker.Observe(new(list, view), now); } return changed; }

        check(!See(default) && tracker.Book.Retainers.IsEmpty, "A missing list became a retainer.");
        check(!See(List(5000, 700), times: 1) && See(List(5000, 700), times: 1) && tracker.Book.Gil == 5700 && Row(a) is { ItemsAt: null, Items.IsEmpty: true }, "The list was used before it settled, or its gil is wrong.");
        check(!See(List(5000, 700)), "An unchanged list was a change.");
        // The order of the retainer diagnostic: A, then B while A's items are still there, then B's own, then A again with a deposit.
        check(See(List(5000, 700), View(a, true, 5000, ofA)) && Row(a).Items.SequenceEqual(ofA), "The items of the first retainer are missing.");
        check(!See(List(5000, 700), View(b, false, 5000, ofA), 3) && Row(b) is { Gil: 700, Items.IsEmpty: true, ItemsAt: null }, "The items of one retainer were given to another.");
        check(See(List(5000, 700), View(b, true, 700, ofB)) && Row(b).Items.SequenceEqual(ofB) && Row(a).Items.SequenceEqual(ofA), "The second retainer is wrong.");
        See(List(5000, 700), View(a, true, 5000, ofA, true));
        check(!See(List(5000, 700), View(a, false, 6000, ofA, true), 1) && See(List(5000, 700), View(a, false, 6000, ofA, true), 1) && Row(a).Gil == 6000, "A deposit did not count while the list was older.");
        // The state for the market does change, so the retainers themselves are compared.
        var deposited = tracker.Book.Retainers; See(List(6000, 700), View(a, true, 6000, ofA)); check(tracker.Book.Retainers.SequenceEqual(deposited) && tracker.Book.Gil == 6700, "The renewed list changed the gil again.");
        // A page that is being filled again is seen once at most.
        See(List(6000, 700), View(a, false, 6000, []), 1); check(Row(a).Items.SequenceEqual(ofA), "A half-filled view was saved.");
        ImmutableArray<RetainerItem> less = [new(RetainerPart.Bag, ore, 15), new(RetainerPart.Crystal, shard, 900)];
        check(See(List(6000, 700), View(a, false, 6000, less, true)) && Row(a).Items.SequenceEqual(less), "A withdrawal while open did not count.");
        See(List(6500, 700), View(a, false, 6000, less, true)); check(Row(a).Gil == 6500, "A newer list lost against the open containers.");
        // Later the market pays this retainer. The containers are still the old ones.
        See(default); check(See(List(9000, 700), View(a, false, 6000, less)) && Row(a).Gil == 9000 && Row(a).Items.SequenceEqual(less), "Old containers replaced a newer list.");

        // Times say when it was seen, not when the same memory was read again.
        var seen = Row(b).GilAt; var items = Row(a).ItemsAt; See(List(9000, 700), times: 5); check(Row(b).GilAt == seen && Row(a).ItemsAt == items, "Reading the same memory again renewed the time.");
        See(default); See(List(9000, 700)); check(Row(b).GilAt > seen && Row(a).ItemsAt == items, "A new visit to the bell did not renew the time of the gil.");
        See(List(9000, 700), View(a, true, 9000, less)); check(Row(a).ItemsAt == items, "Items were called seen without opening the inventory.");
        See(List(9000, 700), View(a, true, 9000, less, true)); check(Row(a).ItemsAt > items, "Opening the inventory did not renew its time.");
        items = Row(a).ItemsAt; tracker.Reset(); See(List(9000, 700)); check(Row(a).ItemsAt == items && tracker.Book.Gil == 9700, "An area change lost what was seen.");

        // Another character's list, or one that left the service.
        check(!See(List(1, 2, false)) && tracker.Book.Gil == 9700, "A list that is not of this character was used.");
        check(See([new(b, "B", 700, true)]) && tracker.Book.Retainers.Single().Id == b, "A dismissed retainer still counts.");
        var copy = new RetainerBookTracker(); copy.Load(tracker.Book); check(!copy.Observe(new(default, null), now) && copy.Book == tracker.Book, "The saved state was lost before the first list.");

        // The total of the holdings.
        var gil = RetainerBook.GilAsset; Holding Own(AssetKey asset, long quantity, int container, bool currency) => new(new("character", 9, container), asset, "own", currency, quantity, clock, 1, DomainCoverage.LastKnown);
        var book = new RetainerBook([new(a, "A", 5000, clock, [new(RetainerPart.Bag, ore, 40), new(RetainerPart.Equipped, ore, 1), new(RetainerPart.Crystal, shard, 900)], clock), new(b, "B", 0, clock, ofB, clock)]);
        ImmutableArray<AssetHoldingTotal> own = [new(gil, "gil", true, 1000, false, [Own(gil, 1000, 2000, true)]), new(ore, "ore", false, null, true, [Own(ore, 2, 0, false) with { Coverage = DomainCoverage.Gap }]), new(shard, "shard", true, 10, false, [Own(shard, 10, 2001, true)])];
        var all = book.AddTo(own); AssetHoldingTotal Of(AssetKey asset) => all.Single(row => row.Asset == asset);
        check(book.IsValid && Of(gil).KnownQuantity == 6000 && Of(gil).Locations.Length == 3 && Of(shard) is { KnownQuantity: 910, IsCurrency: true }, "Gil or crystals of retainers are not in the total.");
        check(Of(ore) is { KnownQuantity: null, Locations.Length: 3 }, "An unknown place of the character looked complete.");
        check(Of(cloth) is { KnownQuantity: 3, IsCurrency: false } && Of(cloth).Locations.Single().Domain == RetainerBook.Place(b, RetainerPart.Bag), "An item that only a retainer has is missing.");
        check(all.Select(row => row.IsCurrency).SequenceEqual([true, true, false, false]) && RetainerBook.Empty.AddTo(own) == own, "The order changed, or no retainer changed the holdings.");
        check(!new RetainerBook([book.Retainers[0], book.Retainers[0]]).IsValid && !new RetainerBook([book.Retainers[0] with { Gil = -1 }]).IsValid && !new RetainerBook([book.Retainers[0] with { ItemsAt = null }]).IsValid, "An impossible state is valid.");
    }
}
