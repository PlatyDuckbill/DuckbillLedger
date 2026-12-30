using System.Diagnostics;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class RecorderFailureScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9561);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, At.AddDays(1)));

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        await TerminalAsync(Path.Combine(root, "recorder-terminal"), check, false);
        await TerminalAsync(Path.Combine(root, "recorder-terminal-gaps"), check, true);
        await RetryingAsync(Path.Combine(root, "recorder-retrying"), check);
        Console.WriteLine("Recorder terminal worker status, flush finalization race and transient retry/restart checks passed.");
    }

    private static async Task TerminalAsync(string root, Action<bool, string> check, bool gapOnly)
    {
        using var release = new ManualResetEventSlim();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opens = 0;
        var hook = new LedgerWriteHooks
        {
            // Controlled exception sentinel only: no memory exhaustion or allocation pressure.
            BeforeTransaction = () => throw new OutOfMemoryException("offline terminal sentinel; no allocation pressure"),
            AfterStopped = () => { stopped.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("offline stop gate"); },
        };
        await using var recorder = new CharacterLedgerRecorder(root, null, (path, session) => LedgerWorkspace.OpenForChecksAsync(path, session,
            LedgerPurpose.Character, new(QueueCapacity: 4, BatchSize: 1, CommitMilliseconds: 20), Interlocked.Increment(ref opens) == 1 ? hook : null));
        try
        {
            recorder.Select(Character); await recorder.PendingTransition;
            var first = recorder.Status;
            var p = new CharacterInventoryProjector(2000); p.Begin(first.Session);
            var observation = p.Project(new(null, 10), At, 1).Observation!;
            check((gapOnly ? recorder.ReportGap(first.Session, [new("character", Character.ContentId, 2000)], "offline pending gap only") : recorder.TryEnqueue(observation)) == AdmissionResult.Accepted,
                "Terminal fixture capture/gap was not admitted.");
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var fault = recorder.Status;
            var flushRejected = false;
            using (var cancellation = new CancellationTokenSource())
            {
                var flush = recorder.FlushAsync(cancellation.Token);
                // No timing threshold: after finalization the request must settle before any await.
                // Cancel only an incorrectly registered request so the controlled stop gate can drain.
                if (!flush.IsCompleted) cancellation.Cancel();
                try { await flush; }
                catch (IOException) { flushRejected = true; }
                catch (OperationCanceledException) { }
            }
            Console.WriteLine($"Terminal worker fixture: GapOnly={gapOnly}; Phase={fault.Phase}; Accepting={fault.Storage!.Accepting}; FlushRejected={flushRejected}");
            var expectedPending = gapOnly ? 0 : 1;
            check(fault.Phase == RecordingPhase.Faulted && fault.Error is not null && fault.Storage is { Accepting: false, Completed: 0, CleanShutdown: false } &&
                fault.Storage.Pending == expectedPending && (!gapOnly || fault.Storage.GapCount > 0),
                "Ended recording worker still reports Ready or loses unsaved/error evidence.");
            check(flushRejected, "Flush registered after worker finalization and waited without a completing writer.");
            recorder.Select(Character); recorder.Select(Character);
            check(opens == 1 && recorder.Status.Session == first.Session && recorder.Status.Phase == RecordingPhase.Faulted,
                "Context polling automatically reopened a failed recording worker.");
            check(recorder.TryEnqueue(observation) == AdmissionResult.Closed, "Ended worker admitted a new capture.");
            release.Set();
            recorder.Select(null); await recorder.PendingTransition;
            check(recorder.Status is { Phase: RecordingPhase.Stopped, LastClosed.Storage.CleanShutdown: false } &&
                recorder.Status.LastClosed!.Storage.Error is not null && recorder.Status.LastClosed.Storage.Pending == expectedPending,
                "Explicit close lost failed-worker pending/gap evidence.");
            var closed = recorder.Status.LastClosed!;
            check((await new LedgerReader(closed.Path, Character, LedgerPurpose.Character).HistoryAsync(All)).Items.IsEmpty,
                "Rejected terminal transaction leaked partial records.");
            recorder.Select(Character); await recorder.PendingTransition;
            var restarted = recorder.Status;
            check(restarted.Phase == RecordingPhase.Ready && restarted.Session.Id != first.Session.Id && opens == 2 && restarted.Storage!.GapCount > 0,
                "Explicit restart failed to establish a fresh session/unclean-gap recovery.");
            check(recorder.TryEnqueue(observation) == AdmissionResult.WrongSession, "Terminal session capture reached restarted writer.");
            p.Begin(restarted.Session); recorder.TryEnqueue(p.Project(new(null, 0), At.AddSeconds(1), 2).Observation!);
            await recorder.FlushAsync();
            var d = await new LedgerReader(restarted.Path!, Character, LedgerPurpose.Character).DashboardAsync(All);
            check(d.Holdings.Single().Quantity == 0 && d.Totals.IsEmpty, "Explicit restart invented a delta across the failed interval.");
        }
        finally { release.Set(); }
    }

    private static async Task RetryingAsync(string root, Action<bool, string> check)
    {
        var blocked = 1; var opens = 0;
        var hook = new LedgerWriteHooks { BeforeTransaction = () => { if (Volatile.Read(ref blocked) != 0) throw new IOException("offline temporary storage failure"); } };
        await using var recorder = new CharacterLedgerRecorder(root, null, (path, session) =>
        {
            Interlocked.Increment(ref opens);
            return LedgerWorkspace.OpenForChecksAsync(path, session, LedgerPurpose.Character, new(QueueCapacity: 4, BatchSize: 1, CommitMilliseconds: 20), hook);
        });
        try
        {
            recorder.Select(Character); await recorder.PendingTransition;
            var first = recorder.Status;
            var p = new CharacterInventoryProjector(2000); p.Begin(first.Session);
            recorder.TryEnqueue(p.Project(new(null, 10), At, 1).Observation!);
            var timer = Stopwatch.StartNew();
            while (recorder.Status.Storage?.Availability != LedgerAvailability.Unavailable && timer.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
            check(recorder.Status is { Phase: RecordingPhase.Ready, Storage.Accepting: true, Storage.Availability: LedgerAvailability.Unavailable, Storage.Pending: 1 },
                "Recoverable storage retry was confused with a terminated worker.");
            recorder.Select(Character);
            check(opens == 1 && recorder.Status.Session == first.Session && recorder.TryEnqueue(p.Project(new(null, 20), At.AddSeconds(1), 2).Observation!) == AdmissionResult.Accepted,
                "Retrying worker reopened or discarded its bounded admitted queue.");
            Volatile.Write(ref blocked, 0); await recorder.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
            check(recorder.Status is { Phase: RecordingPhase.Ready, Storage.Pending: 0, Storage.Completed: 2, Storage.Error: null } && recorder.Status.Session == first.Session,
                "Recoverable writer failed to resume in the same session and clear error.");
            var d = await new LedgerReader(first.Path!, Character, LedgerPurpose.Character).DashboardAsync(All);
            check(d.Holdings.Single().Quantity == 20 && d.Totals.IsEmpty && (await new LedgerReader(first.Path!, Character, LedgerPurpose.Character).HistoryAsync(All)).Items.Length == 2,
                "Retried transactions duplicated or dropped quantities or inferred confirmed income.");
            recorder.Select(null); await recorder.PendingTransition;
            check(recorder.Status.LastClosed is { Storage.CleanShutdown: true, Storage.Pending: 0 }, "Recovered session did not drain cleanly.");
        }
        finally { Volatile.Write(ref blocked, 0); }
    }
}
