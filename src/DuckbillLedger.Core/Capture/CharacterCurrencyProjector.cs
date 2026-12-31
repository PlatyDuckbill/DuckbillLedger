using System.Collections.Immutable;
using System.Collections.Frozen;
using System.Globalization;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public enum CurrencyGetter { CompanySeals, WolfMarks, AlliedSeals, Tomestones, Mgp }
public sealed record CharacterCurrencyContract(uint ItemId, CurrencyGetter Getter, byte Company = 0);

public static class CharacterCurrencyContracts
{
    public static ImmutableArray<CharacterCurrencyContract> All { get; } = [
        new(20, CurrencyGetter.CompanySeals, 1), new(21, CurrencyGetter.CompanySeals, 2), new(22, CurrencyGetter.CompanySeals, 3),
        new(25, CurrencyGetter.WolfMarks), new(27, CurrencyGetter.AlliedSeals), new(28, CurrencyGetter.Tomestones), new(29, CurrencyGetter.Mgp),
        new(47, CurrencyGetter.Tomestones), new(48, CurrencyGetter.Tomestones), new(49, CurrencyGetter.Tomestones)];
    private static readonly FrozenSet<uint> Supported = All.Select(c => c.ItemId).ToFrozenSet();
    public static bool IsSupported(uint id) => Supported.Contains(id);
    public static bool ValidSheetRow(uint id, uint category, uint search, uint equip, string name) =>
        IsSupported(id) && category == 63 && search == 0 && equip == 0 && !string.IsNullOrWhiteSpace(name);
}

public sealed record CurrencyProjection(ImmutableArray<CaptureEnvelope> Observations, ImmutableArray<LedgerDomain> Gaps);

/// <summary>Supported current-character wallets. Missing rows are unknown; a copied physical row
/// cross-checked with its named getter can establish zero. No weekly totals, caps or causes.</summary>
public sealed class CharacterCurrencyProjector
{
    public const string Source = "character-currency-view/v1";
    // Logical per-asset wallets, NOT SDK container numbers/addresses. Separate from the legacy gil
    // domain so a partial currency baseline cannot erase gil or another currency's coverage.
    public const int DomainBase = 1_000_000;
    private sealed class State { public long Epoch = 1; public long? Amount; }
    private readonly Dictionary<uint, State> states = CharacterCurrencyContracts.All.ToDictionary(c => c.ItemId, _ => new State());
    private LedgerSession session;
    private long sequence;
    public CharacterCurrencyProjector(long ticksPerSecond = 0) => Kept = new(() => ++sequence, ticksPerSecond > 0 ? ticksPerSecond : System.Diagnostics.Stopwatch.Frequency);
    /// <summary>The currencies outside the currency container. They share the wallets and the numbering of this source.</summary>
    public KeptCurrencies Kept { get; }
    public int ObservedWallets => states.Values.Count(s => s.Amount is not null);
    public static bool TryWallet(int container, out uint id)
    {
        id = container >= DomainBase ? (uint)(container - DomainBase) : 0;
        return IsWallet(id);
    }
    public static bool IsWallet(uint id) => CharacterCurrencyContracts.IsSupported(id) || KeptCurrencyContracts.IsSupported(id);
    public static int WalletContainer(uint id) => IsWallet(id)
        ? checked(DomainBase + (int)id) : throw new ArgumentException("Unsupported currency wallet.");

    public void Begin(LedgerSession value, IReadOnlyCollection<string>? ledger = null)
    {
        if (!value.IsValid) throw new ArgumentException("Valid character session required.");
        session = value; sequence = 0; Kept.Begin(value, ledger);
        foreach (var state in states.Values) { state.Amount = null; state.Epoch = 1; }
    }

    public ImmutableArray<LedgerDomain> Invalidate()
    {
        var gaps = ImmutableArray.CreateBuilder<LedgerDomain>();
        foreach (var (id, state) in states)
        { if (state.Amount is not null) gaps.Add(Domain(id)); state.Amount = null; state.Epoch++; }
        return gaps.ToImmutable();
    }

    public CurrencyProjection Project(ImmutableArray<InventoryValue> values, DateTimeOffset observedAt, long monotonicTicks)
    {
        if (!session.IsValid) throw new InvalidOperationException("Begin a character session first.");
        if (monotonicTicks < 0) throw new ArgumentException("Invalid observation time.");
        var next = new Dictionary<uint, long>();
        if (!values.IsDefault)
        {
            if (values.Length > states.Count) throw new ArgumentException("Currency capacity exceeded.");
            foreach (var value in values)
                if (!value.IsValid || value.Asset.Namespace != AssetNamespace.Item || value.Asset.IsHq || value.Asset.IsCollectable ||
                    !states.ContainsKey(value.Asset.Id) || !next.TryAdd(value.Asset.Id, value.Quantity))
                    throw new ArgumentException("Invalid or duplicate supported currency row.");
        }
        var observations = ImmutableArray.CreateBuilder<CaptureEnvelope>();
        var gaps = ImmutableArray.CreateBuilder<LedgerDomain>();
        foreach (var (id, state) in states.OrderBy(p => p.Key))
        {
            if (!next.TryGetValue(id, out var after))
            { if (state.Amount is not null) { gaps.Add(Domain(id)); state.Amount = null; state.Epoch++; } continue; }
            if (state.Amount == after) continue;
            var asset = new AssetKey(AssetNamespace.Item, id);
            var name = "Item " + id.ToString(CultureInfo.InvariantCulture);
            const string evidence = "CurrentCharacterCurrency; loaded physical row and named getter agree; bounded net quantity; cause unclassified; not a server receipt";
            var flows = ImmutableArray<FlowLeg>.Empty;
            if (state.Amount is { } before)
            {
                var delta = checked(after - before);
                flows = [new(Domain(id), asset, name, true, FlowKind.Unknown, Math.Abs(delta), Confidence.Unclassified, true, evidence, delta < 0)];
            }
            var observation = new CaptureEnvelope(session.Character, new(session.Id, Source, ++sequence), observedAt, monotonicTicks, Source, evidence,
                [new(Domain(id), state.Epoch, state.Amount is null, true, [new(asset, name, true, state.Amount, after)])], flows);
            if (!observation.IsValid) throw new InvalidOperationException("Currency observation exceeded ledger contract.");
            observations.Add(observation); state.Amount = after;
        }
        return new(observations.ToImmutable(), gaps.ToImmutable());
    }

    private LedgerDomain Domain(uint id) => new("character", session.Character.ContentId, WalletContainer(id));
}
