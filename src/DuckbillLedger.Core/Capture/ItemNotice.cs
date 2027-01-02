using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Where the numbers of a game message about a currency are. Company: the message names a grand company instead of an item.</summary>
public readonly record struct CurrencyBinding(int Item, int Count, bool Company = false, bool Points = false);
public sealed record NoticePart(uint LogId, long Quantity);

/// <summary>One currency that a game message named and one record of its wallet with exactly that change, or one side of an exchange that has a currency on one side.
/// Wallets are saved apart from the bags, so each side of an exchange is proven by its own record. The messages do not tell for what a currency was given.</summary>
public sealed record ItemNotice(ObservationId Id, Guid Receipt, FlowCause Cause, AssetKey Asset, bool Outward, ImmutableArray<NoticePart> Parts, AssetKey? Other, long OtherQuantity,
    string Quantity, DateTimeOffset ObservedAt, long MonotonicTicks) : IReadEvidence
{
    public const string Contract = "item-notice/v1", Version = "quantity-item-notice/v1";
    public const int MaximumParts = 8;
    public const uint SealExchange = 1783;
    /// <summary>Names the points that one ticket of the weekly lottery took. The number of the ticket is not kept.</summary>
    public const uint WeeklyTicket = 4735;
    /// <summary>Who paid out the points of a lottery. The message about points never says for what they came. Zero: not known, or not a lottery.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] public uint Person { get; init; }
    AssetKey IReadEvidence.Explains => Asset;
    string IReadEvidence.Classification => Version;

    /// <summary>Messages that name a received currency. The others name every kind of item, and count here only for a currency.</summary>
    public static CurrencyBinding? Obtained(uint id) => id switch
    {
        657 or 3987 or 4413 or 5200 or 5202 or 5204 or 5244 or 5268 or 3599 or 3538 or 4592 or 4593 or 2164 or 2165 or 5247 or 5751 => new(1, 0),
        1300 => new(0, 1, Company: true), 4765 or 11598 => new(-1, 0, Points: true), WeeklyTicket => new(-1, 1, Points: true),
        750 or 1049 or 1232 => new(0, -1), 751 or 1050 or 1233 => new(0, 1), _ => null,
    };
    /// <summary>Read only here. Nothing else knows these messages.</summary>
    public static bool Only(uint id) => id == SealExchange || Obtained(id) is not null && CauseLogContracts.Cause(id) == FlowCause.Unspecified;
    /// <summary>Points that came, without a word about the reason.</summary>
    public static bool IsPoints(uint id) => id is 4765 or 11598;
    public static bool IsExchange(uint id) => id == SealExchange || CauseLogContracts.Cause(id) == FlowCause.ItemExchange;
    public static bool IsWallet(AssetKey asset) => asset is { Namespace: AssetNamespace.Item, IsHq: false, IsCollectable: false } && CharacterCurrencyProjector.IsWallet(asset.Id);
    public static AssetKey? Seals(uint company) => company is >= 1 and <= 3 ? new(AssetNamespace.Item, 19 + company) : null;

    public bool IsValid() => Id.IsValid && Id.Source == CauseLogContracts.LogSource && Receipt != Guid.Empty && MonotonicTicks >= 0 && Quantity is { Length: > 0 and <= 160 } &&
        Asset is { IsValid: true, Namespace: AssetNamespace.Item, Id: > 1 } && Parts is { IsDefaultOrEmpty: false, Length: <= MaximumParts } && Parts.All(part => part is { Quantity: > 0 and <= int.MaxValue }) &&
        (Cause == FlowCause.CurrencyObtained ? !Outward && Person == 0 && IsWallet(Asset) && Other is null && OtherQuantity == 0 && Parts.All(part => part.LogId != WeeklyTicket && Obtained(part.LogId) is not null) :
            ServicePrices.IsLottery(Cause) ? Asset == ServicePrices.Points && Other is null && OtherQuantity == 0 && (Outward ? Cause == FlowCause.WeeklyLottery && Person == 0 && Parts.All(part => part.LogId == WeeklyTicket) : Person > 0 && Parts.All(part => IsPoints(part.LogId))) :
            Cause == FlowCause.ItemExchange && Person == 0 && Other is { IsValid: true, Namespace: AssetNamespace.Item, Id: > 1 } other && other != Asset && OtherQuantity > 0 && (IsWallet(Asset) || IsWallet(other)) && Parts.All(part => IsExchange(part.LogId)));

    public bool Matches(CaptureEnvelope quantity) => IsValid() && quantity.Id.Session == Id.Session && quantity.Id.ToString() == Quantity && Change(quantity, Asset) == (Outward ? -1 : 1) * Parts.Sum(part => part.Quantity);

    /// <summary>What this record changed of one item or one wallet. Null: unclear.</summary>
    internal static long? Change(CaptureEnvelope quantity, AssetKey asset) => !IsWallet(asset) || quantity.Id.Source != CharacterCurrencyProjector.Source && KeptCurrencyContracts.IsSupported(asset.Id) ? MarketListing.Change(quantity, asset) :
        quantity.Id.Source == CharacterCurrencyProjector.Source && ReadEvidence.Changed(quantity) && MarketListing.Values(quantity, asset).ToArray() is [{ Value: { IsCurrency: true, Before: { } before } value } only] &&
        only.Domain == new LedgerDomain("character", quantity.Character.ContentId, CharacterCurrencyProjector.WalletContainer(asset.Id)) ? value.After - before : null;

    public CaptureEnvelope Original(CharacterKey character) => ReadEvidence.Save(this, character, Contract);

    public CaptureEnvelope Build(CaptureEnvelope quantity, ObservationId id)
    {
        if (!Matches(quantity)) throw new ArgumentException("The change is not the one of these messages.", nameof(quantity));
        var evidence = $"cause={Cause}; LogMessage={string.Join('+', Parts.Select(part => part.LogId))}{(Person > 0 ? $"; person={Person}; the character was talking to this person" : "")}; the named count equals this change; estimated, not a server transaction receipt";
        return new(quantity.Character, id, quantity.ObservedAt, quantity.MonotonicTicks, Version, evidence, [],
            [.. MarketListing.Values(quantity, Asset).OrderBy(row => row.Domain.ToString(), StringComparer.Ordinal).Select((row, i) => new FlowLeg(row.Domain, Asset, row.Value.Name, row.Value.IsCurrency,
                CauseLogContracts.Kind(Cause, Outward), Math.Abs(row.Value.After - row.Value.Before!.Value), Confidence.Estimated, true, evidence, row.Value.After < row.Value.Before, Receipt, i, Cause, quantity.Id.ToString(), Id.ToString()))]);
    }
}

