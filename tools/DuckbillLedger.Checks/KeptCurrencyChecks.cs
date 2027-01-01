using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

internal static class KeptCurrencyChecks
{
    private const uint Scrip = 41784, Silver = 45043, Cosmic = 45690, Cluster = 31135;
    private static readonly CharacterKey Mine = new(GameRegion.Korea, 9971), Theirs = new(GameRegion.Korea, 9972);
    private static readonly DateTimeOffset At = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    private static CurrencyReading Of(uint id, long quantity, bool certain = true) => new(id, quantity, certain);
    private static string Wallet(uint id, CharacterKey? character = null) => new LedgerDomain("character", (character ?? Mine).ContentId, CharacterCurrencyProjector.WalletContainer(id)).ToString();

    public static void Run(Action<bool, string> check)
    {
        var grouped = CurrencyGroups.All.SelectMany(group => group.Items).ToArray();
        check(grouped.Length == grouped.Distinct().Count() && grouped.ToHashSet().SetEquals(KeptCurrencyContracts.All.Concat(CharacterCurrencyContracts.All.Select(item => item.ItemId)).Append(1u)), "A recorded currency is in no group of the currency page, or in two.");
        check(CurrencyGroups.All.Select(group => group.Kind).SequenceEqual(Enum.GetValues<CurrencyGroupKind>()) && CurrencyGroups.All[0].Items[0] == 1 && CurrencyGroups.All.SkipWhile(group => !group.Place).TakeWhile(group => group.Place).Count() == 4 && CurrencyGroups.All.Count(group => group.Place) == 4 && CurrencyGroups.All[^1].Kind == CurrencyGroupKind.Tribes && CurrencyGroups.All.Single(group => group.Items.Contains(39885u)).Kind == CurrencyGroupKind.Variant, "Gil is not first, the contents are not together, or a dungeon coin is with the tribes.");
        check(KeptCurrencyContracts.All.Distinct().Count() == KeptCurrencyContracts.All.Length && KeptCurrencyContracts.All.All(id => !CharacterCurrencyContracts.IsSupported(id) && ItemNotice.IsWallet(new(AssetNamespace.Item, id)) &&
            CharacterCurrencyProjector.TryWallet(CharacterCurrencyProjector.WalletContainer(id), out var same) && same == id) && KeptCurrencyContracts.Cosmic.Concat(KeptCurrencyContracts.Crescent).Concat(KeptCurrencyContracts.Special).All(KeptCurrencyContracts.IsSupported), "A currency has no wallet of its own.");
        // The ledger refuses more than 128 places, and the other places need their room.
        check(KeptCurrencyContracts.All.Length + CharacterCaptureScope.Containers.Length <= 110 && !CharacterCurrencyProjector.TryWallet(CharacterCurrencyProjector.DomainBase + 4551, out _), "The currencies do not fit in the ledger.");
        check(KeptCurrencyContracts.ValidSheetRow(Scrip, 100, 0, 0, "scrip") && KeptCurrencyContracts.ValidSheetRow(Silver, 63, 0, 0, "silver") && !KeptCurrencyContracts.ValidSheetRow(Scrip, 44, 0, 0, "scrip") && !KeptCurrencyContracts.ValidSheetRow(Scrip, 100, 1, 0, "scrip") &&
            !KeptCurrencyContracts.ValidSheetRow(Scrip, 100, 0, 1, "scrip") && !KeptCurrencyContracts.ValidSheetRow(Scrip, 100, 0, 0, "") && !KeptCurrencyContracts.ValidSheetRow(4551, 100, 0, 0, "potion"), "Another item passes as a currency.");
        check(KeptCurrencyContracts.SpecialItem(2) == 33913 && KeptCurrencyContracts.SpecialItem(7) == 41785 && KeptCurrencyContracts.SpecialItem(0) == 0 && KeptCurrencyContracts.SpecialItem(8) == 0, "A special currency of the shops is another item.");

        // One place is enough, the store and a display know their zero, and a count of zero alone is not certain.
        KeptReading Told(Action<KeptSources> tell) { var sources = new KeptSources(KeptCurrencyContracts.All.ToHashSet()); tell(sources); return sources.Take(); }
        check(Told(s => { s.Store(Scrip, 500); s.Count(Scrip, 0); s.Count(Silver, 712); s.Count(Cosmic, 0); s.Shown(Cosmic, 900); }) is { Stored: 1, Counted: 1, Shown: 1, Differ: 0 } told && told.Values.SequenceEqual([Of(Scrip, 500), Of(Silver, 712), Of(Cosmic, 900)]), "A currency is lost when one place is empty.");
        check(Told(s => { s.Store(Scrip, 0); s.Count(Silver, 0); s.Count(Cosmic, 0); s.Shown(Cosmic, 0); }).Values.SequenceEqual([Of(Scrip, 0), Of(Silver, 0, false), Of(Cosmic, 0)]), "A zero is certain where it is not, or the other way.");
        check(Told(s => { s.Store(Scrip, 500); s.Count(Scrip, 480); }) is { Differ: 1 } apart && apart.Values.SequenceEqual([Of(Scrip, 500)]), "A count replaced the store.");
        check(Told(s => { s.Count(Silver, 700); s.Shown(Silver, 712); }) is { Differ: 1 } late && late.Values.SequenceEqual([Of(Silver, 700)]), "A display that is late replaced the count.");
        check(Told(s => { s.Store(4551, 5); s.Count(Silver, -1); s.Shown(Silver, 1L + int.MaxValue); }).Values.IsEmpty && new KeptSources(new HashSet<uint> { 4551 }) is var odd && Quiet(odd), "Something that is no currency was read.");
        static bool Quiet(KeptSources sources) { sources.Count(4551, 5); sources.Count(Silver, 5); return sources.Take().Values.IsEmpty; }

        long made = 0; KeptCurrencies Open(CharacterKey? character = null, params string[] ledger) { var kept = new KeptCurrencies(() => ++made, 1000); kept.Begin(new(Guid.NewGuid(), character ?? Mine), ledger); return kept; }
        ImmutableArray<CaptureEnvelope> Look(KeptCurrencies kept, long at, params CurrencyReading[] values) => kept.Project([.. values], At.AddMilliseconds(at), at);
        bool Start(ImmutableArray<CaptureEnvelope> found, uint id, long amount) => found is [{ IsValid: true, Flows.IsEmpty: true, Updates: [{ IsBaseline: true, Verified: true, Values: [{ Before: null, IsCurrency: true } value] } update] }] && value.Asset.Id == id && value.After == amount && update.Domain.ToString() == Wallet(id);
        bool Change(ImmutableArray<CaptureEnvelope> found, long before, long after) => found is [{ IsValid: true, Flows: [{ Kind: FlowKind.Unknown, Confidence: Confidence.Unclassified } flow], Updates: [{ IsBaseline: false, Values: [var value] }] }] && value.Before == before && value.After == after && flow.Quantity == Math.Abs(after - before) && flow.IsOutflow == after < before;

        // The first amount has to stay for five seconds, and nothing is recorded while it still moves.
        var kept = Open(); check(Look(kept, 0, Of(Scrip, 300)).IsEmpty && Look(kept, 3000, Of(Scrip, 500)).IsEmpty && Look(kept, 7900, Of(Scrip, 500)).IsEmpty && Start(Look(kept, 8000, Of(Scrip, 500)), Scrip, 500) && kept.Recorded == 1, "The first amount was not waited for.");
        check(Look(kept, 9000, Of(Scrip, 500)).IsEmpty && Change(Look(kept, 10000, Of(Scrip, 620)), 500, 620) && Change(Look(kept, 10300, Of(Scrip, 20)), 620, 20) && Change(Look(kept, 10600, Of(Scrip, 0)), 20, 0), "A change of a currency is not recorded.");
        // A loading screen: the same amount goes on, another amount is a new start and not income.
        var cut = Open(); Look(cut, 0, Of(Scrip, 500)); cut.Pause(); check(Look(cut, 9000, Of(Scrip, 500)).IsEmpty && Look(cut, 13900, Of(Scrip, 500)).IsEmpty && Start(Look(cut, 14000, Of(Scrip, 500)), Scrip, 500), "The wait did not start again after a loading screen.");
        kept.Pause(); check(Look(kept, 11000, Of(Scrip, 0)).IsEmpty && Look(kept, 13000, Of(Scrip, 0)).IsEmpty && Change(Look(kept, 13300, Of(Scrip, 40)), 0, 40), "The wallet did not go on after a loading screen.");
        kept.Pause(); check(Look(kept, 14000, Of(Scrip, 90)).IsEmpty && Look(kept, 15900, Of(Scrip, 90)).IsEmpty && Look(kept, 16000, Of(Scrip, 90)) is [{ Updates: [{ Epoch: 2 }] }] again && Start(again, Scrip, 90), "A change that nobody saw became income.");
        // Leaving a content says nothing about its currency.
        check(Look(kept, 17000).IsEmpty && Look(kept, 90000).IsEmpty && Look(kept, 91000, Of(Scrip, 90)).IsEmpty && Look(kept, 93000, Of(Scrip, 90)).IsEmpty && kept.Recorded == 1, "A currency that cannot be read became zero.");
        // The saved state is not certain any more.
        kept.Forget(); check(kept.Recorded == 0 && Look(kept, 94000, Of(Scrip, 90)).IsEmpty && Look(kept, 98900, Of(Scrip, 90)).IsEmpty && Look(kept, 99000, Of(Scrip, 90)) is [{ Updates: [{ Epoch: 3 }] }] fresh && Start(fresh, Scrip, 90), "A lost wallet did not start again.");
        kept.Forget(); check(Look(kept, 100000, Of(Scrip, 0)).IsEmpty && Start(Look(kept, 105000, Of(Scrip, 0)), Scrip, 0), "A saved wallet that is empty now was not told.");

        // An empty currency is no record until there is something in it. A wallet that the ledger has is told also when it is empty.
        var empty = Open(); check(Look(empty, 0, Of(Cluster, 0)).IsEmpty && Look(empty, 5000, Of(Cluster, 0)).IsEmpty && empty.Recorded == 0 && Look(empty, 6000, Of(Cluster, 7)) is [var zero, var gain] && Start([zero], Cluster, 0) && Change([gain], 0, 7) && gain.Id.Sequence > zero.Id.Sequence, "The first gain of a currency is lost.");
        var spent = Open(Mine, Wallet(Cluster)); check(Look(spent, 0, Of(Cluster, 0)).IsEmpty && Start(Look(spent, 5000, Of(Cluster, 0)), Cluster, 0), "A wallet that was emptied unseen keeps its old amount.");
        var other = Open(Mine, Wallet(Cluster, Theirs)); check(Look(other, 0, Of(Cluster, 0)).IsEmpty && Look(other, 5000, Of(Cluster, 0)).IsEmpty, "The wallet of another character counts as an own one.");

        // Some amounts are zero also when nothing is loaded.
        var unsure = Open(Mine, Wallet(Cosmic)); check(Look(unsure, 0, Of(Cosmic, 0, false)).IsEmpty && Look(unsure, 9000, Of(Cosmic, 0, false)).IsEmpty && unsure.Seen == 0 && Look(unsure, 10000, Of(Cosmic, 800, false)).IsEmpty && Start(Look(unsure, 15000, Of(Cosmic, 800, false)), Cosmic, 800) &&
            Look(unsure, 16000, Of(Cosmic, 0, false)).IsEmpty && Look(unsure, 17000, Of(Cosmic, 800, false)).IsEmpty && Look(unsure, 19500, Of(Cosmic, 0, false)).IsEmpty && Look(unsure, 22400, Of(Cosmic, 0, false)).IsEmpty &&
            Change(Look(unsure, 22500, Of(Cosmic, 0, false)), 800, 0), "An uncertain zero is not handled."); unsure.Pause();
        check(Look(unsure, 23000, Of(Cosmic, 0, false)).IsEmpty && Look(unsure, 30000, Of(Cosmic, 0, false)).IsEmpty, "An uncertain zero was believed after a loading screen.");

        var cosmic = Open(); Look(cosmic, 0, Of(Cosmic, 800, false)); Look(cosmic, 5000, Of(Cosmic, 800, false)); cosmic.Pause();
        check(Look(cosmic, 6000, Of(Cosmic, 0, false)).IsEmpty && Look(cosmic, 30000, Of(Cosmic, 0, false)).IsEmpty && Look(cosmic, 31000, Of(Cosmic, 800, false)).IsEmpty && Look(cosmic, 33000, Of(Cosmic, 800, false)).IsEmpty, "A known amount became an uncertain zero after a loading screen.");
        // Back in the content with another amount: nobody saw how it changed.
        var back = Open(); Look(back, 0, Of(Silver, 50)); Look(back, 5000, Of(Silver, 50)); Look(back, 6000); check(Look(back, 60000, Of(Silver, 80)).IsEmpty && Start(Look(back, 62000, Of(Silver, 80)), Silver, 80), "A change while the content was left became income.");

        // Another character: the number of the one before is not believed until it changes.
        var game = Open(); Look(game, 0, Of(Scrip, 700), Of(Cluster, 0), Of(Silver, 50)); Look(game, 5000, Of(Scrip, 700), Of(Cluster, 0), Of(Silver, 50)); game.Begin(new(Guid.NewGuid(), Theirs));
        check(game.Held == 2 && Look(game, 6000, Of(Scrip, 700), Of(Silver, 60)).IsEmpty && Look(game, 20000, Of(Scrip, 700), Of(Silver, 60)) is [{ Character: var owner, Updates: [{ Values: [{ After: 60, Asset.Id: Silver }] }] }] && owner == Theirs && game.Held == 1, "The amount of another character was recorded.");
        check(Look(game, 21000, Of(Scrip, 710)).IsEmpty && Look(game, 26000, Of(Scrip, 710)) is [{ Updates: [{ IsBaseline: true, Values: [{ After: 710 }] }] }], "An own amount stayed out.");
        game.Begin(new(Guid.NewGuid(), Theirs)); check(game.Held == 0 && Look(game, 27000, Of(Scrip, 710)).IsEmpty && Look(game, 32000, Of(Scrip, 710)).Length == 1, "The same character was not believed after a new login.");
        // Back to the first character, whose number was never believed for the other one.
        var twice = Open(); Look(twice, 0, Of(Scrip, 700)); Look(twice, 5000, Of(Scrip, 700)); twice.Begin(new(Guid.NewGuid(), Theirs)); check(Look(twice, 6000, Of(Scrip, 700)).IsEmpty && Look(twice, 20000, Of(Scrip, 700)).IsEmpty, "The amount of another character was believed after a while.");
        twice.Begin(new(Guid.NewGuid(), Mine)); check(twice.Held == 0 && Look(twice, 21000, Of(Scrip, 700)).IsEmpty && Start(Look(twice, 26000, Of(Scrip, 700)), Scrip, 700), "The first character lost its amount.");
        foreach (var bad in new CurrencyReading[][] { [Of(4551, 1)], [Of(Scrip, -1)], [Of(Scrip, 1), Of(Scrip, 1)], [Of(Scrip, 1L + int.MaxValue)] }) { var refused = false; try { Look(Open(), 0, bad); } catch (ArgumentException) { refused = true; } check(refused, "A wrong reading was accepted."); }

        // Both kinds of wallets number their records together.
        var both = new CharacterCurrencyProjector(1000); both.Begin(new(Guid.NewGuid(), Mine)); var first = both.Project([.. CharacterCurrencyContracts.All.Select(c => new DuckbillLedger.Core.Inventory.InventoryValue(new(AssetNamespace.Item, c.ItemId), 1))], At, 0).Observations;
        both.Kept.Project([Of(Scrip, 5)], At, 0); var second = both.Kept.Project([Of(Scrip, 5)], At, 5000); check(first.Length == 10 && second.Length == 1 && first.Concat(second).Select(record => record.Id).Distinct().Count() == 11 && second[0].Id.Source == CharacterCurrencyProjector.Source, "Two records have one number.");
        // A message and a price table explain them like the other wallets.
        var changed = both.Kept.Project([Of(Scrip, 105)], At, 6000)[0]; check(Notice(changed, Scrip, 100).Matches(changed) && !Notice(changed, Scrip, 99).Matches(changed) && CauseLogContracts.AllowsQuantity(new(AssetNamespace.Item, Scrip), changed.Updates[0].Domain, Mine, changed.Id.Source, FlowCause.CurrencyObtained), "A currency cannot be explained.");
        check(ShopOffers.Read(1, [(4551, 1, false)], [new(6, 250, ShopOffers.SpecialCost, 0)], new Dictionary<uint, uint>()) is { Costs: [{ Asset.Id: Scrip, Count: 250 }] } && ShopOffers.Read(1, [(4551, 1, false)], [new(9, 250, ShopOffers.SpecialCost, 0)], new Dictionary<uint, uint>()) is null, "The price in scrips is not read.");
        // An item of that kind that lies in a bag stays a bag item.
        var bag = changed with { Id = changed.Id with { Source = CharacterInventoryProjector.Source }, Updates = [new(new("character", Mine.ContentId, 0), 1, false, true, [new(new(AssetNamespace.Item, Cluster), "Item", false, 2, 5)])], Flows = [] };
        check(Notice(bag, Cluster, 3).Matches(bag) && !Notice(bag, Cluster, 2).Matches(bag), "The same item in a bag cannot be explained.");
        Shown(check);
    }

