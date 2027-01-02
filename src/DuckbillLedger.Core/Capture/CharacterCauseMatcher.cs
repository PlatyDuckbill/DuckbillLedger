using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public sealed record CauseMatchStatus(int Quantities, int Logs, long Matched, long Unmatched, long Ambiguous, long Dropped) { public int Moves { get; init; } }

/// <summary>Conservative bounded matching, never quantity application. Whole matching windows
/// settle before claiming evidence; only an exact full craft may select its actor-bearing channel
/// over one corresponding supplementary channel. Distinct transformation notifications may
/// explain disjoint assets independently; they never form one complete reward receipt.
/// Ambiguous logs are never recycled.</summary>
public sealed class CharacterCauseMatcher(long ticksPerSecond)
{
    public const int Capacity = 128;
    public const long MaximumBytes = 8 * 1024 * 1024;
    private sealed class PendingLog(CauseLog value) { public CauseLog Value = value; public bool Blocked; }
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<CaptureEnvelope> quantities = [];
    private readonly List<PendingLog> logs = [];
    private sealed class PendingMove(IReadEvidence value) { public IReadEvidence Value = value; public bool Blocked; }
    private readonly List<PendingMove> moves = [];
    // Records that nothing explained. What an item teaches can become known a moment later than the others wait.
    private readonly List<CaptureEnvelope> unexplained = [];
    private LedgerSession session;
    private long sequence, matched, unmatched, ambiguous, dropped;

    public CauseMatchStatus Status => new(quantities.Count, logs.Count, matched, unmatched, ambiguous, dropped) { Moves = moves.Count };
    public void Begin(LedgerSession value)
    {
        if (!value.IsValid) throw new ArgumentException("Valid session required.");
        session = value; quantities.Clear(); logs.Clear(); moves.Clear(); unexplained.Clear(); sequence = matched = unmatched = ambiguous = dropped = 0;
    }
    public void Invalidate() { dropped += quantities.Count + logs.Count + moves.Count; quantities.Clear(); logs.Clear(); moves.Clear(); unexplained.Clear(); }

    public bool AddQuantity(CaptureEnvelope value)
    {
        if (!value.IsValid || value.Id.Session != session.Id || value.Character != session.Character ||
            value.Id.Source is not (CharacterInventoryProjector.Source or CharacterKeyItemsProjector.Source or CharacterArmouryProjector.Source or CharacterCurrencyProjector.Source) || value.Updates.IsEmpty) return false;
        if (value.Updates.Any(u => u.IsBaseline || !u.Verified)) { Invalidate(); return false; }
        if (quantities.Any(q => q.Id == value.Id)) return true;
        if (quantities.Count >= Capacity || value.EstimatedBytes + quantities.Sum(q => q.EstimatedBytes) > MaximumBytes)
        { Invalidate(); dropped++; return false; }
        quantities.Add(value); return true;
    }
    public bool AddLog(CauseLog value)
    {
        if (!CauseLogContracts.IsValid(value) || value.Id.Session != session.Id) return false;
        if (logs.Any(l => l.Value.Id == value.Id || l.Value.Receipt == value.Receipt)) return true;
        if (logs.Count >= Capacity) { Invalidate(); dropped++; return false; }
        logs.Add(new(value)); return true;
    }

    public bool AddMove(IReadEvidence value)
    {
        if (value is null || !value.IsValid() || value.Id.Session != session.Id) return false;
        if (moves.Any(m => m.Value.Id == value.Id || m.Value.Receipt == value.Receipt)) return true;
        if (moves.Count >= Capacity) { Invalidate(); dropped++; return false; }
        moves.Add(new(value)); return true;
    }

