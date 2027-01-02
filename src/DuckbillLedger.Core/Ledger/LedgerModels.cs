using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace DuckbillLedger.Core.Ledger;

public enum FlowKind { Acquisition, Expenditure, Transfer, Conversion, Unknown }
public enum FlowCause { Unspecified, ItemUse, ItemObtained, NpcSale, NpcPurchase, ItemDiscard, CraftResult, DesynthesisInput, ReductionInput, MateriaExtraction, MailReceived, ItemExchange, Crafting, MateriaMeld, MateriaLoss, DyeUse, ItemHandedOver, DesynthesisResult, ReductionResult, RouletteBonus, AdventurerBonus, FirstTimeBonus, GilObtained, DutyGil, RetainerTransfer, MarketPurchase, MarketSale, MarketSaleAway, Teleport, Repair, MarketListing, DutyLoot, DutyFinish, RetainerItem, SaddlebagItem, CurrencyObtained, QuestGil, ServerBonus, CompanyChestPut, CompanyChestTaken, Donation, RepairReward, Received, GilSpent, MailSent, MannequinPurchase, ItemOpened, ItemAppraised, MapDeciphered, EnemyDrop, CompanyItemPut, CompanyItemTaken, FishCaught, PrizeWon, CardSale, PaidTravel, ChocoboPorter, MeldFee, LotteryTicket, CardMatch, WeeklyLottery, PointExchange, EventFee }
public enum Confidence { Unclassified, Estimated, Confirmed }
public enum DomainCoverage { LastKnown, Gap, Unverified }
public enum AdmissionResult { Accepted, QueueFull, WrongSession, Closed, Invalid }

/// <summary>Stable personal owner + container identity. Unsigned owner IDs retain all 64 bits.</summary>
public readonly record struct LedgerDomain(string Kind, ulong OwnerId, int Container)
{
    public bool IsValid => Kind is "character" or "retainer" or "personal" && OwnerId != 0 && Container >= 0;
    public override string ToString() => $"{Kind}:{OwnerId:x16}:{Container.ToString(CultureInfo.InvariantCulture)}";
}

public readonly record struct ObservationId(Guid Session, string Source, long Sequence)
{
    public bool IsValid => Session != Guid.Empty && !string.IsNullOrWhiteSpace(Source) && Source.Length <= 64 && Sequence > 0;
    public override string ToString() => $"{Session:N}/{Source}/{Sequence.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>Where the character stood when a value was read, from public managed state.
/// Duty is the content finder row, or zero outside a duty. Entered numbers one stay in that duty (see DutyVisit); older records
/// have none. A place never identifies a cause by itself.</summary>
public readonly record struct CapturePlace(uint Territory, uint Duty = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Entered = 0)
{
    [JsonIgnore] public bool IsValid => Territory is > 0 and <= ushort.MaxValue && Duty <= ushort.MaxValue && Entered >= 0 && (Entered == 0 || Duty > 0);
}

public sealed record BalanceValue(AssetKey Asset, string Name, bool IsCurrency, long? Before, long After);

/// <summary>A verified baseline is a COMPLETE domain snapshot, including the absence of old assets.
/// Incremental values must match the same source/session/epoch and last verified quantities.</summary>
public sealed record DomainUpdate(LedgerDomain Domain, long Epoch, bool IsBaseline, bool Verified,
    ImmutableArray<BalanceValue> Values);

/// <summary>Flow evidence never changes holdings. Only confirmed, quantity-verified legs enter totals.</summary>
public sealed record FlowLeg(LedgerDomain Domain, AssetKey Asset, string Name, bool IsCurrency,
    FlowKind Kind, long Quantity, Confidence Confidence, bool QuantityVerified, string Evidence, bool IsOutflow = false,
    Guid? ReceiptId = null, int ReceiptLeg = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] FlowCause Cause = FlowCause.Unspecified,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? QuantityObservation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CauseObservation = null);

