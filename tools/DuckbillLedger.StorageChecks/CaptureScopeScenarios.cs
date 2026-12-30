using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CaptureScopeScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9559);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var all = new HistoryFilter(new(DateTimeOffset.UnixEpoch, at.AddDays(1)));
        var path = Path.Combine(root, "capture-scope", "ledger.db");
        LedgerDomain Domain(int container) => new("character", character.ContentId, container);
        var extra = new LedgerDomain("personal", character.ContentId, 9000);
        CaptureEnvelope Q(long sequence, params DomainUpdate[] updates) => new(character, new(session.Id, "offline-scope-check", sequence),
            at.AddSeconds(sequence), sequence, "offline-scope-check", "explicit offline scope validation", [.. updates], []);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        writer.TryEnqueue(Q(1, new(Domain(2000), 1, true, true, [new(new(AssetNamespace.Item, 1), "gil", true, null, 0)]),
            new(Domain(0), 1, true, true, [new(new(AssetNamespace.Item, 4220), "bag", false, null, 5)]),
            new(extra, 1, true, true, [new(new(AssetNamespace.Item, 4221), "extra", false, null, 9)])));
        writer.TryEnqueue(Q(2, new DomainUpdate(Domain(1), 1, true, false, [new(new(AssetNamespace.Item, 4222), "unverified", false, null, 2)])));
        writer.TryEnqueue(new(character, new(session.Id, "offline-scope-flow", 1), at, 2, "offline-scope-check", "flow without quantity snapshot", [],
            [new(Domain(2004), new(AssetNamespace.EventItem, 2000021), "flow evidence", false, FlowKind.Unknown, 1, Confidence.Unclassified, false, "quantity not observed")]));
        await writer.FlushAsync();
        writer.ReportGap(session, [Domain(0)], "offline observed bag gap"); await writer.FlushAsync();
        var reader = new LedgerReader(path, character, LedgerPurpose.Character);
        var saved = await reader.DashboardAsync(all);
        var historyBefore = await reader.HistoryAsync(all);
        var scope = CharacterCaptureScope.Build(character, saved);
        check(CharacterCaptureScope.Containers.Length == 32 && CharacterCaptureScope.Containers.Distinct().Count() == 32 &&
            CharacterCaptureScope.Containers.Contains(2004) && CharacterCaptureScope.Containers.Contains(1_000_029), "Current capture scope lost supported domains or contains collisions.");
        check(scope is { Supported: 32, LastKnown: 1, NeverObserved: 29, Gaps: 1, Unverified: 1, AdditionalRecorded: 1 } && scope.Domains.Length == 33,
            "Scope conflated never observed, gap, unverified, stored and unsupported areas.");
        check(scope.Domains.Single(d => d.Domain == Domain(2001)) is { Observation: ScopeObservation.NeverObserved, Stored: null } &&
            scope.Domains.Single(d => d.Domain == Domain(2000)).Observation == ScopeObservation.LastKnown && saved.Holdings.Single(h => h.Asset.Id == 1).Quantity == 0,
            "Never-observed crystal domain became known zero or actual zero became unknown.");
        check(scope.Domains.Single(d => d.Domain == extra) is { Supported: false, Observation: ScopeObservation.LastKnown, Stored: not null },
            "Recorded outside-registry domain disappeared or was declared supported.");
        check(scope.Domains.Single(d => d.Domain == Domain(2004)).Observation == ScopeObservation.NeverObserved &&
            (await reader.HistoryAsync(all with { Domain = Domain(2004).ToString() })).Items.Length == 1,
            "Flow-only evidence was confused with a stored quantity snapshot.");
        var onlyGil = CharacterCaptureScope.Build(character, saved, Domain(2000).ToString());
        check(onlyGil is { LocationFiltered: true, Supported: 1, LastKnown: 1, NeverObserved: 0 } && onlyGil.Domains.Length == 1,
            "Location filtering invented missing states for excluded domains.");
        var onlyMissing = CharacterCaptureScope.Build(character, saved, Domain(2001).ToString());
        check(onlyMissing is { Supported: 1, NeverObserved: 1 } && onlyMissing.Domains.Single().Stored is null,
            "Valid unrecorded selected domain lost its unknown state.");
        var outside = CharacterCaptureScope.Build(character, saved, new LedgerDomain("personal", character.ContentId, 9001).ToString());
        check(outside is { Supported: 0, AdditionalRecorded: 0 } && outside.Domains.Single() is { Supported: false, Observation: ScopeObservation.NeverObserved },
            "Unrecorded outside-registry filter became a recorded/supported location.");
        check(saved.Coverage.Length == 4 && (await reader.HistoryAsync(all)).Fence == historyBefore.Fence &&
            (await reader.HistoryAsync(all)).Items.Length == historyBefore.Items.Length, "Read-only scope created fake domains, observations or gaps.");

        var browser = new LedgerBrowser(includeCaptureScope: true); browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation;
        try
        {
            check(browser.State.Error is null && browser.State.CaptureScope is { NeverObserved: 29, Gaps: 1, Unverified: 1 },
                "Saved current capture scope did not reach actual UI browser state.");
            var oldScope = browser.State.CaptureScope!;
            browser.Refresh(new(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1)), ItemId: 999999), false);
            await browser.PendingOperation;
            check(browser.State.Rows.IsEmpty && browser.State.Dashboard!.Holdings.IsEmpty && browser.State.CaptureScope is { LastKnown: 1, NeverObserved: 29 },
                "Empty period/item results were mistaken for unobserved or empty domains.");
            browser.Refresh(all with { Domain = Domain(2000).ToString() }, false); await browser.PendingOperation;
            check(browser.State.CaptureScope is { Supported: 1, LastKnown: 1 } && browser.State.Dashboard!.Holdings.Single().Quantity == 0,
                "Stored known-zero scope differs in related-location browser query.");
            browser.Refresh(all with { Domain = Domain(2001).ToString() }, false); await browser.PendingOperation;
            check(browser.State.CaptureScope is { Supported: 1, NeverObserved: 1 } && browser.State.Dashboard!.Coverage.IsEmpty,
                "Never-observed browser view injected stored coverage.");
            browser.Refresh(all with { Domain = Domain(2004).ToString() }, false); await browser.PendingOperation;
            check(browser.State.CaptureScope is { Supported: 1, NeverObserved: 1 } && browser.State.Rows.Length == 1,
                "Related history without a quantity snapshot became unavailable.");
            browser.ResetFilters(); await browser.PendingOperation;
            check(browser.State.CaptureScope is { Supported: 32, NeverObserved: 29, AdditionalRecorded: 1 }, "Whole-view scope did not recover after selected-location filters.");
            check((await reader.HistoryAsync(all)).Fence == historyBefore.Fence, "Scope browser queries changed raw history.");
            var beforeLiveRefresh = browser.State.CaptureScope;

            writer.TryEnqueue(Q(3, new(Domain(0), 2, true, true, [new(new(AssetNamespace.Item, 4220), "bag", false, null, 5)]),
                new(Domain(1), 2, true, true, []), new(Domain(2001), 1, true, true, [new(new(AssetNamespace.Item, 2), "crystal", true, null, 0)])));
            await writer.FlushAsync();
            check(ReferenceEquals(browser.State.CaptureScope, beforeLiveRefresh), "Manual snapshot changed before a browser refresh.");
            check(browser.RefreshLiveView(new(RecordingPhase.Ready, session, path, writer.Status, null, null)), "Committed live scope did not request an eligible refresh.");
            await browser.PendingOperation;
            check(browser.State.CaptureScope is { LastKnown: 4, NeverObserved: 28, Gaps: 0, Unverified: 0 } &&
                oldScope is { LastKnown: 1, NeverObserved: 29, Gaps: 1 }, "Scope recovery/known-empty domain was lost or old immutable snapshot mutated.");

            var generic = new LedgerBrowser(); generic.Open(path, character, LedgerPurpose.Character); await generic.PendingOperation;
            try
            {
                check(generic.State.CaptureScope is null && generic.State.AssetTotals.Select(t => (t.Asset, t.KnownQuantity, t.Incomplete))
                    .SequenceEqual(browser.State.AssetTotals.Select(t => (t.Asset, t.KnownQuantity, t.Incomplete))),
                    "Scope view changed observed-location sums or opt-out browser behavior.");
            }
            finally { await generic.StopAsync(); }

            var other = new CharacterKey(GameRegion.Korea, 9560);
            var otherSession = new LedgerSession(Guid.NewGuid(), other);
            var otherPath = Path.Combine(root, "capture-scope-other", "ledger.db");
            await using var otherWriter = await LedgerWorkspace.OpenAsync(otherPath, otherSession, LedgerPurpose.Character);
            var otherProjection = new CharacterInventoryProjector(2000); otherProjection.Begin(otherSession);
            otherWriter.TryEnqueue(otherProjection.Project(new(null, 7), at, 1).Observation!); await otherWriter.FlushAsync();
            browser.Open(path, character, LedgerPurpose.Character);
            browser.Open(otherPath, other, LedgerPurpose.Character); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Character == other && browser.State.CaptureScope is { LastKnown: 1, NeverObserved: 31 } &&
                browser.State.CaptureScope.Domains.All(d => d.Domain.OwnerId == other.ContentId), "Cancelled/old character scope leaked into newly selected ledger.");
            var offlinePath = await OfflineFixture.CreateAsync(Path.Combine(root, "capture-scope-offline"));
            browser.Open(offlinePath, OfflineFixture.Character, LedgerPurpose.Offline); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.CaptureScope is null, "Real-character support scope leaked into synthetic offline data.");
        }
        finally { await browser.StopAsync(); }
        Console.WriteLine("Read-only capture scope, missing/gap/zero distinctions, filters and browser lifecycle checks passed.");
    }
}


