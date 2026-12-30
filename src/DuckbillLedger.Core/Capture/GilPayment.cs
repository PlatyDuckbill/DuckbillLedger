using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Gil that left the wallet and is exactly a price the game showed for it: the teleport to the place where the character arrived,
/// or the repairs of the open repair list. The original names the one wallet record it explains.</summary>
public sealed record GilPayment(ObservationId Id, Guid Receipt, FlowCause Cause, string Quantity, long WalletBefore, long WalletAfter, uint Territory,
    DateTimeOffset ObservedAt, long MonotonicTicks) : IReadEvidence
{
    public const string Contract = "gil-payment/v1", Version = "quantity-gil-payment/v1";
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    AssetKey IReadEvidence.Explains => Gil;
    string IReadEvidence.Classification => Version;

    public static GilPayment? Of(CaptureEnvelope quantity, FlowCause cause, ObservationId id) => ReadEvidence.Wallet(quantity) is { } wallet &&
        new GilPayment(id, Guid.NewGuid(), cause, quantity.Id.ToString(), wallet.Before!.Value, wallet.After, cause == FlowCause.Teleport ? quantity.Place?.Territory ?? 0 : 0,
            quantity.ObservedAt, quantity.MonotonicTicks) is var value && value.IsValid() && value.Matches(quantity) ? value : null;

    public bool IsValid() => Id.IsValid && Id.Source == CauseLogContracts.LogSource && Receipt != Guid.Empty && MonotonicTicks >= 0 && Quantity is { Length: > 0 and <= 160 } &&
        Cause is FlowCause.Teleport or FlowCause.Repair && Cause == FlowCause.Teleport == Territory is > 0 and <= ushort.MaxValue &&
        WalletAfter >= 0 && WalletBefore > WalletAfter && WalletBefore <= RetainerGilMove.MaximumGil;

    public bool Matches(CaptureEnvelope quantity) => IsValid() && quantity.Id.Session == Id.Session && quantity.Id.ToString() == Quantity &&
        ReadEvidence.Wallet(quantity) is { } wallet && wallet.Before == WalletBefore && wallet.After == WalletAfter &&
        (Cause == FlowCause.Teleport ? Crossed(quantity) && quantity.Place?.Territory == Territory : !Crossed(quantity));

    /// <summary>The wallet changed between the last read before an area change and the first settled read after it.</summary>
    public static bool Crossed(CaptureEnvelope quantity) => quantity.Flows.Any(flow => flow.Asset == Gil && flow.Evidence.EndsWith(CharacterInventoryProjector.CrossingEvidence, StringComparison.Ordinal));

    public CaptureEnvelope Original(CharacterKey character) => ReadEvidence.Save(this, character, Contract);

    public CaptureEnvelope Build(CaptureEnvelope quantity, ObservationId id)
    {
        if (!Matches(quantity)) throw new ArgumentException("The wallet change is not this payment.", nameof(quantity));
        var evidence = (Cause == FlowCause.Teleport ? "teleport cast, arrival and the listed price of that place agree" : "the price in the open repair list was paid") + "; estimated, not a server transaction receipt";
        return new(quantity.Character, id, quantity.ObservedAt, quantity.MonotonicTicks, Version, evidence, [],
            [new(new("character", quantity.Character.ContentId, 2000), Gil, ReadEvidence.Wallet(quantity)!.Name, true, FlowKind.Expenditure, WalletBefore - WalletAfter, Confidence.Estimated,
                true, evidence, true, Receipt, 0, Cause, quantity.Id.ToString(), Id.ToString())]);
    }
}

/// <summary>Follows one teleport: the cast with the prices listed at that moment, the area change right after it, and the wallet record of that area change.</summary>
public sealed class TeleportTracker(long ticksPerSecond)
{
    /// <summary>The Teleport action itself. Return is another one and is free.</summary>
    public const uint Action = 5;
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private IReadOnlyList<(uint Territory, long Gil)> prices = [];
    private bool casting, finished, away, travelling;
    private long lastCast;

    public int Casts { get; private set; }
    public int Arrivals { get; private set; }
    public int Found { get; private set; }

    public void Reset() { prices = []; casting = finished = away = travelling = false; }

    /// <summary>Every frame while the character can be read. The prices depend on where the character is, so they are read when the cast begins.</summary>
    public void Here(bool teleporting, float seconds, float total, Func<IReadOnlyList<(uint Territory, long Gil)>> read, long ticks)
    {
        away = false;
        if (!teleporting) { casting = false; return; }
        if (!casting) { Reset(); casting = true; Casts++; prices = read(); }
        finished = total > 0 && seconds >= total - 1; lastCast = ticks;
    }