/// <summary>Self-contained immutable values only; no diagnostic ring, SDK objects or native lifetime.</summary>
public sealed record CaptureEnvelope(CharacterKey Character, ObservationId Id, DateTimeOffset ObservedAt,
    long MonotonicTicks, string ContractVersion, string Evidence,
    ImmutableArray<DomainUpdate> Updates, ImmutableArray<FlowLeg> Flows,
    DateTimeOffset? OccurredAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EquipmentObservation? Equipment = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CapturePlace? Place = null)
{
    public const int MaximumValues = 1024;
    public bool IsValid
    {
        get
        {
            var cabinet = Id.Source == Capture.CharacterCabinetProjector.Source;
            var dresser = Id.Source == Capture.CharacterDresserProjector.Source;
            var maximum = cabinet ? Capture.CharacterCabinetProjector.MaximumItems : dresser ? Capture.CharacterDresserProjector.MaximumChanges : MaximumValues;
            if (!Character.IsValid || !Id.IsValid || MonotonicTicks < 0 || Place is { IsValid: false } ||
                string.IsNullOrWhiteSpace(ContractVersion) || ContractVersion.Length > 128 ||
                Evidence is null || Evidence.Length > 4096 || Updates.IsDefault || Flows.IsDefault ||
                Updates.Length > 32 || Flows.Length > maximum ||
                Updates.Sum(u => u is null || u.Values.IsDefault ? maximum + 1 : u.Values.Length) + Flows.Length > maximum ||
                cabinet && !Capture.CharacterCabinetProjector.ValidEnvelope(this) ||
                dresser && !Capture.CharacterDresserProjector.ValidEnvelope(this)) return false;
            if (Equipment is { } equipment ? !equipment.IsValid || equipment.Domain.OwnerId != Character.ContentId ||
                Id.Source != EquipmentObservation.Source || ContractVersion != EquipmentObservation.Source || !Updates.IsEmpty || !Flows.IsEmpty :
                Id.Source == EquipmentObservation.Source) return false;
            var domains = new HashSet<LedgerDomain>();
            foreach (var update in Updates)
            {
                if (update is null || !update.Domain.IsValid || update.Domain.Kind == "character" && update.Domain.OwnerId != Character.ContentId || update.Epoch < 0 || update.Values.IsDefault ||
                    !domains.Add(update.Domain)) return false;
                var assets = new HashSet<AssetKey>();
                foreach (var value in update.Values)
                    if (value is null || !value.Asset.IsValid || value.Name is null || value.Name.Length > 256 ||
                        value.Before < 0 || value.After < 0 || !assets.Add(value.Asset) ||
                        update.IsBaseline && value.Before is not null) return false;
            }
            foreach (var flow in Flows)
                if (flow is null || !flow.Domain.IsValid || flow.Domain.Kind == "character" && flow.Domain.OwnerId != Character.ContentId || !flow.Asset.IsValid || flow.Name is null || flow.Name.Length > 256 ||
                    flow.Quantity <= 0 || flow.ReceiptLeg < 0 || flow.ReceiptId == Guid.Empty || !Enum.IsDefined(flow.Kind) || !Enum.IsDefined(flow.Confidence) ||
                    flow.Evidence is null || flow.Evidence.Length > 1024 || !Enum.IsDefined(flow.Cause) ||
                    (flow.QuantityObservation is null) != (flow.CauseObservation is null) ||
                    flow.QuantityObservation is not null && (Updates.Length != 0 || flow.Cause == FlowCause.Unspecified || flow.ReceiptId is null ||
                        flow.QuantityObservation.Length is < 1 or > 192 || flow.CauseObservation!.Length is < 1 or > 192)) return false;
            return true;
        }
    }

    // Includes retained UTF-16 strings, serialized worker payload and conservative object overhead.
    public long EstimatedBytes => 2048L + Evidence.Length * 32L +
        Updates.Sum(u => 256L + u.Values.Sum(v => 768L + v.Name.Length * 32L)) +
        Flows.Sum(f => 1024L + (f.Name.Length + f.Evidence.Length) * 32L) + (Equipment is { } equipment ? 2048L + equipment.Slots.Length * 2048L : 0);
}