    private static ItemNotice Notice(CaptureEnvelope of, uint id, long count) => new(new(of.Id.Session, CauseLogContracts.LogSource, 1), Guid.NewGuid(), FlowCause.CurrencyObtained, new(AssetNamespace.Item, id), false, [new(657, count)], null, 0, of.Id.ToString(), of.ObservedAt, of.MonotonicTicks);

    private static void Shown(Action<bool, string> check)
    {
        LedgerDomain Place(int container) => new("character", Mine.ContentId, container); Holding Row(int container, uint id, long quantity, DomainCoverage coverage) => new(Place(container), new(AssetNamespace.Item, id), "Item " + id, true, quantity, At, 1, coverage);
        var silver = Row(CharacterCurrencyProjector.WalletContainer(Silver), Silver, 120, DomainCoverage.Gap); var seals = Row(CharacterCurrencyProjector.WalletContainer(20), 20, 90, DomainCoverage.Gap);
        check(LedgerViews.LastSeen(silver) && !LedgerViews.LastSeen(silver with { Coverage = DomainCoverage.LastKnown }) && !LedgerViews.LastSeen(silver with { Coverage = DomainCoverage.Unverified }) && !LedgerViews.LastSeen(seals) && !LedgerViews.IsKept(Place(0)) && !LedgerViews.IsKept(new("retainer", Mine.ContentId, silver.Domain.Container)), "Something else counts as last seen.");
        var view = new DashboardSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1, [], [silver, seals], [], [new(silver.Domain, DomainCoverage.Gap, "", 1), new(seals.Domain, DomainCoverage.Gap, "", 1)], 0, 0, "", null, true);
        var rows = LedgerViews.Holdings(view); check(rows.Single(row => row.Asset.Id == Silver) is { KnownQuantity: 120 } && rows.Single(row => row.Asset.Id == 20).KnownQuantity is null, "The last seen amount is not shown.");
        var scope = CharacterCaptureScope.Build(Mine, view); var none = CharacterCaptureScope.Build(Mine, view with { Coverage = [], Holdings = [] });
        check(none.Supported == CharacterCaptureScope.Containers.Length && scope.Supported == none.Supported + 1 && scope.AdditionalRecorded == 0 && scope.Domains.Single(row => row.Domain == silver.Domain) is { Supported: true, Observation: ScopeObservation.Gap }, "A currency that was never seen counts as missing.");
    }
}
