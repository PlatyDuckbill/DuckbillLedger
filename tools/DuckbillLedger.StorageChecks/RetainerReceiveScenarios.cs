using DuckbillLedger.Core.Diagnostics;
using DuckbillLedger.Infrastructure.Diagnostics;

internal static class RetainerReceiveScenarios
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        const ulong owner1 = 0xf123456789abcdef, owner2 = 0xfedcba9876543210;
        static RetainerReceiveValue V(int slot, uint context = 7, bool empty = false, bool framework = true) =>
            new(RetainerReceiveKind.Item, context, 10000, slot, empty, false, false, framework, 100 + slot);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var pipe = new RetainerReceivePipeline([10000], 4, new() { BeforeConsume = () => release.Task }))
        {
            check(pipe.Current is null && !pipe.Snapshot.Accepting, "Receive admission was active by default.");
            pipe.Begin(); pipe.SetContext(owner1, false, 1); var old = pipe.Current!;
            check(pipe.Admit(old, V(0, empty: true)) && pipe.Admit(old, V(1)) && pipe.Admit(old, V(1, framework: false)),
                "Bounded receive input rejected available capacity.");
            check(!pipe.Admit(old, V(2)), "Receive queue exceeded its processing-inclusive bound.");
            pipe.RefreshCounters();
            check(pipe.Snapshot.Pending == 4 && pipe.Snapshot.Dropped == 1, "Receive queue did not expose pending/lost input.");
            pipe.Stop();
            check(!pipe.Snapshot.Accepting && !pipe.Admit(old, V(3)), "A stopped context admitted more receive data.");
            release.SetResult(); await pipe.DrainAsync();
            var s = pipe.Snapshot; var row = s.Rows.Single(r => r.Kind == RetainerReceiveKind.Item);
            check(s.Accepted == 4 && s.Processed == 4 && s.Pending == 0 && s.Stale == 1,
                "Stop failed to drain already accepted receive data.");
            check(row.Packets == 3 && row.UniqueSlots == 2 && row.FirstSlot == 0 && row.LastSlot == 1 && row.EmptySlots == 1 && row.OtherThread == 1,
                "Receive summary lost duplicates/empty slots/thread context or counted duplicate slots as complete.");
            check(row.CandidateAlias == 1 && !row.MenuVisible && row.ContextId == 7,
                "Candidate/menu and opaque packet context were conflated.");
            var itemTotals = s.Totals.Single(t => t.Kind == RetainerReceiveKind.Item);
            check(itemTotals.Records == 3 && itemTotals.EmptySlots == 1 && itemTotals.OtherThread == 1 && s.Totals.Sum(t => t.Records) == s.Processed,
                "Whole-run totals lost empty/other-thread inputs or mixed them with context markers.");
            check(s.EvictedRecords == 0 && s.EvictedGroups == 0 && s.Totals.Single(t => t.Kind == RetainerReceiveKind.Update).Records == 0,
                "No-eviction/no-update input was reported as missing history.");
            pipe.Begin(); pipe.SetContext(owner2, true, 1); var fresh = pipe.Current!;
            check(!pipe.Admit(old, V(5)) && pipe.Admit(fresh, V(5)), "Old receive run entered the new run.");
            await pipe.DrainAsync();
            check(pipe.Snapshot.Rows.All(r => r.CandidateAlias == 1) && pipe.Snapshot.Rows.Where(r => r.Kind == RetainerReceiveKind.Item).Single().Packets == 1,
                "A new run retained old aliases or receive values.");
            pipe.SetContext(owner2, false, 1); var closed = pipe.Current!;
            pipe.SetContext(owner2, true, 1); var reopened = pipe.Current!;
            check(!ReferenceEquals(closed, reopened) && !pipe.Admit(closed, V(1)) && pipe.Admit(reopened, V(2)),
                "The same retainer menu reopen retained the previous sampled context.");
            await pipe.DrainAsync();
            check(pipe.Snapshot.Rows.Where(r => r.Kind == RetainerReceiveKind.Item).Select(r => r.Epoch).Distinct().Count() == 2,
                "Menu reopen diagnostic epochs were merged.");
            check(!pipe.Admit(reopened, V(1000)) && !pipe.Admit(reopened, V(0) with { Container = 9999 }) &&
                !pipe.Admit(reopened, V(0) with { Kind = (RetainerReceiveKind)99 }), "Invalid receive values bypassed bounds/whitelist.");
            pipe.RefreshCounters();
            check(pipe.Snapshot.Invalid == 3, "Invalid receive values were hidden.");
            var text = RetainerReceiveReport.Create(pipe.Snapshot);
            check(text.Contains("ReceiptAdapter=unavailable") && text.Contains("framework-context-not-packet-owner") &&
                !text.Contains(owner1.ToString("x16")) && !text.Contains(owner2.ToString()) && text.Length < 8000,
                "Receive report leaked an owner or promoted sampled context to packet ownership.");
        }
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var pipe = new RetainerReceivePipeline([10000], 4, new() { BeforeConsume = () => paused.Task }))
        {
            pipe.Begin(); var old = pipe.Current!; pipe.Admit(old, V(1)); pipe.Stop(); pipe.Begin();
            paused.SetResult(); await pipe.DrainAsync();
            check(pipe.Snapshot.Accepted == 0 && pipe.Snapshot.Processed == 0 && pipe.Snapshot.Rows.IsEmpty,
                "An old queued receive result overwrote a new empty run.");
        }
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var pipe = new RetainerReceivePipeline([10000], 4, new()
        { BeforeContextPublish = () => { publishing.TrySetResult(); allowPublish.Task.GetAwaiter().GetResult(); } }))
        {
            pipe.Begin();
            var publish = Task.Run(() => pipe.SetContext(owner1, true, 1));
            await publishing.Task.WaitAsync(TimeSpan.FromSeconds(5)); pipe.Stop(); allowPublish.SetResult(); await publish;
            check(pipe.Current is null && !pipe.Snapshot.Accepting, "A racing Framework publication resurrected stopped admission.");
        }
        await using (var pipe = new RetainerReceivePipeline([10000]))
        {
            pipe.Begin(); pipe.SetContext(owner1, true, 1); var context = pipe.Current!;
            var accepted = 0;
            var writers = Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(() =>
            {
                for (var i = 0; i < 500; i++) if (pipe.Admit(context, V(i % 100, (uint)(n + 1), framework: false))) Interlocked.Increment(ref accepted);
            })));
            var consistent = true;
            var monitor = Task.Run(async () =>
            {
                do
                {
                    pipe.RefreshCounters(); var live = pipe.Snapshot;
                    if (live.Rows.Sum(r => r.Packets) + live.EvictedRecords != live.Processed ||
                        (!live.Totals.IsDefault && live.Totals.Sum(t => t.Records) != live.Processed)) consistent = false;
                    await Task.Yield();
                } while (!writers.IsCompleted);
            });
            await writers; await monitor;
            check(consistent, "Counter-only UI publication advanced past its immutable rows/totals milestone.");
            await pipe.DrainAsync();
            check(pipe.Snapshot.Processed == accepted + 1 && pipe.Snapshot.Dropped == 4000 - accepted && pipe.Snapshot.Pending == 0,
                "Concurrent receive admission lost accounting or stranded accepted input.");
            for (uint i = 1; i <= 20; i++)
            { pipe.Admit(context, V(0, i + 100)); await pipe.DrainAsync(); }
            check(pipe.Snapshot.Rows.Length == 16, "Receive summaries grew beyond 16 groups.");
            var trimmed = pipe.Snapshot;
            check(trimmed.EvictedGroups > 0 && trimmed.EvictedRecords > 0 && trimmed.EvictedRecords + trimmed.Rows.Sum(r => r.Packets) == trimmed.Processed,
                "Report eviction was hidden or confused with queue loss.");
            check(trimmed.Totals.Sum(t => t.Records) == trimmed.Processed && trimmed.Totals.Single(t => t.Kind == RetainerReceiveKind.Context).Records == 1,
                "Evicting marker groups erased whole-run totals.");
            pipe.Admit(context, new(RetainerReceiveKind.Symbolic, 9, 10000, 2, false, true, true, true, 999)); await pipe.DrainAsync();
            check(pipe.Snapshot.Rows.Last().UnknownValues == 1 && pipe.Snapshot.Rows.Last().SymbolicTarget,
                "Symbolic target was misreported as a known item value.");
            check(pipe.Snapshot.Totals.Single(t => t.Kind == RetainerReceiveKind.Symbolic).Records == 1 &&
                pipe.Snapshot.Totals.Single(t => t.Kind == RetainerReceiveKind.Symbolic).UnknownValues == 1,
                "Symbolic unknown values were omitted from whole-run totals.");
            var v2 = RetainerReceiveReport.Create(pipe.Snapshot);
            check(v2.Contains("RetainerReceive/v3") && v2.Contains("EvictedRecords=") && v2.Contains("Totals=all-processed-run") &&
                v2.Split('\n').Count(l => l.StartsWith("Total Kind=")) == 5 && v2.Length < 10000,
                "V2 report lacked bounded whole-run totals or explicit window eviction.");
            pipe.Stop(); await pipe.DrainAsync();
            check(pipe.Snapshot.Processed == pipe.Snapshot.Accepted, "Receive stop did not retain all admitted observations.");
        }
        await using (var pipe = new RetainerReceivePipeline([10000, 10001, 12000]))
        {
            // Three visits, as in the first report from the game: the second one used to push out the change of retainer.
            check(pipe.GilOwners(5000) == RetainerReceiveStep.NotCompared, "An unread retainer list was compared.");
            pipe.Begin(); uint sent = 0;
            async Task Visit(ulong owner, long gil, int second)
            {
                pipe.SetContext(owner, false, 1); pipe.SetListedGil([(owner1, 5000), (owner2, 700)]); var c = pipe.Current!;
                for (var round = 0; round < 2; round++)
                {
                    for (var i = 0; i < 25; i++) pipe.Admit(c, V(i, sent)); sent++;
                    for (var i = 0; i < second; i++) pipe.Admit(c, V(i, sent) with { Container = 10001 }); sent++;
                    pipe.Admit(c, new(RetainerReceiveKind.Currency, sent++, 12000, 0, false, false, false, true, 900, pipe.GilOwners(gil)));
                    await pipe.DrainAsync();
                }
                pipe.SetContext(owner, true, 1); await pipe.DrainAsync();
            }
            await Visit(owner1, 5000, 10); await Visit(owner2, 700, 3); await Visit(owner1, 5000, 10);
            var s = pipe.Snapshot; var visits = s.Steps.Where(x => x.Records > 0).ToArray();
            check(visits.Select(x => x.CandidateAlias).SequenceEqual([1, 2, 1]) && visits.Select(x => x.Records).SequenceEqual([72L, 58, 72]) && s.Steps.Length == 6 && s.OmittedSteps == 0, "A change of retainer is missing from the order of receipt.");
            check(visits.All(x => x.Parts.Length == 6 && x.OmittedRecords == 0 && x.Parts.Select(p => p.Container).SequenceEqual([10000, 10001, 12000, 10000, 10001, 12000])), "The order inside one visit was lost.");
            check(visits[0].Parts[2].GilOwners == 1 << 1 && visits[1].Parts[2].GilOwners == 1 << 2 && visits[2].Parts[5].GilOwners == 1 << 1, "The delivered gil names another retainer.");
            check(s.Steps.Sum(x => x.Records) + s.Totals.Single(t => t.Kind == RetainerReceiveKind.Context).Records == s.Processed, "The order does not hold every record.");
            var text = RetainerReceiveReport.Create(s);
            check(text.Contains("I10000x25@0,I10001x10@1,C12000x1@2[Gil=R1]") && text.Contains("[Gil=R2]") && !text.Contains("5000") && !text.Contains("700,") && !text.Contains(owner1.ToString("x16")), "The report lost the order or printed an amount or an owner: " + text);
            pipe.SetListedGil([(owner1, 5000), (owner2, 5000), (0x77, 5000)]);
            check(pipe.GilOwners(5000) == 0b111 && pipe.GilOwners(1) == 0, "The same gil of several retainers was given to one of them.");
            for (var i = 0; i < 70; i++) pipe.SetContext(i % 2 == 0 ? owner2 : owner1, false, 1); await pipe.DrainAsync();
            for (uint i = 0; i < 120; i++) { pipe.Admit(pipe.Current!, V(0, 1000 + i)); } await pipe.DrainAsync(); s = pipe.Snapshot;
            check(s.Steps.Length == RetainerReceiveStep.MaximumSteps && s.OmittedSteps == 12 && s.Steps[0].Records == 72, $"The run is not bounded, or the first steps were dropped ({s.Steps.Length}, {s.OmittedSteps}).");
            pipe.Begin(); pipe.SetContext(owner1, true, 1); for (uint i = 0; i < 120; i++) pipe.Admit(pipe.Current!, V(0, i)); await pipe.DrainAsync();
            check(pipe.Snapshot.Steps.Single() is { Records: 120, OmittedRecords: 24, Parts.Length: RetainerReceiveStep.MaximumParts } && RetainerReceiveReport.Create(pipe.Snapshot).Contains("Omitted=24"), "Omitted records are hidden, or an earlier run stayed.");
        }
        var finalPipe = new RetainerReceivePipeline([10000]); finalPipe.Begin(); finalPipe.Admit(finalPipe.Current!, V(0));
        await finalPipe.DisposeAsync();
        check(finalPipe.Current is null && finalPipe.Snapshot.Pending == 0 && finalPipe.Snapshot.Processed == 1,
            "Receive disposal failed to drain or left admission open.");
        var rejected = false; try { finalPipe.Begin(); } catch (ObjectDisposedException) { rejected = true; }
        check(rejected, "Disposed receive worker restarted.");
        Console.WriteLine("Bounded retainer receive diagnostic, menu epochs and concurrent lifecycle checks passed.");
    }
}