public sealed record LedgerStorageStatus(bool Accepting, LedgerAvailability Availability, long Accepted,
    long Completed, long Pending, long PendingBytes, long Rejected, long GapCount, long LastCommit,
    DateTimeOffset? LastSavedAt, string? Error, bool CleanShutdown, string SqliteVersion)
{
    // Coverage notifications do not consume observation tickets. A pending signal can
    // be merged with another one for its domain; it does not predict a row count.
    [JsonIgnore] public long PendingGapSignals { get; init; }
    [JsonIgnore] public bool HasPendingWrites => Pending > 0 || PendingGapSignals > 0;
}

public sealed record HistoryFilter(HistoryRange Range, uint? ItemId = null, string? Domain = null,
    Confidence? Confidence = null, bool GapsOnly = false, FlowCause? Cause = null, bool UnresolvedMoneyOnly = false)
{
    /// <summary>Optional full identity for navigation. ItemId must match; a numeric-only
    /// filter intentionally continues to include all identities with that number.</summary>
    public AssetKey? ExactAsset { get; init; }
    /// <summary>Explicit unit chosen in a saved holdings or confirmed totals row.
    /// A numeric search alone keeps its original all-unit semantics.</summary>
    public bool? AssetCurrency { get; init; }
    /// <summary>Dashboard drill-down, independent of the optional observation-level confidence filter.</summary>
    public MoneyHistoryScope? MoneyScope { get; init; }
    /// <summary>Recorded fields from a statistics row, distinct from a verified cause filter.</summary>
    public StatisticsFlowSelection? StatisticsFlow { get; init; }
    public bool QuantityRecordsOnly { get; init; }
    /// <summary>Shows several stored sources as one. Cause then names the first of them, and every
    /// member counts. Saved records and exports keep their own source.</summary>
    public MoneySourceGroup? Group { get; init; }
    /// <summary>Records in which an asset with this name changed.</summary>
    public AssetNameFilter? Named { get; init; }
    /// <summary>The largest gil amounts first, as far as one page. It changes the order, not the records.</summary>
    public bool Largest { get; init; }

    public HistoryFilter ForAsset(AssetKey asset, bool currency) => this with
    {
        ItemId = asset.Id, ExactAsset = asset,
        AssetCurrency = MoneyScope is not null || UnresolvedMoneyOnly ? null : currency
    };

    public HistoryFilter ForLocation(string location) => this with
    {
        Domain = location,
        MoneyScope = location == Domain ? MoneyScope : null,
        UnresolvedMoneyOnly = location == Domain && UnresolvedMoneyOnly
    };

    public HistoryFilter ForStatistics(PeriodFlowRow row) => this with
    {
        Range = new(row.FromUtc, row.ToUtc), ItemId = row.Asset.Id, ExactAsset = row.Asset,
        StatisticsFlow = new(row.IsCurrency, row.Cause)
    };

    public HistoryFilter ForQuantities(QuantityPeriodRow row) => this with
    {
        Range = new(row.FromUtc, row.ToUtc), ItemId = row.Asset.Id, ExactAsset = row.Asset,
        QuantityRecordsOnly = true
    };
}
public sealed record StatisticsFlowSelection(bool IsCurrency, FlowCause RecordedCause);
public sealed record HistoryCursor(long ObservedTicks, long Commit);
public sealed record HistoryItem(long Commit, ObservationId Id, DateTimeOffset ObservedAt,
    string Kind, string Evidence, Confidence Confidence, int QuantityCount, int FlowCount, bool HasGap)
{
    /// <summary>A selected source's direct contribution on this record only.
    /// A linked parent with no matching classified leg contributes no amount.</summary>
    [JsonIgnore] public MoneySourceRow? SelectedMoney { get; init; }
    [JsonIgnore] public UnresolvedGil? UnresolvedAmount { get; init; }
}
public sealed record HistoryPage(Guid Dataset, Guid Revision, long Fence, ImmutableArray<HistoryItem> Items,
    HistoryCursor? Next);
