using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>The game's own notification that a listed item was sold. Received is what the retainer got after the fee.
/// Listed is the number that the notification calls the price; whether it is for one or for all is not known.</summary>
public sealed record MarketSale(uint LogId, uint Town, AssetKey Asset, long Quantity, long Listed, long Received)
{
    public bool IsValid() => LogId is MarketSales.Several or MarketSales.One && Asset is { IsValid: true, Namespace: AssetNamespace.Item, IsCollectable: false, Id: > 1 } &&
        Quantity is > 0 and <= 999_999 && (LogId == MarketSales.Several || Quantity == 1) && Listed is > 0 and <= int.MaxValue && Received is > 0 and <= int.MaxValue && Received <= Listed * Quantity;
}

/// <summary>Retainers had more gil than when they were last seen, and fewer listed items.
/// Known deposits, withdrawals and sale notifications are already taken off.</summary>
public sealed record MarketAbsence(long Received, int Sold, DateTimeOffset Since)
{
    public bool IsValid() => Received is > 0 and <= 10L * RetainerGilMove.MaximumGil && Sold is > 0 and <= 200;
}

/// <summary>Sales pay the retainers and not the wallet. They are saved as income in a place of their own,
/// so no balance of the wallet is touched. Taking that gil from a retainer later is a move and not income again.</summary>
public static class MarketSales
{
    public const string Source = "retainer-market/v1", SaleVersion = "market-sale-log/v1", AbsenceVersion = "market-absence/v1";
    public const uint Several = 745, One = 748;
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);

    /// <summary>All retainers of one character together. A sale notification does not say which one was paid.
    /// The container number is that of the wallet, so that readers can find both places of one character.</summary>
    public static LedgerDomain Place(CharacterKey character) => new("personal", character.ContentId, 2000);

    public static CaptureEnvelope Build(MarketSale sale, CharacterKey character, ObservationId id, DateTimeOffset at, long ticks)
    {
        if (!sale.IsValid()) throw new ArgumentException("Invalid sale.", nameof(sale));
        const string evidence = "sale notification of the game; amount after the fee; estimated, the retainer was not read";
        return Envelope(character, id, at, ticks, SaleVersion, JsonSerializer.Serialize(sale),
            [Leg(character, Gil, sale.Received, false, FlowCause.MarketSale, evidence), Leg(character, sale.Asset, sale.Quantity, true, FlowCause.MarketSale, evidence)]);
    }

    public static CaptureEnvelope Build(MarketAbsence absence, CharacterKey character, ObservationId id, DateTimeOffset at, long ticks)
    {
        if (!absence.IsValid()) throw new ArgumentException("Invalid absence.", nameof(absence));
        return Envelope(character, id, at, ticks, AbsenceVersion, JsonSerializer.Serialize(absence),
            [Leg(character, Gil, absence.Received, false, FlowCause.MarketSaleAway, "more retainer gil and fewer listed items than when last seen; known moves and notifications taken off; estimated")]);
    }

    public static MarketSale? ReadSale(CaptureEnvelope? e) => Read<MarketSale>(e, SaleVersion) is { } sale && sale.IsValid() ? sale : null;
    public static MarketAbsence? ReadAbsence(CaptureEnvelope? e) => Read<MarketAbsence>(e, AbsenceVersion) is { } absence && absence.IsValid() ? absence : null;

    /// <summary>The flows are exactly those that the evidence gives.</summary>
    public static bool Proven(CaptureEnvelope e)
    {
        var again = ReadSale(e) is { } sale ? Build(sale, e.Character, e.Id, e.ObservedAt, e.MonotonicTicks) :
            ReadAbsence(e) is { } absence ? Build(absence, e.Character, e.Id, e.ObservedAt, e.MonotonicTicks) : null;
        return again is not null && e.Equipment is null && e.Updates.IsEmpty && e.Flows.AsSpan().SequenceEqual(again.Flows.AsSpan());
    }

    private static T? Read<T>(CaptureEnvelope? e, string version) where T : class
    {
        if (e is null || e.Id.Source != Source || e.ContractVersion != version) return null;
        try { return JsonSerializer.Deserialize<T>(e.Evidence); } catch (JsonException) { return null; }
    }

    private static CaptureEnvelope Envelope(CharacterKey character, ObservationId id, DateTimeOffset at, long ticks, string version, string evidence, ImmutableArray<FlowLeg> flows) =>
        id.Source == Source ? new(character, id, at, ticks, version, evidence, [], flows) : throw new ArgumentException("Wrong source.", nameof(id));

    private static FlowLeg Leg(CharacterKey character, AssetKey asset, long quantity, bool outward, FlowCause cause, string evidence) =>
        new(Place(character), asset, "Item " + asset.Id.ToString(CultureInfo.InvariantCulture), CauseLogContracts.IsCurrency(asset), outward ? FlowKind.Expenditure : FlowKind.Acquisition,
            quantity, Confidence.Estimated, true, evidence, outward, Cause: cause);
}
