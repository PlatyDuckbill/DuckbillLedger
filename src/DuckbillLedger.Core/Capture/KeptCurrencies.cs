using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>One amount that the game named. Certain: a zero means zero, not "nothing is loaded".</summary>
public readonly record struct CurrencyReading(uint ItemId, long Quantity, bool Certain = true);

/// <summary>What all places told in one read. Differ counts currencies for which two places had two amounts.</summary>
public sealed record KeptReading(ImmutableArray<CurrencyReading> Values, int Stored, int Counted, int Shown, int Differ);

/// <summary>Puts together what the places of the client say about the same currencies, so that one place that stays empty is not the end of it.
/// The store and the display of a content know their zero. A count of zero can also mean that nothing is loaded.</summary>
public sealed class KeptSources(IReadOnlySet<uint> valid)
{
    private readonly Dictionary<uint, long> store = [], count = [], shown = [];
    private void Add(Dictionary<uint, long> place, uint id, long amount) { if (valid.Contains(id) && KeptCurrencyContracts.IsSupported(id) && amount is >= 0 and <= int.MaxValue) place.TryAdd(id, amount); }
    public void Store(uint id, long amount) => Add(store, id, amount);
    public void Count(uint id, long amount) => Add(count, id, amount);
    public void Shown(uint id, long amount) => Add(shown, id, amount);

    public KeptReading Take()
    {
        var values = ImmutableArray.CreateBuilder<CurrencyReading>(); int differ = 0;
        foreach (var id in store.Keys.Concat(count.Keys).Concat(shown.Keys).Distinct().Order())
        {
            long? kept = store.TryGetValue(id, out var a) ? a : null, counted = count.TryGetValue(id, out var b) && b > 0 ? b : null, seen = shown.TryGetValue(id, out var c) ? c : null;
            if (new[] { kept, counted, seen }.Where(amount => amount is > 0).Distinct().Count() > 1) differ++;
            // A display follows a moment later, so it only fills in for the others.
            values.Add((kept ?? counted ?? seen) is { } amount ? new(id, amount) : new(id, 0, false));
        }
        return new(values.ToImmutable(), store.Count, count.Values.Count(amount => amount > 0), shown.Count, differ);
    }
}

/// <summary>Currencies that are kept outside the currency container: scrips, the coins of tribes and hunts, and the currencies of single contents.
/// Many of them can be read only inside their content, so a missing amount says nothing and the last seen one stays.</summary>
public static class KeptCurrencyContracts
{
    /// <summary>Retired scrips are left out. The numbers are the special currencies of the shops, in their order from one.</summary>
    public static ImmutableArray<uint> Special { get; } = [25199, 33913, 25200, 33914, 10307, 41784, 41785];
    public const uint Cosmocredit = 45690;
    /// <summary>Cosmic exploration.</summary>
    public static ImmutableArray<uint> Cosmic { get; } = [Cosmocredit, 45691, 48146, 48147, 48148, 49170, 49171];
    /// <summary>Occult Crescent. The game says which two of the first four the numbers of the area are. The last two open its towers.</summary>
    public static ImmutableArray<uint> Crescent { get; } = [45043, 45044, 51975, 51976, 47739, 51977];
    public static ImmutableArray<uint> All { get; } = [.. Special, .. Cosmic, .. Crescent,
        21072, 21073, 21074, 21075, 21076, 21077, 21078, 21079, 21080, 21081, 21172, 21935, 22525, 26533, 26807, 28063, 28186, 28187, 28188, 30341, 36656, 36657, 37854, 38534, 38952, 39885, 41079, 41629, 44472, 46178, 48084, 49125, 52322,
        31135, 37549, 37550, 41668];
    private static readonly FrozenSet<uint> Supported = All.ToFrozenSet();
    public static bool IsSupported(uint id) => Supported.Contains(id);
    public static bool ValidSheetRow(uint id, uint category, uint search, uint equip, string name) => IsSupported(id) && category is 63 or 100 && search == 0 && equip == 0 && !string.IsNullOrWhiteSpace(name);
    /// <summary>The item of a special currency number in a price table. Zero: unknown.</summary>
    public static uint SpecialItem(uint number) => number >= 1 && number <= Special.Length ? Special[(int)number - 1] : 0;
}

/// <summary>Turns readings into wallet records. After a login or a loading screen an amount has to stay the same for a moment first, and what changed unseen becomes a new start and no income or expense.</summary>
public sealed class KeptCurrencies(Func<long> sequence, long ticksPerSecond)
{
    private const double FirstWait = 5, NextWait = 2, ZeroWait = 3;
    private sealed class State { public long Epoch = 1; public long? Amount; public bool Stored; public bool InLedger; public bool Paused = true; public long? Candidate; public long Since; }
    private readonly Dictionary<uint, State> states = KeptCurrencyContracts.All.ToDictionary(id => id, _ => new State());
    // What another character had last. The same number may still be theirs until it changes.
    private readonly Dictionary<uint, long> seen = [], others = [];
    private LedgerSession session;