    public ImmutableArray<CaptureEnvelope> Advance(long now)
    {
        var results = ImmutableArray.CreateBuilder<CaptureEnvelope>(); Late(now, results);
        var ready = quantities.Where(q => now >= q.MonotonicTicks && (now - q.MonotonicTicks) / (double)frequency >= 2).ToArray();
        if (ready.Length == 0) { Expire(now); return results.ToImmutable(); }
        // The message that an item was used is part of what an opened item already says.
        foreach (var move in moves.Where(move => !move.Blocked && move.Value is ItemOpened))
            if (quantities.Any(move.Value.Matches))
                foreach (var said in logs.Where(log => ((ItemOpened)move.Value).Absorbs(log.Value) && Math.Abs(log.Value.MonotonicTicks - move.Value.MonotonicTicks) / (double)frequency <= 1)
                    .GroupBy(log => log.Value.LogId).Select(same => same.MinBy(log => Math.Abs(log.Value.MonotonicTicks - move.Value.MonotonicTicks))!).ToArray()) logs.Remove(said);
        // Build the entire candidate graph first, including younger quantity observations.
        foreach (var log in logs.Where(log => CauseLogContracts.Cause(log.Value.LogId) == FlowCause.DesynthesisInput))
        {
            var relevant = quantities.Where(q => Math.Abs(q.MonotonicTicks - log.Value.MonotonicTicks) / (double)frequency <= 1 &&
                q.Updates.Any(update => update.Values.Any(value => value.Asset == log.Value.Asset && value.Before != value.After))).ToArray();
            if (relevant.Any(q => q.Id.Source == CharacterArmouryProjector.Source) && relevant.Any(q =>
                q.Updates.Any(update => update.Values.Any(value => value.Asset == log.Value.Asset && value.Before < value.After))))
                log.Blocked = true; // Persist beyond expiry of an older opposite movement.
        }
        var pairs = quantities.SelectMany(q => logs.Where(l => Compatible(q, l.Value)).Select(l => (Q: q, L: l))).ToArray();
        var bonusSets = new Dictionary<ObservationId, PendingLog[]>();
        foreach (var q in quantities)
        {
            var money = logs.Where(log => MoneyBonusSet.TouchesGil(log.Value) &&
                Math.Abs(q.MonotonicTicks - log.Value.MonotonicTicks) / (double)frequency <= 1).ToArray();
            var members = money.Where(log => MoneyBonusSet.IsMember(log.Value)).ToArray();
            var bonuses = members.Where(log => MoneyBonusSet.IsLocalBonus(log.Value)).ToArray();
            if (bonuses.Length > MoneyBonusSet.BonusKinds && MoneyBonusSet.TryWallet(q, out _, out _))
            {
                foreach (var log in money.Concat(pairs.Where(pair => pair.Q.Id == q.Id).Select(pair => pair.L))) log.Blocked = true;
                continue;
            }
            // Every notification must take part. The bonuses alone also claim this increase when
            // they add up to it, so an unexplained generic amount cannot win against them.
            var whole = MoneyBonusSet.Matches(q, members.Select(log => log.Value).ToArray());
            if (!whole && !MoneyBonusSet.Matches(q, bonuses.Select(log => log.Value).ToArray())) continue;
            var claimed = whole ? members : bonuses;
            bonusSets.Add(q.Id, claimed);
            // Extra gil-related notifications make the proposed allocation ambiguous. Do
            // not select a subset or fall back to a competing scalar notification.
            if (money.Length != claimed.Length)
                foreach (var log in money.Concat(pairs.Where(pair => pair.Q.Id == q.Id).Select(pair => pair.L))) log.Blocked = true;
        }
        var graph = pairs.Select(pair => (pair.Q.Id, pair.L)).Concat(bonusSets.SelectMany(set => set.Value.Select(log => (set.Key, log))));
        foreach (var group in graph.GroupBy(edge => edge.Item2))
            if (group.Select(edge => edge.Item1).Distinct().Count() != 1) group.Key.Blocked = true;
        // A move needs the same balances before and after. Repeated deposits can have them twice, but not within a second.
        var movePairs = quantities.SelectMany(q => moves.Where(m => Math.Abs(q.MonotonicTicks - m.Value.MonotonicTicks) / (double)frequency <= 1 && m.Value.Matches(q)).Select(m => (Q: q, M: m))).ToArray();
        foreach (var group in movePairs.GroupBy(pair => pair.M)) if (group.Count() != 1) group.Key.Blocked = true;
        foreach (var q in ready)
        {
            var moved = movePairs.Where(pair => pair.Q.Id == q.Id).Select(pair => pair.M).ToArray();
            if (moved.Length > 0)
            {
                // A notification that explains the same asset leaves both unproven. Different items of one record can each have their own.
                var rivals = pairs.Where(pair => pair.Q.Id == q.Id && moved.Any(move => ReadEvidence.Rivals(pair.L.Value, move.Value.Explains))).Select(pair => pair.L)
                    .Concat(moved.Any(move => move.Value.Explains == new AssetKey(AssetNamespace.Item, 1)) ? bonusSets.GetValueOrDefault(q.Id) ?? [] : []).ToArray();
                if (moved.All(move => !move.Blocked) && moved.Select(move => move.Value.Explains).Distinct().Count() == moved.Length && rivals.Length == 0)
                {
                    foreach (var move in moved) { results.Add(move.Value.Build(q, new(session.Id, CauseLogContracts.FlowSource, ++sequence))); matched++; moves.Remove(move); }
                    if (!bonusSets.ContainsKey(q.Id) && !pairs.Any(pair => pair.Q.Id == q.Id)) { quantities.Remove(q); continue; }
                }
                else
                {
                    ambiguous++; foreach (var move in moved) move.Blocked = true;
                    foreach (var log in rivals) log.Blocked = true;
                    quantities.Remove(q); continue;
                }
            }
            var candidates = pairs.Where(p => p.Q.Id == q.Id).Select(p => p.L).ToArray();
            if (bonusSets.TryGetValue(q.Id, out var bonuses))
            {
                // The reward of a duty can arrive with its gil in one read. An item says nothing about gil, so both keep their own notifications.
                // The gil comes first: the writer proves it again with the items still beside it.
                if ((candidates.Length == 0 || ItemsBeside(candidates)) && bonuses.All(log => !log.Blocked))
                {
                    results.Add(MoneyBonusSet.Build(q, bonuses.Select(log => log.Value).ToArray(), new(session.Id, CauseLogContracts.FlowSource, ++sequence)));
                    matched++;
                    foreach (var log in bonuses) logs.Remove(log);
                    foreach (var item in candidates) { results.Add(Build(q, item.Value, independent: true)); matched++; logs.Remove(item); }
                }
                else { ambiguous++; foreach (var log in bonuses.Concat(candidates)) log.Blocked = true; }
                quantities.Remove(q);
                continue;
            }
            var selected = candidates.Length == 1 && !candidates[0].Blocked ? candidates[0] : CraftPrimary(q, candidates) ?? Named(candidates);
            if (selected is not null)
            {
                results.Add(Build(q, selected.Value)); matched++;
                // Raw logs were already persisted separately. Retire both candidate channels;
                // the supplementary notification must not be reused for another quantity.
                foreach (var candidate in candidates) logs.Remove(candidate);
            }
            else if (IndependentItems(candidates))
            {
                foreach (var candidate in candidates)
                {
                    results.Add(Build(q, candidate.Value, independent: true)); matched++;
                    logs.Remove(candidate);
                }
            }
            else
            {
                if (candidates.Length > 0) { ambiguous++; foreach (var candidate in candidates) candidate.Blocked = true; }
                else { unmatched++; if (unexplained.Count >= 64) unexplained.RemoveAt(0); unexplained.Add(q); }
            }
            quantities.Remove(q);
        }
        Expire(now);
        return results.ToImmutable();
    }

