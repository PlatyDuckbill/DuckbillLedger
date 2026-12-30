using System.Collections.Immutable;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Inventory;

public enum RetainerPart { Bag, Crystal, Equipped }
public readonly record struct RetainerItem(RetainerPart Part, AssetKey Asset, long Quantity);

/// <summary>What one retainer had when it was last seen. No items are known before its inventory was opened once.</summary>
public sealed record RetainerStock(ulong Id, string Name, long Gil, DateTimeOffset GilAt, ImmutableArray<RetainerItem> Items, DateTimeOffset? ItemsAt)
{
    public const int MaximumItems = 512, MaximumName = 64;
    public bool IsValid => Id != 0 && Name is { Length: <= MaximumName } && Gil is >= 0 and <= uint.MaxValue && !Items.IsDefault && Items.Length <= MaximumItems &&
        (ItemsAt is not null || Items.IsEmpty) && Items.All(i => Enum.IsDefined(i.Part) && i.Asset.IsValid && i.Quantity > 0) &&
        Items.Select(i => (i.Part, i.Asset)).Distinct().Count() == Items.Length;
}

/// <summary>The retainers of one character. This is a last known state beside the ledger: it is never income, expense or a record.</summary>
public sealed record RetainerBook(ImmutableArray<RetainerStock> Retainers)
{
    public const int Maximum = 10;
    public static readonly AssetKey GilAsset = new(AssetNamespace.Item, 1);
    public static RetainerBook Empty { get; } = new([]);
    public RetainerSales Sales { get; init; } = RetainerSales.Empty;
    public bool IsValid => Sales.IsValid && !Retainers.IsDefault && Retainers.Length <= Maximum && Retainers.All(r => r is { IsValid: true }) &&
        Retainers.Select(r => r.Id).Distinct().Count() == Retainers.Length;
    public long Gil => Retainers.Sum(r => r.Gil);

    private readonly record struct Row(ulong Retainer, RetainerPart? Part, AssetKey Asset, long Quantity, DateTimeOffset At);

    public static LedgerDomain Place(ulong retainer, RetainerPart? part) => new("retainer", retainer, part switch
    { RetainerPart.Bag => 10000, RetainerPart.Crystal => 12001, RetainerPart.Equipped => 11000, _ => 12000 });

    /// <summary>Adds the retainers as further places. A place of the character that is not known keeps the total unknown.</summary>
    public ImmutableArray<AssetHoldingTotal> AddTo(ImmutableArray<AssetHoldingTotal> own)
    {
        if (own.IsDefault) own = [];
        if (Retainers.IsEmpty) return own;
        var places = Retainers.SelectMany(r => r.Items.Select(i => new Row(r.Id, i.Part, i.Asset, i.Quantity, r.ItemsAt!.Value))
            .Append(new(r.Id, null, GilAsset, r.Gil, r.GilAt))).ToLookup(row => row.Asset);
        ImmutableArray<Holding> At(AssetKey asset, string name, bool currency) => [.. places[asset].Select(row =>
            new Holding(Place(row.Retainer, row.Part), asset, name, currency, row.Quantity, row.At, 0, DomainCoverage.LastKnown))];
        var known = own.Select(row => row.Asset).ToHashSet();
        return [.. own.Select(row => At(row.Asset, row.Name, row.IsCurrency) is { IsEmpty: false } more ? row with
            { KnownQuantity = row.KnownQuantity + more.Sum(m => m.Quantity), Locations = row.Locations.AddRange(more) } : row)
            .Concat(places.Where(group => !known.Contains(group.Key)).Select(group =>
            {
                // Without a saved name the game's own name is shown; the number is only the last resort.
                var name = "Item " + group.Key.Id; var currency = group.Key == GilAsset || group.Any(row => row.Part == RetainerPart.Crystal);
                return new AssetHoldingTotal(group.Key, name, currency, group.Sum(row => row.Quantity), false, At(group.Key, name, currency));
            })).OrderByDescending(row => row.IsCurrency).ThenBy(row => LedgerKeys.Asset(row.Asset), StringComparer.Ordinal)];
    }
}

