using System.Collections.Immutable;
using DuckbillLedger.Core.Capture;

internal static class BozjaChecks
{
    public static void Run(Action<bool, string> check)
    {
        var at = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero); (int, int)[] none = [];
        // The game may give the number of the action or its row in the list. Both mean the same action.
        var known = new Dictionary<uint, uint> { [20701] = 20701, [20702] = 20702, [20703] = 20703, [1] = 20701, [2] = 20702, [3] = 20703 };
        check(BozjaNotes.List([(20702, 3), (20701, 1)], known).SequenceEqual([new(20701, 1), new(20702, 3)]) && BozjaNotes.List([(2, 3), (1, 1)], known).SequenceEqual(BozjaNotes.List([(20702, 3), (20701, 1)], known)), "The list of the cache is not read by both numbers.");
        check(BozjaNotes.List([(0, 0), (20701, 1), (20703, 0), (999, 5), (-5, 2)], known).SequenceEqual([new(20701, 1)]), "A place for something else or an empty one spoils the list.");
        check(BozjaNotes.List(none, known).IsDefault && BozjaNotes.List([(20701, 0), (999, 1)], known).IsDefault && BozjaNotes.List([(20701, -1)], known).IsDefault && BozjaNotes.List([(20701, 10000)], known).IsDefault && BozjaNotes.List([(20701, 1), (1, 2)], known).IsDefault && BozjaNotes.List([(20701, 2), (1, 2)], known).Length == 1, "A list without lost actions or with impossible amounts was accepted.");
        check(BozjaNotes.Places([0, 2, 2, 1, 0, 2], known).SequenceEqual([new(20701, 1), new(20702, 3)]) && BozjaNotes.Places([0, 0], known) is { IsDefault: false, IsEmpty: true } && BozjaNotes.Places([1, 77], known).IsDefault, "The carried ones are not counted.");

        ImmutableArray<LostCount> some = [new(20701, 1)], more = [new(20701, 2)], empty = [];
        static BozjaReading Read(uint? mettle, ImmutableArray<LostCount> stored = default, ImmutableArray<LostCount> carried = default, bool open = false, bool listed = false) => new(mettle, 500, stored, carried, open, listed);
        var track = new BozjaTracker(); track.Begin();
        check(!track.Observe(Read(100), at) && track.Notes == BozjaNotes.Empty && track.Observe(Read(100), at.AddSeconds(1)) && track.Notes is { Mettle: 100, Needed: 500, FindsAt: null } && track.Notes.MettleAt == at.AddSeconds(1) && !track.Observe(Read(100), at.AddSeconds(2)), "One read was enough, or the same value is saved again.");
        track.Observe(Read(150, carried: some), at.AddSeconds(3)); check(track.Observe(Read(150, carried: some), at.AddSeconds(4)) && track.Notes is { Mettle: 150, StoredAt: null, Kinds: 1 } && track.Notes.Carried.SequenceEqual(some) && track.Notes.CarriedAt == at.AddSeconds(4) && track.Notes.IsValid, "The carried ones need the window of the cache.");
        // The list is taken whether or not the game says that its window is open.
        track.Observe(Read(150, more, some), at.AddSeconds(5)); check(track.Observe(Read(150, more, some), at.AddSeconds(6)) && track.Notes.Stored.SequenceEqual(more) && track.Notes.StoredAt == at.AddSeconds(6) && track.Notes.Kinds == 1, "The cache is not read.");
        track.Observe(Read(150, carried: some), at.AddSeconds(7)); check(!track.Observe(Read(150, carried: some), at.AddSeconds(8)) && track.Notes.Stored.SequenceEqual(more), "A list that is gone emptied the notes.");
        track.Observe(Read(150, more, empty), at.AddSeconds(9)); check(track.Observe(Read(150, more, empty), at.AddSeconds(10)) && track.Notes.Carried.IsEmpty && track.Notes.CarriedAt == at.AddSeconds(10) && track.Notes.IsValid, "The last carried one does not leave.");
        // A later visit: an old list keeps its time until the window is open.
        track.Reset(); var later = at.AddHours(1); track.Observe(Read(150, more, empty), later); track.Observe(Read(150, more, empty), later.AddSeconds(1)); check(track.Notes.MettleAt == later.AddSeconds(1) && track.Notes.CarriedAt == later.AddSeconds(1) && track.Notes.StoredAt == at.AddSeconds(6), "An old list got a new time.");
        check(track.Observe(Read(150, more, empty, true), later.AddSeconds(2)) && track.Notes.StoredAt == later.AddSeconds(2) && !track.Observe(Read(150, more, empty, true), later.AddSeconds(3)) && track.Notes.LastAt == later.AddSeconds(2), "The open window does not renew the time.");
        // Another character: the list of the one before is not theirs, and neither are the carried ones from the same window.
        track.Begin(); track.Observe(Read(150, more, some, listed: true), at); check(track.Observe(Read(150, more, some, listed: true), at) && track.Notes is { Mettle: 150, FindsAt: null }, "The list of another character was believed.");
        track.Observe(Read(20, some, more, listed: true), at); check(track.Observe(Read(20, some, more, listed: true), at) && track.Notes is { Mettle: 20 } && track.Notes.Stored.SequenceEqual(some) && track.Notes.Carried.SequenceEqual(more), "The own values stayed out.");
        check(!(BozjaNotes.Empty with { Mettle = 5 }).IsValid && !(BozjaNotes.Empty with { Stored = some }).IsValid && !(BozjaNotes.Empty with { Carried = [new(1, 0)], CarriedAt = at }).IsValid && BozjaNotes.Empty.IsValid && BozjaReading.None.IsNone && !Read(null, carried: empty).IsNone, "Impossible notes are valid.");

