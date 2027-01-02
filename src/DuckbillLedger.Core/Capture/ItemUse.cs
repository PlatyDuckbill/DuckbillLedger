using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>What showed that an item was used. Learned: what it teaches became known.</summary>
public enum UsedBy { Learned, Effect, Cast, Recast }

/// <summary>What the game data says about the use of one item: the effect of food and medicine with its two strengths, the seconds of its cast, and the seconds until it can be used again.</summary>
public readonly record struct UseWay(uint Effect, uint Strength, uint BetterStrength, int Cast, int Recast)
{
    /// <summary>Well fed, and the one of medicine.</summary>
    public const uint Food = 48, Medicine = 49;
    /// <summary>The effect adds this to the strength when the item was of high quality.</summary>
    public const uint Better = 10_000;
    public bool Shows => Effect != 0 || Cast > 0 || Recast > 0;

    public static UseWay Read(uint kind, uint effect, uint strength, uint betterStrength, int cast, int recast) =>
        kind is 844 or 845 or 846 && effect is Food or Medicine && strength > 0 ? new(effect, strength, betterStrength, cast, recast) : new(0, 0, 0, cast, recast);

    public bool Gives(AssetKey asset, uint effect, uint param) => Effect != 0 && Effect == effect && param == (asset.IsHq ? Better + BetterStrength : Strength);
    /// <summary>The timer that the client keeps has the length of this item. High quality shortens it a little.</summary>
    public bool Fits(float total) => Recast > 0 && total >= Recast * .7f && total <= Recast * 1.05f;
}

/// <summary>One effect of food or medicine on the character now.</summary>
public readonly record struct UseEffect(uint Effect, uint Param, float Left);

/// <summary>Most items tell nothing when they are used. But the client shows the cast, the effect, or the timer until the next use. One of these beside exactly one item that left is its use.</summary>
public sealed class ItemUseTracker(long ticksPerSecond)
{
    private const int Window = 2;
    private sealed record Sign(UsedBy By, uint Item, uint Effect, uint Param, long Ticks);
    private sealed record Gone(CaptureEnvelope Quantity, AssetKey Asset, UseWay Way);
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<Sign> signs = [];
    private readonly List<Gone> left = [];
    private readonly List<(AssetKey Asset, long Ticks)> told = [];
    private readonly Dictionary<uint, (uint Param, float Left, long Ticks)> effects = [];
    private bool seen;

    public int Left { get; private set; }
    public int Found { get; private set; }
    /// <summary>The last item that left without a sign, for the log. Zero: none.</summary>
    public uint TakeUnclear() { var item = unclear; unclear = 0; return item; }
    private uint unclear;
    public void Reset() { signs.Clear(); left.Clear(); told.Clear(); effects.Clear(); seen = false; unclear = 0; }

    /// <summary>A message of the game, or another proof, that explains this item is better.</summary>
    public void Told(AssetKey asset, long ticks) { if (told.Count >= 256) told.RemoveAt(0); told.Add((asset, ticks)); }

    /// <param name="item">The item that the character is casting. Zero: none.</param>
    public void Casting(uint item, long ticks)
    {
        if (item == 0) return;
        // One cast is one sign, and its last moment counts.
        signs.RemoveAll(sign => sign.By == UsedBy.Cast && sign.Item == item && ticks - sign.Ticks <= frequency);
        Add(new(UsedBy.Cast, item, 0, 0, ticks));
    }

    /// <summary>The time of an effect only runs down. A new one, another strength, or more time than before means that something was eaten or drunk. What was there at the first look says nothing.</summary>
    public void Effects(IEnumerable<UseEffect> now, long ticks)
    {
        var still = new HashSet<uint>();
        foreach (var effect in now)
        {
            if (effect.Effect is not (UseWay.Food or UseWay.Medicine) || !still.Add(effect.Effect)) continue;
            var time = Math.Abs(effect.Left);
            if (seen && (!effects.TryGetValue(effect.Effect, out var old) || old.Param != effect.Param || time > old.Left + 1)) Add(new(UsedBy.Effect, 0, effect.Effect, effect.Param, ticks));
            effects[effect.Effect] = (effect.Param, time, ticks);
        }
        foreach (var gone in effects.Keys.Where(key => !still.Contains(key)).ToArray()) effects.Remove(gone);
        seen = true;
    }