    /// <summary>Every frame while the character loads another area. Only the first area change after a completed cast is its arrival.</summary>
    public void Away(long ticks)
    {
        if (away) return;
        travelling = finished && ticks - lastCast <= 10 * frequency; if (travelling) Arrivals++;
        away = true; casting = finished = false;
    }

    /// <summary>True: this wallet record of an area change is exactly one listed price of the place of arrival.</summary>
    public bool Paid(CaptureEnvelope quantity)
    {
        if (!travelling || away || !GilPayment.Crossed(quantity) || ReadEvidence.Wallet(quantity) is not { } wallet) return false;
        travelling = false; var paid = wallet.Before!.Value - wallet.After;
        if (paid <= 0 || quantity.Place is not { } place || !prices.Contains((place.Territory, paid))) return false;
        Found++; return true;
    }
}

/// <summary>What the repair list shows. Only the total proves anything. The rest is for the report the user can copy.</summary>
public readonly record struct RepairList(long Total, bool Active = true, bool Every = false, int Category = 0, int Shown = 0);

/// <summary>Follows the total of the open repair list. A payment is proven when that total falls by exactly the gil that was paid,
/// or when the whole total was paid and the game says that something was repaired, or the list then shows another total.</summary>
public sealed class RepairTracker(long ticksPerSecond)
{
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<(long Total, long Seen)> totals = [];
    private readonly List<CaptureEnvelope> open = [];
    private long? told;
    private readonly Queue<string> trace = new();
    private RepairList? last;
    private long traced;

    public int Totals { get; private set; }
    public int Notices { get; private set; }
    public int Found { get; private set; }

    /// <summary>"Repaired this item", "repaired this item" of the other window, and "repaired this many items".</summary>
    public static bool IsNotice(uint message) => message is 1385 or 4168 or 1388;
    public void Reset() { totals.Clear(); open.Clear(); told = null; }
    public void Told(long ticks, uint message = 0) { told = ticks; Notices++; Trace($"N{message}", ticks); }

    /// <summary>The last steps in order, each with the milliseconds since the one before: list (total/window/every/category/count), closed list, notification, payment and proof.</summary>
    public string Steps => string.Join(' ', trace);
    private void Trace(string step, long ticks)
    {
        trace.Enqueue(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(traced == 0 ? 0 : Math.Clamp((ticks - traced) * 1000 / frequency, 0, 99_999))}{step}")); traced = ticks; while (trace.Count > 40) trace.Dequeue();
    }

    /// <param name="list">Null while no repair list is open.</param>
    public void Observe(RepairList? list, long ticks)
    {
        if (list != last) { Trace(list is { } seen ? $"T{seen.Total}/{(seen.Active ? 1 : 0)}/{(seen.Every ? 1 : 0)}/{seen.Category}/{seen.Shown}" : "C", ticks); last = list; }
        if (list?.Total is >= 0 and <= RetainerGilMove.MaximumGil and var value)
        {
            if (totals.Count > 0 && totals[^1].Total == value) totals[^1] = (value, ticks);
            else { totals.Add((value, ticks)); if (value > 0) Totals++; }
        }
        totals.RemoveAll(row => ticks - row.Seen > 3 * frequency); while (totals.Count > 32) totals.RemoveAt(0);
    }

    public void Paid(CaptureEnvelope quantity)
    {
        if (GilPayment.Crossed(quantity) || ReadEvidence.Wallet(quantity) is not { } wallet || wallet.After >= wallet.Before) return;
        if (last is not null || totals.Count > 0) Trace($"P{wallet.Before - wallet.After}", quantity.MonotonicTicks);
        if (totals.Count > 0 && open.Count < 8) open.Add(quantity);
    }

    /// <summary>The list, the notification and the wallet can change some frames apart. After a second a payment stays unknown.</summary>
    public CaptureEnvelope? Take(long ticks)
    {
        for (var i = 0; i < open.Count; i++)
        {
            var quantity = open[i];
            if (Proven(quantity)) { open.RemoveAt(i); Found++; Trace("F", ticks); return quantity; }
            if (ticks - quantity.MonotonicTicks > frequency) open.RemoveAt(i--);
        }
        return null;
    }

    private bool Proven(CaptureEnvelope quantity)
    {
        var wallet = ReadEvidence.Wallet(quantity)!; var paid = wallet.Before!.Value - wallet.After; var from = quantity.MonotonicTicks - 2 * frequency;
        for (var i = 0; i < totals.Count; i++)
        {
            if (totals[i].Seen < from) continue;
            if (totals[i].Total == paid && (told >= from || i < totals.Count - 1)) { told = null; totals.RemoveRange(0, i + 1); return true; }
            for (var j = i + 1; j < totals.Count; j++)
                if (totals[i].Total - totals[j].Total == paid) { totals.RemoveRange(0, i + 1); return true; }
        }
        return false;
    }
}
