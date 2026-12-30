using System.Collections.Immutable;
using DuckbillLedger.Core.Capture;

namespace DuckbillLedger.Core.Inventory;

/// <summary>One line of the retainer list as it was last seen. Moved: gil that the character gave since then, less what it took.</summary>
public sealed record RetainerSeen(ulong Id, long Gil, int Selling, long Moved, DateTimeOffset At)
{
    public bool IsValid => Id != 0 && Gil is >= 0 and <= uint.MaxValue && Selling is >= 0 and <= byte.MaxValue && Math.Abs(Moved) <= uint.MaxValue;
}

/// <summary>Finds sales that no notification told about. Notified gil that no list has shown yet waits here, so it never counts twice.</summary>
public sealed record RetainerSales(ImmutableArray<RetainerSeen> Seen, long Notified, int Notifications)
{
    public static RetainerSales Empty { get; } = new([], 0, 0);
    public bool IsValid => !Seen.IsDefault && Seen.Length <= RetainerBook.Maximum && Seen.All(r => r is { IsValid: true }) && Seen.Select(r => r.Id).Distinct().Count() == Seen.Length &&
        Notified >= 0 && Notifications >= 0 && (Notified == 0) == (Notifications == 0);

    public RetainerSales Told(long received) => received > 0 ? this with { Notified = checked(Notified + received), Notifications = Notifications + 1 } : this;
    public RetainerSales Move(ulong retainer, long given) => this with { Seen = [.. Seen.Select(r => r.Id == retainer ? r with { Moved = r.Moved + given } : r)] };

    /// <param name="list">A complete list that was read twice with the same values.</param>
    public (RetainerSales Next, MarketAbsence? Sale) Observe(ImmutableArray<RetainerListEntry> list, DateTimeOffset at)
    {
        long gained = 0, sale = 0; var sold = 0; var since = at; var changed = false; var rows = new List<RetainerSeen>();
        foreach (var entry in list)
        {
            var old = Seen.FirstOrDefault(r => r.Id == entry.Id);
            if (!entry.Known) { if (old is not null) rows.Add(old); continue; }
            if (old is null) { rows.Add(new(entry.Id, entry.Gil, entry.Selling, 0, at)); changed = true; continue; }
            // The list keeps its old gil while a retainer is open. A deposit is settled only when the gil of the list changes.
            if (entry.Gil == old.Gil) { if (entry.Selling != old.Selling) { old = old with { Selling = entry.Selling, At = at }; changed = true; } rows.Add(old); continue; }
            var more = entry.Gil - old.Gil - old.Moved; changed = true;
            if (more > 0)
            {
                gained += more;
                // Only a sale takes a listed item away and pays for it. More gil alone may be a deposit that was not seen.
                if (entry.Selling < old.Selling) { sale += more; sold += old.Selling - entry.Selling; if (old.At < since) since = old.At; }
            }
            rows.Add(new(entry.Id, entry.Gil, entry.Selling, 0, at));
        }
        changed |= rows.Count != Seen.Length;
        if (!changed) return (this, null);
        var told = Math.Min(Notified, gained); var all = told == Notified; var counted = all ? Notifications : told == 0 ? 0 : Math.Min(Notifications - 1, sold);
        var next = new RetainerSales([.. rows], Notified - told, all ? 0 : Math.Max(1, Notifications - counted));
        var left = new MarketAbsence(Math.Min(sale, gained - told), sold - counted, since);
        return (next, left.IsValid() ? left : null);
    }
}
