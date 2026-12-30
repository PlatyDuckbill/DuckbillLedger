using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

internal static class ItemNoticeChecks
{
    private const long Second = 1000; private const ulong Self = 9974;
    private static readonly LedgerSession Session = new(Guid.NewGuid(), new(GameRegion.Korea, Self));
    private static readonly DateTimeOffset At = new(2026, 12, 30, 15, 0, 0, TimeSpan.Zero);
    private static AssetKey Item(uint id, bool hq = false) => new(AssetNamespace.Item, id, hq);
    private static readonly AssetKey Poetics = Item(28), Newest = Item(49), Seals = Item(21), Points = Item(29), Hat = Item(8000), Matter = Item(10386);
    private static ObservationId Id(long sequence) => new(Session.Id, CauseLogContracts.LogSource, sequence);

    private static CaptureEnvelope Record(string source, long sequence, long ticks, int container, AssetKey asset, long before, long after, bool baseline = false) =>
        new(Session.Character, new(Session.Id, source, sequence), At, ticks, "offline/v1", "synthetic", [new(new("character", Self, container), 1, baseline, true, [new(asset, "Item " + asset.Id, source == CharacterCurrencyProjector.Source, baseline ? null : before, after)])], []);
    private static CaptureEnvelope Wallet(long sequence, long ticks, AssetKey asset, long before, long after, bool baseline = false) => Record(CharacterCurrencyProjector.Source, sequence, ticks, CharacterCurrencyProjector.WalletContainer(asset.Id), asset, before, after, baseline);
    private static CaptureEnvelope Bag(long sequence, long ticks, AssetKey asset, long before, long after) => Record(CharacterInventoryProjector.Source, sequence, ticks, 0, asset, before, after);