    /// <param name="way">How the use of this item shows. Null: not an item that is used, or one with a better proof.</param>
    /// <param name="recast">The seconds since the timer of this item began, and its length. Null: it does not run.</param>
    public void Changed(CaptureEnvelope quantity, Func<uint, UseWay?> way, Func<uint, (float Elapsed, float Total)?> recast)
    {
        if (quantity.Id.Source != CharacterInventoryProjector.Source || !ReadEvidence.Changed(quantity)) return;
        foreach (var asset in quantity.Updates.SelectMany(update => update.Values).Where(value => value.Before > value.After && value.Asset is { Namespace: AssetNamespace.Item, Id: > 19, IsCollectable: false }).Select(value => value.Asset).Distinct())
        {
            if (left.Count >= 32) return;
            if (MarketListing.Change(quantity, asset) != -1 || way(asset.Id) is not { Shows: true } shows) continue;
            Left++; left.Add(new(quantity, asset, shows));
            if (shows.Recast > 0 && recast(asset.Id) is { } timer && shows.Fits(timer.Total) && timer.Elapsed is >= 0 and <= Window) Add(new(UsedBy.Recast, asset.Id, 0, 0, quantity.MonotonicTicks - (long)(timer.Elapsed * frequency)));
        }
    }

    private void Add(Sign sign) { if (signs.Count >= 64) signs.RemoveAt(0); signs.Add(sign); }

    private bool Shows(Sign sign, Gone gone) => Math.Abs(sign.Ticks - gone.Quantity.MonotonicTicks) <= Window * frequency && (sign.By == UsedBy.Effect ? gone.Way.Gives(gone.Asset, sign.Effect, sign.Param) : sign.Item == gone.Asset.Id);

    public ImmutableArray<ItemLearned> Take(long ticks, Func<ObservationId> next)
    {
        var result = ImmutableArray.CreateBuilder<ItemLearned>();
        // The messages of the same moment come first.
        foreach (var gone in left.Where(row => ticks - row.Quantity.MonotonicTicks > frequency * 5 / 4).ToArray())
        {
            if (told.Any(row => row.Asset == gone.Asset && Math.Abs(row.Ticks - gone.Quantity.MonotonicTicks) <= frequency * 5 / 4)) { left.Remove(gone); continue; }
            var own = signs.Where(sign => Shows(sign, gone)).ToArray();
            if (own.Length == 0) { if (ticks - gone.Quantity.MonotonicTicks > (Window + 1) * frequency) { left.Remove(gone); unclear = gone.Asset.Id; } continue; }
            // Two of them left beside one sign. Only one was used, and which one is not known. Two that were eaten at once have two signs.
            var others = left.Where(row => row != gone && own.Any(sign => Shows(sign, row))).ToArray();
            left.Remove(gone);
            if (own.GroupBy(sign => sign.By).Max(group => group.Count()) <= others.Length) { foreach (var other in others) left.Remove(other); foreach (var sign in own) signs.Remove(sign); continue; }
            foreach (var kind in own.GroupBy(sign => sign.By)) signs.Remove(kind.MinBy(sign => Math.Abs(sign.Ticks - gone.Quantity.MonotonicTicks))!);
            var used = new ItemLearned(next(), Guid.NewGuid(), gone.Asset, gone.Quantity.Id.ToString(), gone.Quantity.ObservedAt, gone.Quantity.MonotonicTicks) { By = own.Min(sign => sign.By) };
            if (used.Matches(gone.Quantity)) { result.Add(used); Found++; }
        }
        signs.RemoveAll(sign => ticks - sign.Ticks > 6 * frequency); told.RemoveAll(row => ticks - row.Ticks > 6 * frequency);
        return result.ToImmutable();
    }
}