    private void Late(long now, ImmutableArray<CaptureEnvelope>.Builder results)
    {
        foreach (var move in moves.Where(move => !move.Blocked && move.Value is ItemLearned or ItemOpened).ToArray())
        {
            if (unexplained.FirstOrDefault(move.Value.Matches) is not { } q) continue;
            results.Add(move.Value.Build(q, new(session.Id, CauseLogContracts.FlowSource, ++sequence))); matched++; unmatched--; moves.Remove(move); unexplained.Remove(q);
        }
        unexplained.RemoveAll(q => (now - q.MonotonicTicks) / (double)frequency > ItemOpenedTracker.LongestAppraisal + 3);
    }

    private void Expire(long now)
    {
        logs.RemoveAll(l => now >= l.Value.MonotonicTicks && (now - l.Value.MonotonicTicks) / (double)frequency > 3);
        moves.RemoveAll(m => now >= m.Value.MonotonicTicks && (now - m.Value.MonotonicTicks) / (double)frequency > 3);
    }

    private static bool ItemsBeside(PendingLog[] candidates) => candidates.All(candidate => !candidate.Blocked && !MoneyBonusSet.TouchesGil(candidate.Value) && CauseLogContracts.Cause(candidate.Value.LogId) == FlowCause.ItemObtained) &&
        candidates.Select(candidate => candidate.Value.Asset).Distinct().Count() == candidates.Length;

