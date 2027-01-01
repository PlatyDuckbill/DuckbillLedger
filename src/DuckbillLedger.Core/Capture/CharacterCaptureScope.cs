using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public enum ScopeObservation { NeverObserved, LastKnown, Gap, Unverified, NotInGame }
public sealed record CaptureScopeDomain(LedgerDomain Domain, bool Supported, ScopeObservation Observation, CoverageItem? Stored)
{
    /// <summary>Seen before, and the game shows it again only where it can be opened. A failed read or save is not that.</summary>
    public bool LastSeen => Observation == ScopeObservation.Gap && LedgerViews.IsSeenAtPlace(Domain) && Stored is { } stored &&
        !stored.Reason.Contains("failed", StringComparison.Ordinal) && !stored.Reason.Contains("rejected", StringComparison.Ordinal);
    /// <summary>Key items say nothing about money, so a missing read is only named in the whole list.</summary>
    public bool NeedsReview => Observation is not (ScopeObservation.LastKnown or ScopeObservation.NotInGame) && !LastSeen &&
        !(Observation == ScopeObservation.NeverObserved && Domain.Kind == "character" && Domain.Container == 2004);
}
public sealed record CharacterCaptureScopeSnapshot(ImmutableArray<CaptureScopeDomain> Domains, bool LocationFiltered,
    int Supported, int LastKnown, int NeverObserved, int Gaps, int Unverified, int AdditionalRecorded, int NotInGame = 0)
{
    /// <summary>These are part of the gaps, which stay as they were saved.</summary>
    public int LastSeen => Domains.Count(d => d.Supported && d.LastSeen);
}

/// <summary>Current supported body domains, interpreted against a saved query snapshot. This is
/// a read-only view, not historical evidence, a receipt, or a claim about unsupported storage.</summary>
public static class CharacterCaptureScope
{
    public const string Profile = "character-supported-domains/v1";
    public static ImmutableArray<int> Containers { get; } = Enumerable.Range(0, 4)
        .Concat([2000, 2001, 1000, 2004, CharacterCabinetProjector.Container, CharacterDresserProjector.Container])
        .Concat(CharacterArmouryProjector.Containers)
        .Concat(CharacterCurrencyContracts.All.Select(c => CharacterCurrencyProjector.WalletContainer(c.ItemId)))
        .Order().ToImmutableArray();

    public static CharacterCaptureScopeSnapshot Build(CharacterKey character, DashboardSnapshot dashboard, string? location = null)
    {
        if (!character.IsValid) throw new ArgumentException("Valid ledger character required.");
        ArgumentNullException.ThrowIfNull(dashboard);
        var selected = location is null ? (LedgerDomain?)null : LedgerKeys.ParseDomain(location);
        if (selected is { IsValid: false }) throw new ArgumentException("Invalid location filter.");
        if (dashboard.Coverage.IsDefault || dashboard.Coverage.Length > 128) throw new ArgumentException("Invalid saved domain coverage.");
        var expected = Containers.Select(c => new LedgerDomain("character", character.ContentId, c))
            .Where(d => selected is null || d == selected.Value).ToHashSet();
        var stored = dashboard.Coverage.Where(c => selected is null || c.Domain == selected.Value).ToDictionary(c => c.Domain);
        // Most characters never have most of these currencies, so one counts only after it was seen.
        expected.UnionWith(stored.Keys.Where(d => d.Kind == "character" && d.OwnerId == character.ContentId && CharacterCurrencyProjector.TryWallet(d.Container, out _)));
        var rows = expected.Union(stored.Keys).ToHashSet();
        // A valid explicit filter outside the current registry must still say never observed;
        // absence in this snapshot cannot become a known empty location.
        if (selected is { } domain) rows.Add(domain);
        var result = rows.OrderBy(d => d.Kind, StringComparer.Ordinal).ThenBy(d => d.OwnerId).ThenBy(d => d.Container).Select(d =>
        {
            stored.TryGetValue(d, out var entry);
            var state = entry is null ? ScopeObservation.NeverObserved : entry.Coverage switch
            {
                DomainCoverage.LastKnown => ScopeObservation.LastKnown,
                DomainCoverage.Gap => ScopeObservation.Gap,
                _ => ScopeObservation.Unverified,
            };
            return new CaptureScopeDomain(d, expected.Contains(d), state, entry);
        }).ToImmutableArray();
        return new(result, selected is not null, expected.Count,
            result.Count(d => d.Supported && d.Observation == ScopeObservation.LastKnown),
            result.Count(d => d.Supported && d.Observation == ScopeObservation.NeverObserved),
            result.Count(d => d.Supported && d.Observation == ScopeObservation.Gap),
            result.Count(d => d.Supported && d.Observation == ScopeObservation.Unverified),
            result.Count(d => !d.Supported && d.Stored is not null));
    }

    /// <summary>Currencies without a row in the loaded wallet of the game. A failed read, a mismatch
    /// or a wallet in which nothing was accepted does not show that a row is absent.</summary>
    public static ImmutableArray<uint> AbsentWallets(ReadbackDiagnostics? readback) =>
        readback is null || readback.Wallets.IsDefault || !readback.Wallets.Any(w => w.Issue == ReadbackIssue.Accepted) ? [] :
        [.. readback.Wallets.Where(w => w.Issue == ReadbackIssue.MissingPhysicalRow).Select(w => w.ItemId).Distinct().Order()];

    /// <summary>For display while this character is being recorded. Only never observed currencies
    /// change; saved quantities and gaps stay as they are, and nothing becomes zero.</summary>
    public static CharacterCaptureScopeSnapshot WithAbsentWallets(CharacterCaptureScopeSnapshot scope, CharacterKey character, ImmutableArray<uint> absent)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (absent.IsDefaultOrEmpty) return scope;
        var rows = scope.Domains.Select(d => d.Supported && d.Observation == ScopeObservation.NeverObserved && d.Domain.Kind == "character" &&
            d.Domain.OwnerId == character.ContentId && CharacterCurrencyProjector.TryWallet(d.Domain.Container, out var id) && absent.Contains(id)
                ? d with { Observation = ScopeObservation.NotInGame } : d).ToImmutableArray();
        var count = rows.Count(d => d.Observation == ScopeObservation.NotInGame) - scope.NotInGame;
        return count == 0 ? scope : scope with { Domains = rows, NeverObserved = scope.NeverObserved - count, NotInGame = scope.NotInGame + count };
    }
}