    public int Seen => seen.Count;
    public int Recorded => states.Values.Count(state => state.Stored);
    public int Held => others.Count;
    /// <summary>How many kinds of one content were seen with something in them. Never which ones.</summary>
    public int SeenOf(ImmutableArray<uint> content) => content.Count(id => seen.TryGetValue(id, out var amount) && amount > 0);

    /// <param name="ledger">Domains that the ledger already has. Such a wallet is told also when it is empty now.</param>
    public void Begin(LedgerSession value, IReadOnlyCollection<string>? ledger = null)
    {
        if (!value.IsValid) throw new ArgumentException("Valid character session required.");
        others.Clear();
        if (session.IsValid && session.Character != value.Character) foreach (var (id, amount) in seen) if (amount != 0) others[id] = amount;
        seen.Clear(); session = value;
        foreach (var id in states.Keys.ToArray()) states[id] = new() { InLedger = ledger?.Contains(Place(id).ToString()) == true };
    }

    /// <summary>The view was lost, but the character stays.</summary>
    public void Pause() { foreach (var state in states.Values) { state.Paused = true; state.Candidate = null; } }
    /// <summary>What was saved is not certain any more, so every wallet starts again.</summary>
    public void Forget() { foreach (var state in states.Values) { if (state.Stored) state.Epoch++; state.Amount = null; state.Stored = false; state.Paused = true; state.Candidate = null; } }

    public ImmutableArray<CaptureEnvelope> Project(ImmutableArray<CurrencyReading> values, DateTimeOffset observedAt, long ticks)
    {
        if (!session.IsValid) throw new InvalidOperationException("Begin a character session first.");
        if (ticks < 0) throw new ArgumentException("Invalid observation time.");
        var now = new Dictionary<uint, CurrencyReading>();
        if (!values.IsDefault) foreach (var value in values) if (!states.ContainsKey(value.ItemId) || value.Quantity is < 0 or > int.MaxValue || !now.TryAdd(value.ItemId, value)) throw new ArgumentException("Invalid or duplicate kept currency.");
        var result = ImmutableArray.CreateBuilder<CaptureEnvelope>();
        foreach (var (id, state) in states.OrderBy(pair => pair.Key))
        {
            if (!now.TryGetValue(id, out var reading)) { state.Paused = true; state.Candidate = null; continue; }
            var amount = reading.Quantity;
            // Only an amount that was read without a break can fall to a zero that is not certain.
            if (!reading.Certain && amount == 0 && (state.Paused || state.Amount is null)) { state.Paused = true; state.Candidate = null; continue; }
            if (others.TryGetValue(id, out var theirs)) { if (theirs == amount) continue; others.Remove(id); }
            seen[id] = amount;
            if (state.Paused)
            {
                if (state.Candidate != amount) { state.Candidate = amount; state.Since = ticks; continue; }
                if (ticks - state.Since < (state.Amount is null ? FirstWait : NextWait) * ticksPerSecond) continue;
                state.Paused = false; state.Candidate = null;
                if (state.Amount == amount) continue;
                // A currency that was never there is not worth a record.
                if (amount == 0 && !state.InLedger) { state.Amount = 0; continue; }
                if (state.Stored) state.Epoch++;
                result.Add(Record(id, state, null, amount, observedAt, ticks)); state.Amount = amount; state.Stored = state.InLedger = true; continue;
            }
            // While something loads, a count can be zero for a moment.
            if (!reading.Certain && amount == 0 && state.Amount > 0)
            {
                if (state.Candidate != 0) { state.Candidate = 0; state.Since = ticks; continue; }
                if (ticks - state.Since < ZeroWait * ticksPerSecond) continue;
            }
            state.Candidate = null;
            if (state.Amount == amount) continue;
            if (!state.Stored) { result.Add(Record(id, state, null, state.Amount!.Value, observedAt, ticks)); state.Stored = state.InLedger = true; }
            result.Add(Record(id, state, state.Amount, amount, observedAt, ticks)); state.Amount = amount;
        }
        return result.ToImmutable();
    }

    private LedgerDomain Place(uint id) => new("character", session.Character.ContentId, CharacterCurrencyProjector.WalletContainer(id));

    private CaptureEnvelope Record(uint id, State state, long? before, long after, DateTimeOffset observedAt, long ticks)
    {
        var domain = Place(id); var asset = new AssetKey(AssetNamespace.Item, id); var name = "Item " + id.ToString(CultureInfo.InvariantCulture);
        const string evidence = "KeptCurrency; amount named by the client; bounded net quantity; cause unclassified; not a server receipt";
        ImmutableArray<FlowLeg> flows = before is { } old ? [new(domain, asset, name, true, FlowKind.Unknown, Math.Abs(after - old), Confidence.Unclassified, true, evidence, after < old)] : [];
        var value = new CaptureEnvelope(session.Character, new(session.Id, CharacterCurrencyProjector.Source, sequence()), observedAt, ticks, CharacterCurrencyProjector.Source, evidence,
            [new(domain, state.Epoch, before is null, true, [new(asset, name, true, before, after)])], flows);
        return value.IsValid ? value : throw new InvalidOperationException("Kept currency exceeded ledger contract.");
    }
}