    // Different items that were received together, also with gil, have a notification each. So have the things that two players gave each other.
    private static bool IndependentItems(PendingLog[] candidates) => candidates.Length > 1 && candidates.All(candidate => !candidate.Blocked) &&
        (candidates.All(candidate => CauseLogContracts.Cause(candidate.Value.LogId) is
            FlowCause.DesynthesisInput or FlowCause.ReductionInput or FlowCause.DesynthesisResult or FlowCause.ReductionResult) ||
            candidates.All(candidate => CauseLogContracts.Cause(candidate.Value.LogId) is FlowCause.ItemObtained or FlowCause.GilObtained or FlowCause.ServerBonus or
                FlowCause.RouletteBonus or FlowCause.AdventurerBonus or FlowCause.FirstTimeBonus) ||
            candidates.All(candidate => CauseLogContracts.Cause(candidate.Value.LogId) is FlowCause.ItemHandedOver or FlowCause.Received)) &&
        candidates.Select(candidate => candidate.Value.Asset).Distinct().Count() == candidates.Length;

    // The message that names where an item came from says more than the plain one about the same item and count.
    private static PendingLog? Named(PendingLog[] candidates) => candidates is [var a, var b] && !a.Blocked && !b.Blocked && a.Value.Asset == b.Value.Asset && a.Value.Quantity == b.Value.Quantity &&
        (CauseLogContracts.NamesArrival(a.Value.LogId) ? (a, b) : (b, a)) is var (named, plain) &&
        // Two different messages can also say the same thing: used and used up, caught and caught.
        (CauseLogContracts.NamesArrival(named.Value.LogId) && CauseLogContracts.Cause(plain.Value) == FlowCause.ItemObtained ||
            named.Value.LogId != plain.Value.LogId && CauseLogContracts.Cause(named.Value) == CauseLogContracts.Cause(plain.Value) && CauseLogContracts.Cause(plain.Value) is FlowCause.ItemUse or FlowCause.FishCaught) ? named : null;

    private static PendingLog? CraftPrimary(CaptureEnvelope q, PendingLog[] candidates)
    {
        if (candidates.Length != 2 || candidates.Any(candidate => candidate.Blocked)) return null;
        var primary = candidates.FirstOrDefault(candidate => candidate.Value.LogId is 1156 or 1157);
        if (primary is null) return null;
        var supplementary = candidates.Single(candidate => candidate != primary);
        var a = primary.Value; var b = supplementary.Value;
        // These are different validated message formats, not duplicate receipts. Prefer the
        // Local actor-bearing format only for its corresponding scalar/quantity format and
        // identical immutable recipe snapshot, with every input/result actually observed.
        // Graph degree checks above still cover BOTH channels and all younger quantities.
        if (a.Actor != CauseActor.Local || b.LogId != a.LogId + 2 || a.Asset != b.Asset || a.Quantity != b.Quantity ||
            a.CraftRecipe is not { } recipe || b.CraftRecipe is not { } other || recipe.Recipe != other.Recipe ||
            recipe.Result != other.Result || recipe.Amount != other.Amount || !recipe.Ingredients.SequenceEqual(other.Ingredients) ||
            !CraftRecipeMatch.TryMatch(q, a, out _) || !CraftRecipeMatch.TryMatch(q, b, out _)) return null;
        return primary;
    }

