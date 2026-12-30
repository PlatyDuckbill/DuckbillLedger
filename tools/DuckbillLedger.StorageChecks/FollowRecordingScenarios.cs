using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class FollowRecordingScenarios
{
    // Artifact-only synthetic ledgers for two characters. No game or user data.
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var gil = new AssetKey(AssetNamespace.Item, 1);
        async Task<(CharacterRecordingStatus Recording, LedgerWorkspace Writer)> Record(ulong owner, string? path = null)
        {
            var character = new CharacterKey(GameRegion.Korea, owner);
            var session = new LedgerSession(Guid.NewGuid(), character);
            path ??= Path.Combine(root, "follow-recording", owner.ToString(), "ledger.db");
            var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
            var wallet = new LedgerDomain("character", owner, 2000);
            if (writer.TryEnqueue(new(character, new(session.Id, CharacterInventoryProjector.Source, 1), DateTimeOffset.UtcNow, 1,
                "offline-follow/v1", "synthetic baseline", [new(wallet, 1, true, true, [new(gil, "Gil", true, null, (long)owner)])], [])) != AdmissionResult.Accepted)
                throw new InvalidOperationException("Follow fixture admission failed.");
            await writer.FlushAsync();
            return (new(RecordingPhase.Ready, session, path, writer.Status, null, null), writer);
        }

        var (first, firstWriter) = await Record(9941);
        var (second, secondWriter) = await Record(9942);
        await using var a = firstWriter; await using var b = secondWriter;
        var browser = new LedgerBrowser();
        foreach (var phase in new[] { RecordingPhase.Stopped, RecordingPhase.Opening, RecordingPhase.Closing, RecordingPhase.Faulted })
            check(!browser.FollowRecording(first with { Phase = phase }), "A ledger opened before it was being recorded: " + phase);
        check(!browser.FollowRecording(first with { Path = null }) && browser.State.Path is null, "A recording without a path opened a ledger.");
        check(browser.FollowRecording(first) && !browser.FollowRecording(first), "The first recording did not open exactly once.");
        await browser.PendingOperation;
        check(browser.State.MoneyFlow?.LastBalance == 9941 && browser.State.Error is null, "The recorded ledger opened without its balance.");
        check(!browser.FollowRecording(first), "The same session opened again.");
        check(browser.FollowRecording(second), "Another character's recording was not followed."); await browser.PendingOperation;
        check(browser.State.MoneyFlow?.LastBalance == 9942 && browser.State.Character == second.Session.Character, "The followed ledger still belonged to the previous character.");

        // A ledger that the user opens stays, until the user asks for the recorded one.
        browser.CreateOffline(Path.Combine(root, "follow-recording", "chosen")); await browser.PendingOperation;
        var chosen = browser.State.Path;
        check(chosen is not null && !browser.FollowRecording(first) && browser.State.Path == chosen, "Automatic opening replaced the ledger the user chose.");
        browser.OpenRecording(first); await browser.PendingOperation;
        check(browser.State.Path == Path.GetFullPath(first.Path!) && browser.FollowRecording(second), "Following did not resume after the user asked for the recorded ledger.");
        await browser.PendingOperation; await browser.StopAsync();

        // The user opened the ledger before its recording began.
        var early = new LedgerBrowser(); early.Open(first.Path!, first.Session.Character, LedgerPurpose.Character); await early.PendingOperation;
        var before = early.State;
        check(!early.FollowRecording(first) && ReferenceEquals(early.State, before), "An already open ledger was loaded again.");
        check(early.FollowRecording(second), "A ledger that became the recorded one was not followed later."); await early.PendingOperation; await early.StopAsync();

        // A failed open is shown and not tried on every frame.
        var broken = new LedgerBrowser();
        var missing = first with { Path = Path.Combine(root, "follow-recording", "missing", "ledger.db") };
        check(broken.FollowRecording(missing), "The missing ledger was not tried."); await broken.PendingOperation;
        check(broken.State.Error is not null && broken.State.Path is null && !broken.FollowRecording(missing), "A failed open was hidden or repeated.");
        broken.OpenRecording(first); await broken.PendingOperation;
        check(broken.State.Error is null && broken.State.MoneyFlow?.LastBalance == 9941, "The user could not open the ledger after a failure.");
        await broken.StopAsync();
        check(!broken.FollowRecording(second), "A stopped browser opened a ledger.");
        Console.WriteLine("Automatic opening of the recorded ledger, user choice and failure handling passed.");
    }
}