/// <summary>One line of the game's retainer list. Known: the game also has this retainer among those of the current character. Selling: how many items it has on the market.</summary>
public sealed record RetainerListEntry(ulong Id, string Name, long Gil, bool Known, int Selling = 0);
/// <summary>The open containers. OwnerMatches: they hold exactly what the game itself keeps for the selected retainer.</summary>
public sealed record RetainerView(ulong Selected, bool OwnerMatches, bool Open, long Gil, ImmutableArray<RetainerItem> Items);
/// <summary>List is default while the game has no complete list.</summary>
public sealed record RetainerReading(ImmutableArray<RetainerListEntry> List, RetainerView? View);

/// <summary>Turns reads at least one second apart into the last known state. The containers keep the previous retainer's
/// items for a moment after another one is selected, so they count only after they once matched the selected retainer,
/// and a value counts only when two reads agree.</summary>
public sealed class RetainerBookTracker
{
    private ImmutableArray<RetainerListEntry> list;
    private RetainerView? view;
    private ulong owner;
    private long listedAtOwner;
    private bool renewed, open;
    public RetainerBook Book { get; private set; } = RetainerBook.Empty;

    public void Load(RetainerBook book) { if (!book.IsValid) throw new ArgumentException("Invalid retainers."); Reset(); renewed = false; Book = book; }
    /// <summary>The retainer whose containers are proven to be open, or zero.</summary>
    public ulong Owner => owner;
    /// <summary>The current view is gone. What was seen stays.</summary>
    public void Reset() { list = default; view = null; owner = 0; open = false; }

    /// <summary>The sale that the last read showed, if there was one.</summary>
    public MarketAbsence? Sale { get; private set; }
    public void Told(long received) => Book = Book with { Sales = Book.Sales.Told(received) };
    public void Move(ulong retainer, long given) => Book = Book with { Sales = Book.Sales.Move(retainer, given) };

    public bool Observe(RetainerReading reading, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(reading); Sale = null;
        // The game asks for the list again at a bell, and has none until it arrives.
        if (reading.List.IsDefault) { Reset(); renewed = true; return false; }
        var sameList = !list.IsDefault && list.AsSpan().SequenceEqual(reading.List.AsSpan()); var next = reading.View;
        if (next is null || next.Selected != owner) { owner = 0; open = false; }
        if (owner == 0 && next is { OwnerMatches: true } && reading.List.FirstOrDefault(r => r.Id == next.Selected) is { Known: true } selected)
        { owner = next.Selected; listedAtOwner = selected.Gil; }
        var settled = next is not null && view is { } last && last.Selected == next.Selected && last.Gil == next.Gil && last.Items.AsSpan().SequenceEqual(next.Items.AsSpan());
        list = reading.List; view = next;
        if (!sameList || !list.Any(r => r.Known)) return false;

        var rows = new List<RetainerStock>();
        foreach (var entry in list)
        {
            var saved = Book.Retainers.FirstOrDefault(r => r.Id == entry.Id);
            if (!entry.Known) { if (saved is not null) rows.Add(saved); continue; }
            // While a retainer is open the list still has the gil from before a deposit or withdrawal.
            var opened = owner == entry.Id; var newer = opened && entry.Gil == listedAtOwner; long? gil = newer ? settled ? next!.Gil : null : entry.Gil;
            var row = saved ?? new(entry.Id, entry.Name, gil ?? entry.Gil, at, [], null);
            row = row with { Name = entry.Name };
            if (gil is { } amount && (amount != row.Gil || renewed)) row = row with { Gil = amount, GilAt = at };
            if (opened && settled && (row.ItemsAt is null || next!.Open && !open || !row.Items.AsSpan().SequenceEqual(next!.Items.AsSpan())))
                row = row with { Items = next!.Items, ItemsAt = at };
            rows.Add(row);
        }
        if (owner != 0 && settled) open = next!.Open;
        renewed = false;
        var (sales, sale) = Book.Sales.Observe(list, at);
        var book = new RetainerBook([.. rows]) { Sales = sales };
        if (!book.IsValid || book.Retainers.AsSpan().SequenceEqual(Book.Retainers.AsSpan()) && ReferenceEquals(sales, Book.Sales)) return false;
        Book = book; Sale = sale; return true;
    }
}