    private bool Compatible(CaptureEnvelope q, CauseLog log)
    {
        if (Math.Abs(q.MonotonicTicks - log.MonotonicTicks) / (double)frequency > 1) return false;
        return CauseQuantityMatch.Matches(q, log);
    }

    private CaptureEnvelope Build(CaptureEnvelope q, CauseLog log, bool independent = false)
    {
        if (CraftRecipeMatch.TryMatch(q, log, out var parts))
        {
            var craftEvidence = $"cause=Crafting; LogMessage={log.LogId}; recipe={log.CraftRecipe!.Recipe}; result={LedgerKeys.Asset(log.Asset)}/{log.Quantity}; complete single-frame ingredients/crystals/result match; static recipe copied in original log; estimated, not a server transaction receipt";
            return new(session.Character, new(session.Id, CauseLogContracts.FlowSource, ++sequence), q.ObservedAt, q.MonotonicTicks,
                CraftRecipeMatch.Version, craftEvidence, [], parts.Select((part, ordinal) => new FlowLeg(part.Domain, part.Asset, part.Name, part.IsCurrency,
                    FlowKind.Conversion, Math.Abs(part.Delta), Confidence.Estimated, true, craftEvidence, part.Delta < 0, log.Receipt, ordinal,
                    FlowCause.Crafting, q.Id.ToString(), log.Id.ToString())).ToImmutableArray());
        }
        var cause = CauseLogContracts.Cause(log);
        // An obtain message confirms receipt into the body, not previous ownership/location.
        // Keep possible withdrawals/internal moves out of confirmed acquisition totals.
        // Only this message says that the own character used the item.
        var confidence = cause == FlowCause.ItemUse && log.LogId == 535 ? Confidence.Confirmed : Confidence.Estimated;
        var secondary = CauseLogContracts.SecondaryAsset(log);
        var evidence = $"cause={cause}; LogMessage={log.LogId}; actor={log.Actor}; item={LedgerKeys.Asset(log.Asset)}; quantity={log.Quantity}; gil={log.Gil}; counter={(secondary is { } other ? LedgerKeys.Asset(other) : "none")}/{CauseLogContracts.SecondaryQuantity(log)}; contract={CauseLogContracts.Expected[log.LogId]}; one-to-one quantity match, +/-1s window settled2s";
        if (log.MeldLosses is { } losses) evidence += $"; reported_meld_losses={losses}; successful_meld_units={(log.LogId == 1201 ? 1 : 0)}";
        if (cause is FlowCause.DesynthesisResult or FlowCause.ReductionResult)
            evidence += "; result notification only; input association and complete reward receipt unknown";
        if (log.Loot) evidence += $"; the item was on the loot list or in an opened coffer of this {(log.Place is { Duty: > 0 } ? "duty" : "area")}";
        if (log.Drop) evidence += "; received right after an enemy that the own party fought was defeated, and not seen in a coffer; the game does not name the enemy";
        if (log.Finish) evidence += "; received when the duty was completed, and not seen in a coffer";
        if (independent) evidence += "; disjoint asset evidence in shared quantity frame; independent receipts, no cross-log event association";
        var flows = ImmutableArray.CreateBuilder<FlowLeg>();
        foreach (var u in q.Updates.OrderBy(u => u.Domain.ToString(), StringComparer.Ordinal))
        foreach (var value in u.Values.OrderBy(v => LedgerKeys.Asset(v.Asset), StringComparer.Ordinal))
        {
            if (value.Asset != log.Asset && value.Asset != secondary) continue;
            var delta = value.After - value.Before!.Value;
            if (delta == 0) continue;
            flows.Add(new(u.Domain, value.Asset, value.Name, value.IsCurrency, CauseLogContracts.Kind(cause, delta < 0),
                Math.Abs(delta), confidence, true, evidence, delta < 0, log.Receipt, flows.Count, cause, q.Id.ToString(), log.Id.ToString()));
        }
        return new(session.Character, new(session.Id, CauseLogContracts.FlowSource, ++sequence), q.ObservedAt,
            q.MonotonicTicks, "quantity-log-match/v1", evidence, [], flows.ToImmutable());
    }
}
