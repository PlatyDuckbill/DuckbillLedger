using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Both sides of one deposit or withdrawal, read together: what the character lost is exactly what the open retainer got.
/// Numbers and the retainer's own ID only. This proves where the gil went, not a server receipt.</summary>
public sealed record RetainerGilMove(ObservationId Id, Guid Receipt, ulong Retainer, long WalletBefore, long WalletAfter,
    long RetainerBefore, long RetainerAfter, DateTimeOffset ObservedAt, long MonotonicTicks) : IReadEvidence
{
    /// <summary>The saved original. It is evidence for a source, so it is kept and linked like a saved game notification.</summary>
    public const string Contract = "retainer-gil/v1";
    /// <summary>The classification of a wallet change that this move explains.</summary>
    public const string Version = "quantity-retainer-gil/v1";
    public const long MaximumGil = 999_999_999;
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    AssetKey IReadEvidence.Explains => Gil;
    string IReadEvidence.Classification => Version;

    public bool IsValid() => Id.IsValid && Id.Source == CauseLogContracts.LogSource && Receipt != Guid.Empty && Retainer != 0 && MonotonicTicks >= 0 &&
        WalletBefore is >= 0 and <= MaximumGil && WalletAfter is >= 0 and <= MaximumGil && RetainerBefore is >= 0 and <= MaximumGil && RetainerAfter is >= 0 and <= MaximumGil &&
        WalletBefore != WalletAfter && WalletBefore + RetainerBefore == WalletAfter + RetainerAfter;

    public CaptureEnvelope Original(CharacterKey character) =>
        ReadEvidence.Save(this, character, Contract);

    /// <summary>Null: not an unchanged original of this kind.</summary>
    public static RetainerGilMove? Read(CaptureEnvelope? original) => ReadEvidence.Read<RetainerGilMove>(original, Contract);

    /// <summary>The saved wallet change starts and ends at exactly the balances that were read together with the retainer.</summary>
    public bool Matches(CaptureEnvelope quantity) => ReadEvidence.Wallet(quantity) is { } wallet && quantity.Id.Session == Id.Session &&
        wallet.Before == WalletBefore && wallet.After == WalletAfter;

    public CaptureEnvelope Build(CaptureEnvelope quantity, ObservationId id)
    {
        if (!Matches(quantity)) throw new ArgumentException("The wallet change is not this move.", nameof(quantity));
        var change = WalletAfter - WalletBefore; const string evidence = "wallet and open retainer read together; their sum did not change; estimated, not a server transaction receipt";
        return new(quantity.Character, id, quantity.ObservedAt, quantity.MonotonicTicks, Version, evidence, [],
            [new(new("character", quantity.Character.ContentId, 2000), Gil, ReadEvidence.Wallet(quantity)!.Name, true, FlowKind.Transfer, Math.Abs(change), Confidence.Estimated,
                true, evidence, change < 0, Receipt, 0, FlowCause.RetainerTransfer, quantity.Id.ToString(), Id.ToString())]);
    }
}

public readonly record struct RetainerGilChange(ulong Retainer, long WalletBefore, long WalletAfter, long RetainerBefore, long RetainerAfter, DateTimeOffset At, long Ticks);

/// <summary>Follows the character's gil and the open retainer's gil in the same reads. The two sides may arrive some frames apart.
/// Anything that does not end with the same sum within a second is not a move.</summary>
public sealed class RetainerGilTracker(long ticksPerSecond)
{
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private ulong owner;
    private long wallet, retainer, since;
    private DateTimeOffset sinceAt;
    private bool waiting;

    public void Reset() { owner = 0; waiting = false; }

    /// <param name="current">The retainer whose containers are proven to be open, or zero.</param>
    public RetainerGilChange? Observe(ulong current, long walletGil, long retainerGil, DateTimeOffset at, long ticks)
    {
        if (current == 0) { Reset(); return null; }
        if (current != owner) { owner = current; wallet = walletGil; retainer = retainerGil; waiting = false; return null; }
        if (walletGil == wallet && retainerGil == retainer) { waiting = false; return null; }
        if (!waiting) { waiting = true; since = ticks; sinceAt = at; }
        if (walletGil != wallet && walletGil + retainerGil == wallet + retainer && ticks - since <= frequency)
        {
            var change = new RetainerGilChange(owner, wallet, walletGil, retainer, retainerGil, sinceAt, since);
            wallet = walletGil; retainer = retainerGil; waiting = false; return change;
        }
        if (ticks - since > frequency) { wallet = walletGil; retainer = retainerGil; waiting = false; }
        return null;
    }
}
