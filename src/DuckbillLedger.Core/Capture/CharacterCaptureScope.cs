using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public enum ScopeObservation { NeverObserved, LastKnown, Gap, Unverified }
public sealed record CaptureScopeDomain(LedgerDomain Domain, bool Supported, ScopeObservation Observation, CoverageItem? Stored);
public sealed record CharacterCaptureScopeSnapshot(ImmutableArray<CaptureScopeDomain> Domains, bool LocationFiltered,
    int Supported, int LastKnown, int NeverObserved, int Gaps, int Unverified, int AdditionalRecorded);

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
}
