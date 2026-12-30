using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Inventory;

internal static class RetainerEvidenceChecks
{
    public static void Run(Action<bool, string> check)
    {
        const ulong character = 0xf111111111111111, owner = 0xf222222222222222;
        var item = new AssetKey(AssetNamespace.Item, 12042);
        ImmutableArray<InventoryValue> Slots(params InventoryValue[] values) =>
            [.. values, .. Enumerable.Repeat(default(InventoryValue), RetainerEvidence.Slots - values.Length)];
        var cache = Slots(new InventoryValue(item, 10));
        RetainerComparison Compare(ImmutableArray<InventoryValue> physical, bool current = true) =>
            RetainerEvidence.Compare(character, character, owner, owner, current, cache, physical);
        check(Compare(cache).State == RetainerEvidenceState.ValuesMatch && Compare(cache).MatchingAssets == 1,
            "Matching cache/physical quantities failed their diagnostic comparison.");
        check(Compare(Slots(new InventoryValue(item, 9))).State == RetainerEvidenceState.ValuesDiffer && Compare(Slots(new InventoryValue(item, 9))).DifferentAssets == 1,
            "Different cache/physical quantities appeared matched.");
        check(Compare(cache, false).State == RetainerEvidenceState.PreviousSessionCache,
            "An old local cache became current just because quantities matched.");
        check(Compare(default).State == RetainerEvidenceState.PhysicalUnavailable,
            "Unloaded physical inventory was treated as empty.");
        check(Compare([]).State == RetainerEvidenceState.InvalidShape && Compare([.. cache, default]).State == RetainerEvidenceState.InvalidShape,
            "Partial or oversized physical inventory was compared as complete.");
        check(RetainerEvidence.Compare(character, character + 1, owner, owner, true, cache, cache).State == RetainerEvidenceState.CharacterMismatch,
            "A different character's cached inventory was accepted.");
        check(RetainerEvidence.Compare(character, character, owner, owner + 1, true, cache, cache).State == RetainerEvidenceState.CacheMissing,
            "A different retainer's cache was accepted because its quantities matched.");
        check(RetainerEvidence.Compare(character, character, 0, 0, true, cache, cache).State == RetainerEvidenceState.NoCandidate,
            "No selected candidate was treated as an owner.");
        check(RetainerEvidence.Compare(character, character, owner, owner, true, default, cache).State == RetainerEvidenceState.CacheMissing,
            "Missing cache became a zero balance.");
        check(Compare(Slots(new InventoryValue(item, -1))).State == RetainerEvidenceState.InvalidShape && Compare(Slots(new InventoryValue(item, long.MaxValue))).State == RetainerEvidenceState.InvalidShape,
            "Invalid native-sized quantity escaped comparison bounds.");
        var hq = Slots(new InventoryValue(new AssetKey(AssetNamespace.Item, item.Id, true), 10));
        check(Compare(hq).State == RetainerEvidenceState.ValuesDiffer && Compare(hq).DifferentAssets == 2,
            "HQ and normal items were merged in ownership diagnostics.");
        var collectable = Slots(new InventoryValue(new AssetKey(AssetNamespace.Item, 12042, false, true), 1));
        check(RetainerEvidence.Compare(character, character, owner, owner, true, collectable, collectable).State == RetainerEvidenceState.UnsupportedAsset,
            "Cache without collectible value was claimed to prove the complete asset key.");
        var eventItem = Slots(new InventoryValue(new AssetKey(AssetNamespace.EventItem, 12042), 1));
        check(RetainerEvidence.Compare(character, character, owner, owner, true, eventItem, eventItem).State == RetainerEvidenceState.UnsupportedAsset,
            "An unsupported item namespace was claimed to match physical retainer items.");
        check(Compare(Slots(new InventoryValue(item, 4), new(item, 6))).State == RetainerEvidenceState.ValuesMatch,
            "Slot sorting/split stacks were mistaken for a quantity mismatch.");
        check(RetainerEvidence.Compare(character, character, owner, owner, true, cache, cache, false).State == RetainerEvidenceState.ValuesDiffer,
            "A conflicting retainer-wallet cross-check was hidden by matching bags.");
        check(RetainerEvidence.Compare(character, character, owner, owner, true, Slots(), Slots()).State == RetainerEvidenceState.ValuesMatch,
            "A known empty full-length view was confused with missing inventory.");
        check(Compare(cache).Pages == "1/0/0/0/0/0/0" && Compare(default).Pages == "" && Compare([.. Enumerable.Repeat(new InventoryValue(item, 1), 30), .. Enumerable.Repeat(default(InventoryValue), 145)]).Pages == "25/5/0/0/0/0/0",
            "Filled slots of a page are wrong, or an unread inventory was counted.");
        var tracker = new RetainerEvidenceTracker();
        var at = DateTimeOffset.UtcNow;
        tracker.Observe(owner, Compare(cache), at, 1); tracker.Observe(owner, Compare(cache), at.AddSeconds(1), 2);
        check(tracker.Snapshot.Recent.Length == 1 && tracker.Snapshot.Current!.MonotonicTicks == 2,
            "Repeated unchanged evidence grew transitions or froze the last-read time.");
        tracker.Observe(owner + 1, Compare(cache), at, 3);
        check(tracker.Snapshot.Current!.Alias == 2 && tracker.Snapshot.Recent.Length == 2,
            "Different retainers shared a diagnostic alias.");
        for (var i = 0; i < 1000; i++) tracker.Observe(owner, new(i % 2 == 0 ? RetainerEvidenceState.ValuesDiffer : RetainerEvidenceState.ValuesMatch), at, i + 4);
        check(tracker.Snapshot.Recent.Length == 16, "Retainer transitions did not stay bounded.");
        var report = RetainerEvidence.Report(tracker.Snapshot);
        check(report.Length < 6500 && report.Contains("ReceiptAdapter=unavailable") && report.Contains("not-owner-or-full-receipt-proof") &&
            !report.Contains(owner.ToString()) && !report.Contains(owner.ToString("x16")) && !report.Contains(character.ToString("x16")),
            "Retainer diagnostics leaked identities or promoted comparisons to receipts.");
        tracker.Reset();
        check(tracker.Snapshot.Current is null && tracker.Snapshot.Recent.IsEmpty, "Session reset retained old retainer evidence.");
        tracker.Observe(owner, Compare(cache), at, 1);
        check(tracker.Snapshot.Current!.Alias == 1, "Retainer aliases survived a new character/session.");
    }
}