    public static void Run(Action<bool, string> check)
    {
        long made = 0; ObservationId Next() => Id(++made);
        ImmutableArray<ItemNotice> Told(Action<ItemNoticeTracker> tell, long ticks, params CaptureEnvelope[] records) { var tracker = new ItemNoticeTracker(Second); tell(tracker); foreach (var record in records) tracker.Changed(record); return tracker.Take(ticks, Next); }

        // Received: one message, several messages before one read, and two currencies at once.
        var duty = Wallet(1, 5000, Poetics, 900, 1030);
        var one = Told(t => t.Obtained(657, Poetics, 130, 4950), 5000, duty).Single();
        check(one.IsValid() && one.Build(duty, new(Session.Id, CauseLogContracts.FlowSource, 1)) is { IsValid: true, Flows: [{ Cause: FlowCause.CurrencyObtained, Kind: FlowKind.Acquisition, IsOutflow: false, Quantity: 130, IsCurrency: true, Confidence: Confidence.Estimated }] }, "A received currency has no source.");
        check(Told(t => { t.Obtained(657, Poetics, 100, 4900); t.Obtained(2164, Poetics, 30, 4950); }, 5000, duty) is [{ Parts.Length: 2 }] && Told(t => { t.Obtained(657, Poetics, 130, 4900); t.Obtained(3987, Newest, 40, 4900); }, 5000, duty, Wallet(2, 5000, Newest, 0, 40)).Length == 2, "Several messages, or two currencies, are not told apart.");
        check(Told(t => { t.Obtained(657, Poetics, 130, 4900); t.Obtained(657, Poetics, 50, 5000); }, 5000, duty) is [{ Parts: [{ Quantity: 130 }] }], "A message about a later record hides the first.");
        check(Told(t => t.Obtained(1300, ItemNotice.Seals(2)!.Value, 500, 4900), 5000, Wallet(1, 5000, Seals, 0, 500)).Length == 1 && ItemNotice.Seals(0) is null && ItemNotice.Seals(4) is null && Told(t => t.Obtained(4765, Points, 10, 4900), 5000, Wallet(1, 5000, Points, 5, 15)).Length == 1, "Company seals or points have no source.");

        // An exchange has a record on each side, in the bags or the armoury chest, and each is proven alone.
        var paid = Wallet(1, 5000, Poetics, 1030, 935); var got = Bag(1, 5000, Hat, 0, 1); void Trade(ItemNoticeTracker t) => t.Exchanged(1946, Poetics, 95, Hat, 1, 4950);
        var both = Told(Trade, 5000, paid, got);
        check(both.Length == 2 && both.Single(n => n.Outward) is { Other: { } what, OtherQuantity: 1 } gave && what == Hat && both.Single(n => !n.Outward) is { OtherQuantity: 95 } came && came.Other == Poetics && gave.Matches(paid) && !gave.Matches(got) && came.Matches(got) &&
            gave.Build(paid, new(Session.Id, CauseLogContracts.FlowSource, 1)).Flows is [{ Cause: FlowCause.ItemExchange, Kind: FlowKind.Conversion, IsOutflow: true, Quantity: 95 }], "The two sides of an exchange are not told.");
        check(Told(Trade, 5000, paid).Length == 1 && Told(t => t.Exchanged(ItemNotice.SealExchange, Seals, 200, Matter, 1, 4950), 5000, Wallet(1, 5000, Seals, 900, 700), Record(CharacterArmouryProjector.Source, 1, 5000, 3500, Matter, 0, 1)).Length == 2, "One side alone, or gear in the armoury chest, is not told.");
        check(Told(t => { t.Exchanged(1946, Poetics, 50, Matter, 5, 4900); t.Exchanged(1946, Poetics, 50, Matter, 5, 4990); }, 5000, Wallet(1, 5000, Poetics, 200, 100), Bag(1, 5000, Matter, 0, 10)) is [{ Parts.Length: 2, OtherQuantity: 10 or 100 }, { Parts.Length: 2 }], "Two equal exchanges that were read once are lost.");
        // The message can come a moment after the record, and explains it once.
        var late = new ItemNoticeTracker(Second); late.Changed(duty); check(late.Take(5000, Next).IsEmpty, "A record without a message has a source."); late.Obtained(657, Poetics, 130, 5100); check(late.Take(5150, Next).Length == 1 && late.Take(5200, Next).IsEmpty && late is { Messages: 1, Found: 1 }, "A late message is lost, or used twice.");

        // Nothing is concluded from another count, direction, currency or time, or when two explanations fit.
        check(Told(t => t.Obtained(657, Poetics, 129, 4950), 5000, duty).IsEmpty && Told(t => t.Obtained(657, Poetics, 95, 4950), 5000, paid).IsEmpty && Told(t => t.Obtained(657, Newest, 130, 4950), 5000, duty).IsEmpty && Told(t => t.Obtained(657, Poetics, 130, 3000), 5000, duty).IsEmpty && Told(Trade, 5000, Bag(1, 5000, Hat, 1, 0)).IsEmpty, "Another change became a source.");
        check(Told(t => { t.Obtained(657, Poetics, 130, 4950); t.Exchanged(1946, Hat, 1, Poetics, 130, 4950); }, 5000, duty).IsEmpty && Told(t => { t.Exchanged(1946, Poetics, 95, Hat, 1, 4950); t.Exchanged(1946, Poetics, 95, Matter, 1, 4960); }, 5000, paid).IsEmpty, "One of two explanations was chosen.");
        check(Told(t => t.Obtained(657, Poetics, 130, 4950), 5000, Wallet(1, 5000, Poetics, 0, 130, true)).IsEmpty, "The first read of a wallet became a source.");

        // Which messages, and what a saved one must be.
        check(ItemNotice.Only(657) && ItemNotice.Only(1783) && ItemNotice.Only(4765) && !ItemNotice.Only(1232) && !ItemNotice.Only(1946) && ItemNotice.Obtained(1687) is null && !ItemNotice.IsWallet(Item(1)) && !ItemNotice.IsWallet(Item(28, true)) && !ItemNotice.IsWallet(Hat), "The messages or the wallets are not the known ones.");
        var saved = both.Single(n => n.Outward); var original = saved.Original(Session.Character);
        check(ReadEvidence.IsOriginal(original.ContractVersion) && ReadEvidence.Read(original) is ItemNotice again && again.IsValid() && again.Matches(paid) && again.Other == Hat && again.Parts is [{ LogId: 1946, Quantity: 95 }] && ReadEvidence.Read(original with { ContractVersion = ItemMove.Contract }) is null, "A saved message cannot be read again.");
        foreach (var bad in new[] { saved with { Parts = [] }, saved with { Parts = default }, saved with { Parts = [new(657, 95)] }, saved with { Parts = [new(1946, 0)] }, saved with { Other = null }, saved with { Other = Poetics }, saved with { OtherQuantity = 0 }, saved with { Asset = Matter }, saved with { Cause = FlowCause.ItemObtained }, saved with { Cause = FlowCause.CurrencyObtained }, one with { Outward = true }, one with { Asset = Hat }, one with { Receipt = Guid.Empty }, one with { Other = Hat } }) check(!bad.IsValid(), "A damaged message is valid: " + bad);
        check(!saved.Matches(paid with { Id = paid.Id with { Sequence = 9 } }) && !saved.Matches(Wallet(1, 5000, Poetics, 1030, 936)), "A saved message fits another record.");

        bool Allowed(AssetKey asset, uint wallet, FlowCause cause) => CauseLogContracts.AllowsQuantity(asset, new("character", Self, CharacterCurrencyProjector.WalletContainer(wallet)), Session.Character, CharacterCurrencyProjector.Source, cause);
        check(Allowed(Poetics, 28, FlowCause.CurrencyObtained) && Allowed(Poetics, 28, FlowCause.ItemExchange) && !Allowed(Poetics, 49, FlowCause.CurrencyObtained) && !Allowed(Hat, 28, FlowCause.ItemExchange) && !Allowed(Poetics, 28, FlowCause.ItemObtained) && !Allowed(Poetics, 28, FlowCause.Unspecified), "A wallet takes another currency, or another source.");
        // The matcher takes wallets now, and a message about an item cannot claim one.
        ImmutableArray<CaptureEnvelope> Match(CaptureEnvelope quantity, IReadEvidence[] evidence, params CauseLog[] logs)
        { var matcher = new CharacterCauseMatcher(Second); matcher.Begin(Session); check(CauseQuantityMatch.Forward(quantity) && matcher.AddQuantity(quantity), "The matcher refused a wallet."); foreach (var value in evidence) check(matcher.AddMove(value), "The matcher refused a message."); foreach (var log in logs) matcher.AddLog(log); return matcher.Advance(quantity.MonotonicTicks + 2 * Second); }
        check(Match(duty, [one]) is [{ ContractVersion: ItemNotice.Version, Flows: [{ Cause: FlowCause.CurrencyObtained, Quantity: 130 }] }] && !CauseQuantityMatch.Forward(Wallet(1, 5000, Poetics, 0, 5, true)), "A currency was not matched, or a first read was.");
        check(Match(duty, [], new CauseLog(Id(901), Guid.NewGuid(), 1233, CauseActor.Local, Poetics, 130, 0, At, 5000)).IsEmpty && Match(duty, [one, one with { Id = Id(902), Receipt = Guid.NewGuid() }]).IsEmpty, "A wallet was explained by the message of an item, or twice.");
    }
}
