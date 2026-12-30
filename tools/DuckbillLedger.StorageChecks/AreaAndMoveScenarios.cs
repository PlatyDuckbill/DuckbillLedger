using System.Collections.Immutable;
using System.Diagnostics;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

// Two things seen in real play: a teleport left no record of its price, and one job change
// filled the history with a row for every equipment place.
internal static class AreaAndMoveScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9961);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-10);
    private static readonly HistoryRange Range = new(At.AddDays(-1), At.AddDays(1));
    private static long Tick(double seconds) => (long)(seconds * Stopwatch.Frequency);
    private static ImmutableArray<CharacterBag> Bags(params InventoryValue[] first) => Enumerable.Range(0, 4)
        .Select(type => new CharacterBag(type, type == 0 && first.Length > 0 ? [.. first] : [default])).ToImmutableArray();
    private static CharacterInventoryProjector Projector(LedgerSession session)
    { var value = new CharacterInventoryProjector(2000); value.Begin(session); return value; }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        Crossing(check);
        await SavedCrossingAsync(Path.Combine(root, "area-change", "ledger.db"), check);
        await LogoutAsync(Path.Combine(root, "logout", "ledger.db"), check);
        Retry(check);
        await MovesAsync(Path.Combine(root, "own-moves", "ledger.db"), check);
        Console.WriteLine("Area change and own move checks passed.");
    }

    private static void Crossing(Action<bool, string> check)
    {
        CharacterInventoryProjector Ready(long gil)
        {
            var value = Projector(new(Guid.NewGuid(), Character)); value.Project(new(Bags(), gil), At, Tick(1));
            var lost = value.Invalidate(sameWallet: true);
            check(lost.Length == 4 && lost.All(d => d.Container < 4) && !value.NeedsGil && value.NeedsBags, "An area change lost the wallet or kept the bags.");
            check(value.Invalidate(sameWallet: true).IsEmpty, "A longer area change reported places again.");
            return value;
        }
        static DomainUpdate? Wallet(CharacterProjection p) => p.Observation?.Updates.SingleOrDefault(u => u.Domain.Container == 2000);

        var p = Ready(1000);
        var first = p.Project(new(Bags(), 700), At, Tick(10));
        check(Wallet(first) is null && first.Observation!.Updates.All(u => u.IsBaseline) && first.Gaps.IsEmpty, "The first amount after an area change was accepted at once.");
        check(p.Project(new(Bags(), 700), At, Tick(10.5)).Observation is null, "An amount was accepted before it was settled.");
        var settled = p.Project(new(Bags(), 700), At, Tick(11));
        check(Wallet(settled) is { IsBaseline: false, Epoch: 1, Values: [{ Before: 1000, After: 700 }] }, "The settled amount is not one change of the same wallet.");
        check(settled.Observation!.Flows is [{ Kind: FlowKind.Unknown, Confidence: Confidence.Unclassified, IsOutflow: true, Quantity: 300, Cause: FlowCause.Unspecified } flow] &&
            flow.Evidence.EndsWith(CharacterInventoryProjector.CrossingEvidence, StringComparison.Ordinal), "An area change invented a cause or lost its mark.");
        var later = p.Project(new(Bags(), 650), At, Tick(12)).Observation!;
        check(later.Flows.Single() is { Quantity: 50 } next && !next.Evidence.Contains("area change", StringComparison.Ordinal), "A later change was delayed or marked as an area change.");

        p = Ready(1000);
        check(Wallet(p.Project(new(Bags(), 1000), At, Tick(10))) is null && p.Project(new(Bags(), 900), At, Tick(10.2)).Observation!.Flows.Single().Quantity == 100,
            "An unchanged wallet recorded a change or delayed the next one.");

        p = Ready(1000);
        p.Project(new(Bags(), 0), At, Tick(10));
        check(p.Project(new(Bags(), 0), At, Tick(10.6)).Observation is null && p.Project(new(Bags(), 1000), At, Tick(10.9)).Observation is null &&
            p.Project(new(Bags(), 1000), At, Tick(14)).Observation is null, "A short wrong amount while loading became a change.");

        p = Ready(1000);
        p.Project(new(Bags(), 700), At, Tick(10)); p.Project(new(Bags(), 600), At, Tick(10.9));
        check(p.Project(new(Bags(), 600), At, Tick(11.2)).Observation is null && p.Project(new(Bags(), 600), At, Tick(11.9)).Observation!.Flows.Single().Quantity == 400,
            "The second of rest did not start again with a new amount.");

        p = Ready(1000);
        check(p.Project(new(Bags(), null), At, Tick(10)).Gaps.IsEmpty && p.Project(new(Bags(), null), At, Tick(39)).Gaps.IsEmpty && !p.NeedsGil, "A loading wallet became a gap at once.");
        check(p.Project(new(Bags(), null), At, Tick(40)).Gaps is [{ Container: 2000 }] && p.NeedsGil, "A missing wallet was never reported.");
        check(Wallet(p.Project(new(Bags(), 5000), At, Tick(50))) is { IsBaseline: true, Epoch: 2 }, "A wallet after a real gap became income.");

        p = Ready(1000);
        check(p.Invalidate() is [{ Container: 2000 }] && Wallet(p.Project(new(Bags(), 700), At, Tick(20))) is { IsBaseline: true }, "Stopping during an area change kept the old amount.");
        p = Ready(1000); p.Begin(new(Guid.NewGuid(), new(GameRegion.Korea, 9962)));
        check(p.Project(new(Bags(), 700), At, Tick(20)).Observation is { Flows.IsEmpty: true }, "Another character continued the previous wallet.");
        p = Projector(new(Guid.NewGuid(), Character));
        check(p.Invalidate(sameWallet: true).IsEmpty && Wallet(p.Project(new(Bags(), 700), At, Tick(20))) is { IsBaseline: true }, "An unread wallet was kept over an area change.");
    }

    // An ordinary logout is a gap in the records. Nothing is missing when the same gil is read afterwards.
    private static async Task LogoutAsync(string path, Action<bool, string> check)
    {
        async Task PlayAsync(int hour, params long[] gil)
        {
            var session = new LedgerSession(Guid.NewGuid(), Character); await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
            var p = Projector(session); var at = At.AddHours(-20 + hour);
            for (var i = 0; i < gil.Length; i++)
                check(p.Project(new(Bags(), gil[i]), at.AddMinutes(i), Tick(1 + i)).Observation is { } saved && writer.TryEnqueue(saved) == AdmissionResult.Accepted, "Logout fixture admission failed.");
            await writer.FlushAsync();
            check(writer.ReportGap(session, p.Invalidate(), "logout") == AdmissionResult.Accepted, "Logout gap rejected."); await writer.FlushAsync();
        }
        Task<MoneyFlowSnapshot> ReadAsync(HistoryRange? range = null, long? fence = null) => new LedgerReader(path, Character, LedgerPurpose.Offline).MoneyFlowAsync(range ?? Range, fence);
        await PlayAsync(0, 1000, 1200);
        var first = await ReadAsync(); check(first is { GapRecords: 1, SettledGaps: 1, OpenGaps: 0, ObservedNet: 200 }, "A logout without a later login is called missing. " + first);
        await PlayAsync(2, 1200, 900);
        var same = await ReadAsync(); check(same is { GapRecords: 2, SettledGaps: 2, OpenGaps: 0 } && !MoneyComparison.Incomplete(same) && same.Records().Gaps is not null, "An ordinary logout is called missing, or its record is gone. " + same);
        await PlayAsync(4, 5000); await PlayAsync(6, 5000);
        var changed = await ReadAsync(); check(changed is { GapRecords: 4, SettledGaps: 3, OpenGaps: 1 } && MoneyComparison.Incomplete(changed), "Gil that changed while nothing was recorded is not reported. " + changed);
        // The answer belongs to the chosen moment and period. The amounts beside a gap may be outside the period.
        check(await ReadAsync(fence: same.Fence) is { GapRecords: 2, OpenGaps: 0 }, "A later record changed an older snapshot.");
        check(await ReadAsync(new(At.AddDays(-1), At.AddHours(-19))) is { ObservedNet: 200 } early && early.OpenGaps == 0, "A period that ends at a logout is called incomplete.");
        // A ledger that begins with a gap has nothing to compare it with.
        var other = Path.Combine(Path.GetDirectoryName(path)!, "start.db"); var begin = new LedgerSession(Guid.NewGuid(), Character);
        await using (var writer = await LedgerWorkspace.OpenAsync(other, begin, LedgerPurpose.Offline)) { writer.ReportGap(begin, [new("character", Character.ContentId, 2000)], "unavailable"); await writer.FlushAsync(); }
        check(await new LedgerReader(other, Character, LedgerPurpose.Offline).MoneyFlowAsync(Range) is { GapRecords: 1, SettledGaps: 0, OpenGaps: 1 }, "A gap without an earlier amount was settled.");
    }

    private static void Retry(Action<bool, string> check)
    {
        var retry = new EquipmentReadRetry(); var worn = new CharacterBag(1000, [default]);
        CharacterInventoryFrame Frame(bool equipped, int armoury) => new(Bags(), 1, Equipped: equipped ? worn : null,
            Armoury: armoury == 0 ? default : [.. CharacterArmouryProjector.Containers.Take(armoury).Select(type => new CharacterBag(type, [default]))]);
        check(!retry.ShouldRetry(Frame(false, 0), false, 0, Tick(1)) && !retry.ShouldRetry(Frame(true, 12), true, 12, Tick(1)), "A first or a complete read was repeated.");
        check(retry.ShouldRetry(Frame(false, 12), true, 12, Tick(2)) && retry.ShouldRetry(Frame(false, 12), true, 12, Tick(2.9)) && !retry.ShouldRetry(Frame(false, 12), true, 12, Tick(3)), "Missing worn equipment was not read again for one second.");
        check(!retry.ShouldRetry(Frame(false, 12), false, 12, Tick(3.1)) && !retry.ShouldRetry(Frame(true, 12), true, 12, Tick(4)), "A reported gap was repeated.");
        check(retry.ShouldRetry(Frame(true, 11), true, 12, Tick(5)) && !retry.ShouldRetry(Frame(true, 12), true, 12, Tick(5.1)) && retry.ShouldRetry(Frame(true, 0), true, 12, Tick(9)), "A missing armoury place was not read again.");
        retry.Reset(); check(retry.ShouldRetry(Frame(true, 0), true, 12, Tick(20)), "Another area did not start a new second.");
    }

    private static async Task SavedCrossingAsync(string path, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character); var potion = new AssetKey(AssetNamespace.Item, 4551);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        void Save(CharacterProjection value) { if (writer.TryEnqueue(value.Observation!) != AdmissionResult.Accepted) throw new InvalidOperationException("Area fixture admission failed."); }
        var p = Projector(session);
        Save(p.Project(new(Bags(new InventoryValue(potion, 5)), 1000), At, Tick(1))); await writer.FlushAsync();
        // The bags and the settled wallet arrive in one observation, as after a slow area change.
        check(writer.ReportGap(session, p.Invalidate(sameWallet: true), "area transition") == AdmissionResult.Accepted, "Area gap rejected.");
        p.Project(new(null, 700), At.AddSeconds(20), Tick(20));
        Save(p.Project(new(Bags(new InventoryValue(potion, 9)), 700), At.AddSeconds(21), Tick(21)));
        await writer.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var money = await reader.MoneyFlowAsync(Range);
        check(money is { LastBalance: 700, UnresolvedIn: 0, UnresolvedOut: 300, ObservedNet: -300 } && money.Income(true) == 0 && money.Expense(true) == 0, "The price of an area change is missing from the unexplained amount, or became an expense.");
        check(money is { BaselineValues: 1, GapRecords: 0, UnprovenQuantityValues: 0, UnappliedValues: 0 }, "The wallet of the same character still has a gap.");
        var all = await reader.ActivitiesAsync(new(Range));
        var row = all.Items.Single(a => a.Amounts.Any(x => x.Asset.Id == 1 && x.Change == -300));
        check(!row.MovedOnly && !row.HasGap && row.Cause == FlowCause.Unspecified && row.Amounts.Single(x => x.Asset == potion) is { Change: null }, "The saved area change is hidden, or bags read again became a gain.");
        var unknown = await reader.ActivitiesAsync(money.UnresolvedHistory());
        check(unknown.Items is [{ UnresolvedAmount: { Increase: 0, Decrease: 300 } }] && unknown.Items[0].RootCommit == row.RootCommit, "The unexplained list does not have the area change.");
        var dashboard = await reader.DashboardAsync(new(Range));
        check(dashboard.Coverage.All(c => c.Coverage == DomainCoverage.LastKnown) && dashboard.UnverifiedUpdates == 0 && dashboard.Totals.IsEmpty, "The writer refused the settled wallet.");
    }

    private static async Task MovesAsync(string path, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character); var body = Projector(session);
        var armoury = new CharacterArmouryProjector(); armoury.Begin(session);
        static AssetKey Gear(int job, int place) => new(AssetNamespace.Item, (uint)(10_000 + job * 100 + place));
        // Thirteen worn pieces; the pieces of the other job are in their armoury places. Rings share one place.
        int[] places = [3500, 3200, 3201, 3202, 3203, 3205, 3206, 3207, 3208, 3209, 3300, 3300, 3400];
        CharacterBag Worn(int job) => new(1000, [.. places.Select((_, i) => new InventoryValue(Gear(job, i), 1)), default]);
        ImmutableArray<CharacterBag> Stored(int job, params (int Place, AssetKey Asset)[] more) => CharacterArmouryProjector.Containers.Select(type => new CharacterBag(type,
            [.. places.Select((place, i) => place == type ? new InventoryValue(Gear(job, i), 1) : default), .. more.Where(m => m.Place == type).Select(m => new InventoryValue(m.Asset, 1))])).ToImmutableArray();
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline); var step = 0; var counts = new List<int>();
        var retry = new EquipmentReadRetry();
        async Task Read(ImmutableArray<CharacterBag> bags, int worn, ImmutableArray<CharacterBag> stored, long gil = 1000, int unreadable = 0)
        {
            // In the middle of a job change the worn equipment cannot be read, while the armoury has already changed.
            for (var i = 0; i < unreadable; i++)
                if (!retry.ShouldRetry(new(bags, gil, Armoury: stored), !body.NeedsEquipped, armoury.ObservedContainers, Tick(step * 10 + 5 + i * .1))) throw new InvalidOperationException("An incomplete read was used.");
            if (retry.ShouldRetry(new(bags, gil, Equipped: Worn(worn), Armoury: stored), !body.NeedsEquipped, armoury.ObservedContainers, Tick(step * 10 + 6))) throw new InvalidOperationException("A complete read was repeated.");
            var at = At.AddSeconds(++step * 10); var mono = Tick(step * 10); var before = writer.Status.Accepted;
            if (body.Project(new(bags, gil, Equipped: Worn(worn)), at, mono).Observation is { } value) writer.TryEnqueue(value);
            foreach (var part in armoury.Project(stored, at, mono).Observations) writer.TryEnqueue(part);
            counts.Add((int)(writer.Status.Accepted - before)); await writer.FlushAsync();
        }
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        async Task<LedgerActivity[]> Rows(int at, HistoryFilter? filter = null) => (await reader.ActivitiesAsync(filter ?? new(Range))).Items.Where(a => a.ObservedAt == At.AddSeconds(at * 10)).ToArray();
        var sword = new AssetKey(AssetNamespace.Item, 20_001); var potion = new AssetKey(AssetNamespace.Item, 4551);
        InventoryValue One(AssetKey asset) => new(asset, 1);

        await Read(Bags(One(sword)), 1, Stored(2));
        check((await Rows(1)).All(r => !r.MovedOnly), "Starting quantities were called a move.");
        await Read(Bags(One(sword)), 2, Stored(1));
        var swap = await Rows(2);
        check(counts[1] == 13 && swap.Length == 13 && swap.All(r => r.MovedOnly), "A job change is not recognised as a move.");
        check(swap.Max(r => r.Amounts.Count(a => a.Change is not (null or 0))) == 26, "The original quantities of a move were changed.");
        await Read(Bags(), 2, Stored(1, (3500, sword)));
        check(await Rows(3) is { Length: 2 } put && put.All(r => r.MovedOnly), "Equipment put into the armoury is not a move.");
        await Read(Bags(One(potion)), 1, Stored(2, (3500, sword)));
        var mixed = await Rows(4);
        check(mixed.Length == 13 && mixed.Count(r => !r.MovedOnly) == 1 && mixed.Single(r => !r.MovedOnly).Amounts.Any(a => a.Asset == potion && a.Change == 1), "A new item was hidden by a job change in the same read.");
        await Read(Bags(One(potion)), 1, Stored(2));
        check((await Rows(5)).Single() is { MovedOnly: false } gone && gone.Amounts.Single(a => a.Change != 0).Change == -1, "Equipment that really left was called a move.");
        await Read(Bags(One(potion)), 2, Stored(1), 900);
        check((await Rows(6)).Count(r => !r.MovedOnly) == 1 && (await Rows(6)).Single(r => !r.MovedOnly).Amounts.Any(a => a.Asset.Id == 1 && a.Change == -100), "A payment was hidden by a job change in the same read.");
        // The same two halves at different times are not one read, even close together.
        await Read(Bags(One(potion), One(sword)), 2, Stored(1), 900); await Read(Bags(One(potion)), 2, Stored(1), 900); await Read(Bags(One(potion)), 2, Stored(1, (3500, sword)), 900);
        check((await Rows(8)).All(r => !r.MovedOnly) && (await Rows(9)).All(r => !r.MovedOnly), "Two separate reads were joined into a move.");
        await Read(Bags(One(potion)), 1, Stored(2, (3500, sword)), 900, unreadable: 3);
        check(await Rows(10) is { Length: 13 } late && late.All(r => r.MovedOnly), "A job change that was read in the middle is listed as changes.");
        // An older snapshot, or a filter on one piece, gives the same answer from the saved originals.
        var piece = await Rows(2, new(Range, ItemId: Gear(1, 3).Id));
        check(piece.Length == 2 && piece.All(r => r.MovedOnly), "A search for one piece changed what a move is.");
        var half = await reader.ActivitiesAsync(new(Range), fence: swap.Min(r => r.RootCommit));
        check(half.Items.First(r => r.RootCommit == swap.Min(x => x.RootCommit)) is { MovedOnly: false }, "A half-saved read was already called a move.");
        check((await reader.DashboardAsync(new(Range))).Totals.IsEmpty, "Moves reached the totals.");
    }
}
