using System.Collections.Immutable;
using System.Text;

namespace DuckbillLedger.Core.Diagnostics;

public enum RetainerReceiveKind { Context, Item, Update, Currency, Symbolic }
// No packet pointers, game objects, item/actor/retainer IDs or payload bytes enter this DTO.
public readonly record struct RetainerReceiveValue(RetainerReceiveKind Kind, uint ContextId, int Container,
    int Slot, bool Empty, bool ValueUnknown, bool SymbolicTarget, bool OnFramework, long MonotonicTicks, int GilOwners = RetainerReceiveStep.NotCompared);
public sealed record RetainerReceiveRow(long Epoch, int CandidateAlias, bool MenuVisible, RetainerReceiveKind Kind,
    uint ContextId, int Container, long Packets, int UniqueSlots, int FirstSlot, int LastSlot, long EmptySlots,
    long UnknownValues, long OtherThread, long FirstMono, long LastMono, bool SymbolicTarget);
/// <summary>Records of one kind and place that arrived directly after each other.</summary>
public readonly record struct RetainerReceivePart(RetainerReceiveKind Kind, uint ContextId, int Container, long Records, int GilOwners);
/// <summary>Everything that arrived while the same retainer and menu state were sampled, in order of arrival.</summary>
public sealed record RetainerReceiveStep(long Epoch, int CandidateAlias, bool MenuVisible, long FirstMono, long LastMono,
    long Records, long OmittedRecords, ImmutableArray<RetainerReceivePart> Parts)
{
    public const int MaximumSteps = 64, MaximumParts = 96;
    /// <summary>GilOwners: bit n is set if the listed gil of retainer alias n equals the delivered gil. Bit 0 stands
    /// for a retainer that was not selected yet. Amounts never leave the comparison.</summary>
    public const int NotCompared = -1;
}
public readonly record struct RetainerReceiveTotal(RetainerReceiveKind Kind, long Records, long EmptySlots,
    long UnknownValues, long OtherThread);
public sealed record RetainerReceiveSnapshot(bool Accepting, long Accepted, long Processed, long Pending,
    long Dropped, long Stale, long Invalid, long Reordered, ImmutableArray<RetainerReceiveRow> Rows,
    long EvictedGroups = 0, long EvictedRecords = 0, ImmutableArray<RetainerReceiveTotal> Totals = default,
    ImmutableArray<RetainerReceiveStep> Steps = default, long OmittedSteps = 0)
{
    public static RetainerReceiveSnapshot Empty { get; } = new(false, 0, 0, 0, 0, 0, 0, 0, []);
}

public static class RetainerReceiveReport
{
    public static string Create(RetainerReceiveSnapshot s)
    {
        var output = new StringBuilder("RetainerReceive/v3; diagnostic-only; ReceiptAdapter=unavailable; DurableHistory=false\n" +
            "Observation=before-original; Candidate=framework-context-not-packet-owner; Epoch=sampled-menu-context-not-receipt; ContextId=meaning-unverified\n" +
            "UniqueSlots=observed-slots-not-completion; nested-handlers-may-repeat; Mono=local-callback-time\n" +
            "Step=same-sampled-retainer-and-menu; Order=arrival; Kind+Container x Records @ContextId; Gil=retainers-whose-listed-gil-equals-delivered-gil(0=not-selected-yet)-not-owner-proof\n");
        output.AppendLine(FormattableString.Invariant($"Accepting={s.Accepting} Accepted={s.Accepted} Processed={s.Processed} Pending={s.Pending} Dropped={s.Dropped} Stale={s.Stale} Invalid={s.Invalid} Reordered={s.Reordered} EvictedGroups={s.EvictedGroups} EvictedRecords={s.EvictedRecords}"));
        output.AppendLine(FormattableString.Invariant($"Totals=all-processed-run; Context=managed-markers; OmittedSteps={s.OmittedSteps}"));
        if (!s.Totals.IsDefault) foreach (var t in s.Totals)
            output.AppendLine(FormattableString.Invariant($"Total Kind={t.Kind} Records={t.Records} Empty={t.EmptySlots} Unknown={t.UnknownValues} OtherThread={t.OtherThread}"));
        if (!s.Steps.IsDefault) foreach (var r in s.Steps)
            output.AppendLine(FormattableString.Invariant($"Step E={r.Epoch} R{r.CandidateAlias} Menu={r.MenuVisible} Mono={r.FirstMono}..{r.LastMono} Records={r.Records} Omitted={r.OmittedRecords} Order={string.Join(',', r.Parts.Select(Part))}"));
        return output.ToString();
    }

    private static string Part(RetainerReceivePart p) => FormattableString.Invariant($"{p.Kind.ToString()[0]}{p.Container}x{p.Records}@{p.ContextId}") +
        (p.GilOwners == RetainerReceiveStep.NotCompared ? "" : "[Gil=" + (p.GilOwners == 0 ? "none" : string.Join('+', Enumerable.Range(0, 11).Where(n => (p.GilOwners & 1 << n) != 0).Select(n => "R" + n))) + "]");
}
