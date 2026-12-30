using System.Text.Json;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>A saved original that explains one asset of one quantity record by other numbers the game showed at the same time.
/// It is kept and linked like a saved game notification, but it is not one, and never a server receipt.</summary>
public interface IReadEvidence
{
    ObservationId Id { get; }
    Guid Receipt { get; }
    DateTimeOffset ObservedAt { get; }
    long MonotonicTicks { get; }
    AssetKey Explains { get; }
    /// <summary>The contract of the classification that this original can give.</summary>
    string Classification { get; }
    bool IsValid();
    bool Matches(CaptureEnvelope quantity);
    CaptureEnvelope Original(CharacterKey character);
    CaptureEnvelope Build(CaptureEnvelope quantity, ObservationId id);
}

/// <summary>How far each kind got since the plugin started. Counts only, for the report the user can copy.</summary>
public readonly record struct ExplainedCounts(int TeleportCasts, int TeleportArrivals, int Teleports, int RepairTotals, int RepairNotices, int Repairs, int MarketChanges, int Listings, string? RepairSteps = null, string? DutySteps = null)
{
    /// <summary>Items whose count changed in the open retainer or saddlebag, and how many of them explained an own record.</summary>
    public (int RetainerChanges, int RetainerItems, int SaddlebagChanges, int SaddlebagItems) Moves { get; init; }
    /// <summary>Messages about currencies, and how many records they explained.</summary>
    public (int Messages, int Explained) Currencies { get; init; }
    /// <summary>Completed quests, and how many of them had exactly their gil reward beside them.</summary>
    public (int Completed, int Named) Quests { get; init; }
    /// <summary>Lines of the price tables, exchanges that fit one of them, and used items that taught something.</summary>
    public (int Offers, int Found, int Learned) Trades { get; init; }
}

public static class ReadEvidence
{
    public static bool IsOriginal(string contract) => contract is RetainerGilMove.Contract or GilPayment.Contract or MarketListing.Contract or ItemMove.Contract or ItemNotice.Contract or ShopTrade.Contract or ItemLearned.Contract;
    public static bool IsClassification(string contract) => contract is RetainerGilMove.Version or GilPayment.Version or MarketListing.Version or ItemMove.Version or ItemNotice.Version or ShopTrade.Version or ItemLearned.Version;

    /// <summary>Null: not an unchanged original of a known kind.</summary>
    public static IReadEvidence? Read(CaptureEnvelope? original) => original?.ContractVersion switch
    {
        RetainerGilMove.Contract => RetainerGilMove.Read(original), GilPayment.Contract => Read<GilPayment>(original, GilPayment.Contract),
        MarketListing.Contract => Read<MarketListing>(original, MarketListing.Contract),
        ItemMove.Contract => Read<ItemMove>(original, ItemMove.Contract), ItemNotice.Contract => Read<ItemNotice>(original, ItemNotice.Contract),
        ShopTrade.Contract => Read<ShopTrade>(original, ShopTrade.Contract), ItemLearned.Contract => Read<ItemLearned>(original, ItemLearned.Contract), _ => null,
    };

    internal static T? Read<T>(CaptureEnvelope? original, string contract) where T : class, IReadEvidence
    {
        if (original is not { Equipment: null } || original.ContractVersion != contract || !original.IsValid || !original.Updates.IsEmpty || !original.Flows.IsEmpty) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(original.Evidence) is { } value && value.IsValid() && value.Id == original.Id &&
                value.ObservedAt == original.ObservedAt && value.MonotonicTicks == original.MonotonicTicks ? value : null;
        }
        catch (JsonException) { return null; }
    }

    internal static CaptureEnvelope Save<T>(T value, CharacterKey character, string contract) where T : IReadEvidence =>
        new(character, value.Id, value.ObservedAt, value.MonotonicTicks, contract, JsonSerializer.Serialize(value), [], []);

    /// <summary>Another explanation of the same asset leaves both unproven.</summary>
    public static bool Rivals(CauseLog log, AssetKey asset) => log.Asset == asset || CauseLogContracts.SecondaryAsset(log) == asset;

    internal static bool Changed(CaptureEnvelope q) => !q.Updates.IsDefaultOrEmpty && q.Updates.All(update => !update.IsBaseline && update.Verified);

    /// <summary>The one wallet value in a record without baselines.</summary>
    internal static BalanceValue? Wallet(CaptureEnvelope q)
    {
        if (q.Id.Source != CharacterInventoryProjector.Source || !Changed(q)) return null;
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var found = q.Updates.SelectMany(update => update.Values.Where(value => value.Asset == gil).Select(value => (update.Domain, value))).ToArray();
        return found.Length == 1 && found[0].Domain == new LedgerDomain("character", q.Character.ContentId, 2000) && found[0].value is { IsCurrency: true, Before: not null } only ? only : null;
    }
}