public sealed record ObservationDetail(HistoryItem Item, CaptureEnvelope? Original,
    ImmutableArray<string> Decisions, ImmutableArray<bool> FlowVerified, UserAnnotationHistory? Annotations = null)
{
    public bool UnreadableOriginal { get; init; }
    public ImmutableArray<OriginalUpdateEvidence> UpdateEvidence { get; init; } = [];
    public ImmutableArray<OriginalFlowEvidence> FlowEvidence { get; init; } = [];

    // Read-only display metadata. Linked records are flat snapshots without nested connections.
    [JsonIgnore] public bool OriginalIdentityMatches { get; init; }
    [JsonIgnore] public Capture.CauseLog? RecordedCauseLog { get; init; }
    [JsonIgnore] public Capture.IReadEvidence? RecordedEvidence { get; init; }
    [JsonIgnore] public Capture.RetainerGilMove? RecordedGilMove => RecordedEvidence as Capture.RetainerGilMove;
    [JsonIgnore] public ImmutableArray<OriginalCauseEvidence> SavedCauses { get; init; } = [];
    [JsonIgnore] public bool SavedCausesLimited { get; init; }
}

public sealed record OriginalCauseEvidence(ObservationDetail Quantity, ObservationDetail Classification,
    ImmutableArray<ObservationDetail> Logs);

/// <summary>Absent flags stay unknown, independently of the non-nullable capture model.
/// Applied and Verified are persisted decisions, not claims from the captured payload.</summary>
public readonly record struct OriginalValueEvidence(bool? IsCurrency, bool? Applied);
public readonly record struct OriginalUpdateEvidence(bool? IsBaseline, bool? Assertion, bool? Applied,
    ImmutableArray<OriginalValueEvidence> Values);
public readonly record struct OriginalFlowEvidence(bool? IsCurrency, bool? Assertion, bool? IsOutflow, bool? Verified)
{
    public bool? Outward(FlowKind kind) => kind switch
    {
        FlowKind.Acquisition => false,
        FlowKind.Expenditure => true,
        FlowKind.Conversion or FlowKind.Transfer or FlowKind.Unknown => IsOutflow,
        _ => null
    };
}
public sealed record Holding(LedgerDomain Domain, AssetKey Asset, string Name, bool IsCurrency,
    long Quantity, DateTimeOffset LastVerifiedAt, long Commit, DomainCoverage Coverage);
public sealed record FlowTotal(AssetKey Asset, string Name, bool IsCurrency, long Acquired, long Expended,
    long ConversionIn, long ConversionOut);
public sealed record CoverageItem(LedgerDomain Domain, DomainCoverage Coverage, string Reason, long Commit);
public sealed record DashboardSnapshot(Guid Dataset, Guid Revision, long Fence, ImmutableArray<HistoryItem> Recent,
    ImmutableArray<Holding> Holdings, ImmutableArray<FlowTotal> Totals,
    ImmutableArray<CoverageItem> Coverage, long UnconfirmedFlows, long UnverifiedUpdates,
    string SqliteVersion, DateTimeOffset? LastSavedAt, bool CleanShutdown);

public static class LedgerKeys
{
    public static string Asset(AssetKey key) => string.Join(':', (int)key.Namespace, key.Id,
        key.IsHq ? 1 : 0, key.IsCollectable ? 1 : 0,
        key.Collectability?.ToString(CultureInfo.InvariantCulture) ?? "-", key.ResourceScope);

    public static AssetKey ParseAsset(string text)
    {
        var p = text.Split(':');
        return new((AssetNamespace)int.Parse(p[0], CultureInfo.InvariantCulture), uint.Parse(p[1], CultureInfo.InvariantCulture),
            p[2] == "1", p[3] == "1", p[4] == "-" ? null : uint.Parse(p[4], CultureInfo.InvariantCulture),
            uint.Parse(p[5], CultureInfo.InvariantCulture));
    }

    public static LedgerDomain ParseDomain(string text)
    {
        var p = text.Split(':');
        return new(p[0], ulong.Parse(p[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture), int.Parse(p[2], CultureInfo.InvariantCulture));
    }
}
