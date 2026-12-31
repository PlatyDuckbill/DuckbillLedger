using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Complete numeric allocation of up to four gil notifications to one wallet increase:
/// different personal bonuses, and generic gil notifications beside them. This is estimated evidence for their amounts, never one server transaction or total duty income.
/// The live matcher separately owns the full temporal candidate graph and its ambiguity guards.</summary>
public static class MoneyBonusSet
{
    public const string Version = "quantity-local-bonus-set/v1";
    /// <summary>The set also contains a generic gil notification.</summary>
    public const string MixedVersion = "quantity-local-gil-set/v2";
    public const int BonusKinds = 3, MaximumLogs = 4;
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);

    public static bool IsLocalBonus(CauseLog log) => log.LogId is 2163 or 2244 or 2246 &&
        log.Actor == CauseActor.Local && CauseLogContracts.IsValid(log);

    public static bool IsMember(CauseLog log) => IsLocalBonus(log) ||
        log.Asset == Gil && CauseLogContracts.Cause(log.LogId) is FlowCause.GilObtained or FlowCause.ServerBonus && CauseLogContracts.IsValid(log);

    public static bool IsSet(string version) => version is Version or MixedVersion;
    public static string VersionFor(IEnumerable<CauseLog> logs) => logs.All(IsLocalBonus) ? Version : MixedVersion;

    public static bool TouchesGil(CauseLog log) => log.Asset == Gil || CauseLogContracts.SecondaryAsset(log) == Gil;

    public static bool TryWallet(CaptureEnvelope q, out LedgerDomain domain, out BalanceValue? value)
    {
        domain = default; value = null;
        if (!q.IsValid || q.Id.Source != CharacterInventoryProjector.Source || q.Updates.IsEmpty ||
            q.Updates.Any(update => update.IsBaseline || !update.Verified)) return false;
        foreach (var update in q.Updates)
        foreach (var item in update.Values)
        {
            if (item.Asset != Gil) continue;
            if (value is not null || update.Domain != new LedgerDomain("character", q.Character.ContentId, 2000) ||
                !item.IsCurrency || item.Before is null || item.After <= item.Before.Value) return false;
            domain = update.Domain; value = item;
        }
        return value is not null;
    }

    public static bool Matches(CaptureEnvelope q, IReadOnlyList<CauseLog> logs)
    {
        if (logs.Count is < 2 or > MaximumLogs || !TryWallet(q, out _, out var wallet)) return false;
        var amount = wallet!.After - wallet.Before!.Value;
        long total = 0;
        var types = new HashSet<uint>(); var ids = new HashSet<ObservationId>(); var receipts = new HashSet<Guid>();
        foreach (var log in logs)
        {
            // Two coffers can each send the same generic notification. A bonus arrives once.
            if (!IsMember(log) || log.Id.Session != q.Id.Session || IsLocalBonus(log) && !types.Add(log.LogId) || !ids.Add(log.Id) ||
                !receipts.Add(log.Receipt) || log.Quantity > amount - total) return false;
            total += log.Quantity;
        }
        return total == amount;
    }

    public static CaptureEnvelope Build(CaptureEnvelope q, IReadOnlyList<CauseLog> logs, ObservationId id)
    {
        if (!id.IsValid || id.Session != q.Id.Session || id.Source != CauseLogContracts.FlowSource || !Matches(q, logs))
            throw new ArgumentException("Complete, distinct gil notification originals required.");
        TryWallet(q, out var domain, out var wallet);
        var version = VersionFor(logs);
        var evidence = (version == Version ? "Independent Local bonus notifications" : "Independent gil and Local bonus notifications") +
            "; complete positive body-wallet amount allocation; estimated, not a server transaction or total duty income";
        var flows = logs.OrderBy(log => log.LogId).ThenBy(log => log.Id.Sequence).Select(log => new FlowLeg(domain, Gil, wallet!.Name, true,
            FlowKind.Acquisition, log.Quantity, Confidence.Estimated, true,
            $"{evidence}; LogMessage={log.LogId}; quantity={log.Quantity}; contract={CauseLogContracts.Expected[log.LogId]}",
            false, log.Receipt, 0, CauseLogContracts.Cause(log), q.Id.ToString(), log.Id.ToString())).ToImmutableArray();
        return new(q.Character, id, q.ObservedAt, q.MonotonicTicks, version, evidence, [], flows);
    }
}