        var usual = CurrencyGroups.All.Select(group => group.Kind).ToArray();
        check(CurrencyLayout.Order("").Select(group => group.Kind).SequenceEqual(usual) && CurrencyLayout.Order("Tribes,Bozja").Select(group => group.Kind).SequenceEqual([CurrencyGroupKind.Tribes, CurrencyGroupKind.Bozja, .. usual.Where(kind => kind is not (CurrencyGroupKind.Tribes or CurrencyGroupKind.Bozja))]), "A group is lost or doubled by the saved order.");
        check(CurrencyLayout.Parse("Bozja,3,nothing,,Bozja,bozja, Tribes").SequenceEqual([CurrencyGroupKind.Bozja]) && CurrencyLayout.Parse(null).IsEmpty && CurrencyLayout.IsValid("") && CurrencyLayout.IsValid("Bozja,Tribes") && !CurrencyLayout.IsValid("Bozja,Bozja") && !CurrencyLayout.IsValid("x") && !CurrencyLayout.IsValid(null) && CurrencyLayout.Format(usual).Length <= CurrencyLayout.Longest, "A damaged order is taken as it is.");
        check(CurrencyLayout.Move(usual, usual[1], -1).StartsWith($"{usual[1]},{usual[0]},{usual[2]}") && CurrencyLayout.Move(usual, usual[0], -1) == CurrencyLayout.Format(usual) && CurrencyLayout.Move(usual, usual[^1], 1) == CurrencyLayout.Format(usual) && CurrencyLayout.Parse(CurrencyLayout.Move(usual, usual[0], 5))[5] == usual[0], "A group moves to another place.");
        check(CurrencyLayout.Toggle("", CurrencyGroupKind.Pvp) == "Pvp" && CurrencyLayout.Toggle("Pvp,Tribes", CurrencyGroupKind.Pvp) == "Tribes", "Hiding is not turned around.");
        var every = ""; foreach (var item in CurrencyGroups.All.SelectMany(group => group.Items).Select(CurrencyLayout.Item).Append(CurrencyLayout.Mettle).Append(CurrencyLayout.Finds)) every = CurrencyLayout.ToggleItem(every, item);
        check(CurrencyLayout.IsValidItems(every) && CurrencyLayout.ParseItems(every).Length == CurrencyGroups.All.Sum(group => group.Items.Length) + 2 && CurrencyLayout.ToggleItem("28,Finds", "28") == "Finds", "Not every line can be hidden.");
        check(CurrencyLayout.ParseItems("28,028,5,x,28,Finds").SequenceEqual(["28", "Finds"]) && !CurrencyLayout.IsValidItems("5") && !CurrencyLayout.IsValidItems(null) && CurrencyLayout.IsValidItems(""), "A damaged list of hidden lines is taken as it is.");
    }
}
