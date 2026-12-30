using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

/// <summary>Explicit synthetic dataset, stored outside ledger/kr and stamped Offline in Metadata.
/// Uses exactly the production writer/reader; it never connects to the game or a character DB.</summary>
public static class OfflineFixture
{
    public static CharacterKey Character => new(GameRegion.Korea, 0xffff_ffff_ffff_fffe);

    public static async Task<string> CreateAsync(string offlineRoot, CancellationToken cancellationToken = default)
    {
        var directory = Path.Combine(Path.GetFullPath(offlineRoot), "offline", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character);
        await using var workspace = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline).ConfigureAwait(false);
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        var body = new LedgerDomain("character", Character.ContentId, 0);
        var retainer = new LedgerDomain("retainer", ulong.MaxValue, 12000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var item = new AssetKey(AssetNamespace.Item, 4220);
        long seq = 0;
        void Add(DomainUpdate[] updates, FlowLeg[] flows, string evidence)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var n = ++seq;
            var envelope = new CaptureEnvelope(Character, new(session.Id, "offline-fixture", n), at.AddSeconds(n), n,
                "synthetic/v1", evidence, [.. updates], [.. flows]);
            if (workspace.TryEnqueue(envelope) != AdmissionResult.Accepted) throw new IOException("Could not admit offline fixture.");
        }
        Add([new(body, 1, true, true, [new(gil, "Gil / 길", true, null, 1000), new(item, "Sample item / 표본 아이템", false, null, 5)])], [], "SYNTHETIC: complete body baseline; not income");
        Add([new(retainer, 1, true, true, [new(gil, "Gil / 길", true, null, 5000)])], [], "SYNTHETIC: complete retainer baseline; not income");
        Add([new(body, 1, false, true, [new(gil, "Gil / 길", true, 1000, 1100)])],
            [new(body, gil, "Gil / 길", true, FlowKind.Acquisition, 100, Confidence.Confirmed, true, "synthetic reward receipt")], "SYNTHETIC: confirmed reward");
        Add([new(body, 1, false, true, [new(gil, "Gil / 길", true, 1100, 1050), new(item, "Sample item / 표본 아이템", false, 5, 7)])],
            [new(body, gil, "Gil / 길", true, FlowKind.Expenditure, 50, Confidence.Confirmed, true, "synthetic purchase"),
             new(body, item, "Sample item / 표본 아이템", false, FlowKind.Acquisition, 2, Confidence.Confirmed, true, "synthetic purchase")], "SYNTHETIC: multi-leg purchase");
        Add([new(body, 1, false, true, [new(gil, "Gil / 길", true, 1050, 850)]), new(retainer, 1, false, true, [new(gil, "Gil / 길", true, 5000, 5200)])],
            [new(body, gil, "Gil / 길", true, FlowKind.Transfer, 200, Confidence.Confirmed, true, "synthetic paired transfer", true),
             new(retainer, gil, "Gil / 길", true, FlowKind.Transfer, 200, Confidence.Confirmed, true, "synthetic paired transfer")], "SYNTHETIC: transfer excluded from income");
        Add([new(retainer, 2, false, false, [new(gil, "Gil / 길", true, 0, 460_000_000)])],
            [new(retainer, gil, "Gil / 길", true, FlowKind.Acquisition, 460_000_000, Confidence.Estimated, false, "unverified retainer switch")], "SYNTHETIC: unverified switch; do not apply");
        Add([], [new(body, item, "=UNTRUSTED SAMPLE", false, FlowKind.Unknown, 1, Confidence.Unclassified, false, "unmatched evidence")], "SYNTHETIC: unclassified evidence");
        Add([new(body, 1, false, true, [new(item, "Sample item / 표본 아이템", false, 7, 0)])],
            [new(body, item, "Sample item / 표본 아이템", false, FlowKind.Expenditure, 7, Confidence.Confirmed, true, "synthetic use")], "SYNTHETIC: known zero");
        await workspace.FlushAsync(cancellationToken).ConfigureAwait(false);
        return path;
    }
}