/// <summary>Holds the messages about currencies until the record with exactly their count is there.</summary>
public sealed class ItemNoticeTracker(long ticksPerSecond)
{
    private sealed record Side(FlowCause Cause, AssetKey Asset, bool Outward, uint LogId, long Quantity, AssetKey? Other, long OtherQuantity, long Ticks, uint Person = 0);
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<Side> sides = [];
    private readonly List<CaptureEnvelope> open = [];

    public int Messages { get; private set; }
    public int Found { get; private set; }
    public void Reset() { sides.Clear(); open.Clear(); }

    /// <param name="lottery">The one lottery that the person pays out with whom the character is talking, if there is such a person.</param>
    public void Obtained(uint id, AssetKey asset, long quantity, long ticks, FlowCause? lottery = null, uint person = 0)
    {
        if (quantity <= 0) return;
        if (id == ItemNotice.WeeklyTicket) Add(new(FlowCause.WeeklyLottery, asset, true, id, quantity, null, 0, ticks));
        else if (lottery is { } cause && ServicePrices.IsLottery(cause) && person > 0 && ItemNotice.IsPoints(id)) Add(new(cause, asset, false, id, quantity, null, 0, ticks, person));
        else Add(new(FlowCause.CurrencyObtained, asset, false, id, quantity, null, 0, ticks));
    }

    /// <summary>Two sides, each with its own record.</summary>
    public void Exchanged(uint id, AssetKey given, long givenQuantity, AssetKey received, long receivedQuantity, long ticks)
    {
        if (givenQuantity <= 0 || receivedQuantity <= 0) return;
        Add(new(FlowCause.ItemExchange, given, true, id, givenQuantity, received, receivedQuantity, ticks)); Add(new(FlowCause.ItemExchange, received, false, id, receivedQuantity, given, givenQuantity, ticks)); Messages--;
    }

    private void Add(Side side) { Messages++; if (sides.Count < 128) sides.Add(side); }

    public void Changed(CaptureEnvelope quantity) { if (ReadEvidence.Changed(quantity) && open.Count < 64) open.Add(quantity); }

    public ImmutableArray<ItemNotice> Take(long ticks, Func<ObservationId> next)
    {
        var result = ImmutableArray.CreateBuilder<ItemNotice>();
        foreach (var quantity in open.ToArray())
        {
            foreach (var asset in sides.Select(side => side.Asset).Distinct().ToArray())
            {
                if (ItemNotice.Change(quantity, asset) is not { } change || change == 0 || Find(asset, change, quantity.MonotonicTicks) is not { } found) continue;
                var first = found[0]; var notice = new ItemNotice(next(), Guid.NewGuid(), first.Cause, asset, first.Outward, [.. found.Select(side => new NoticePart(side.LogId, side.Quantity))], first.Other, found.Sum(side => side.OtherQuantity),
                    quantity.Id.ToString(), quantity.ObservedAt, quantity.MonotonicTicks) { Person = first.Person };
                foreach (var side in found) sides.Remove(side);
                if (notice.Matches(quantity)) { result.Add(notice); Found++; }
            }
            if (ticks - quantity.MonotonicTicks > frequency * 5 / 4) open.Remove(quantity);
        }
        sides.RemoveAll(side => ticks - side.Ticks > 3 * frequency);
        return result.ToImmutable();
    }

    // Several messages can come before the wallet is read once. All of them together, or exactly one kind of them, must give the change.
    private Side[]? Find(AssetKey asset, long change, long at)
    {
        var near = sides.Where(side => side.Asset == asset && side.Outward == change < 0 && Math.Abs(side.Ticks - at) <= 3 * frequency / 2).OrderBy(side => side.Ticks).ToArray();
        var amount = Math.Abs(change);
        if (near.Length is > 0 and <= ItemNotice.MaximumParts && Same(near) && near.Sum(side => side.Quantity) == amount) return near;
        var single = near.Where(side => side.Quantity == amount).ToArray();
        return single.Length > 0 && Same(single) ? single[..1] : null;
    }
    private static bool Same(Side[] sides) => sides.All(side => side.Cause == sides[0].Cause && side.Other == sides[0].Other && side.Person == sides[0].Person);
}
