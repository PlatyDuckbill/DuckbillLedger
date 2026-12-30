using System.Diagnostics;
using System.Reflection;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure;
using DuckbillLedger.Infrastructure.Storage;

internal static class RecorderReloadScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9760);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref ticks);
        public void Advance(TimeSpan value) => Interlocked.Add(ref ticks, value.Ticks);
    }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        await DrainAsync(Path.Combine(root, "recorder-reload-drain"), check);
        await CancelAsync(Path.Combine(root, "recorder-reload-switch"), false, check);
        await CancelAsync(Path.Combine(root, "recorder-reload-dispose"), true, check);
        await StaleOwnedOpenAsync(Path.Combine(root, "recorder-reload-owned-switch"), false, check);
        await StaleOwnedOpenAsync(Path.Combine(root, "recorder-reload-owned-dispose"), true, check);
        await TimeoutAsync(Path.Combine(root, "recorder-reload-timeout"), check);
        await OtherFailureAsync(Path.Combine(root, "recorder-reload-io"), check);
        await ProcessLeaseAsync(Path.Combine(root, "recorder-reload-process"), check);
        Console.WriteLine("Recorder retiring-owner wait, cancellation/switch, bounded conflict and process lease passed.");
    }

    private static async Task DrainAsync(string config, Action<bool, string> check)
    {
        var path = new LedgerPaths(config).DatabaseFor(Character);
        var oldSession = new LedgerSession(Guid.NewGuid(), Character);
        using var writeRelease = new ManualResetEventSlim();
        var writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooks = new LedgerWriteHooks { BeforeTransaction = () => { writeEntered.TrySetResult(); if (!writeRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("offline drain gate"); } };
        var old = await LedgerWorkspace.OpenForChecksAsync(path, oldSession, LedgerPurpose.Character, new(BatchSize: 1), hooks);
        var recorder = new CharacterLedgerRecorder(config, null, (p, s, token) => CharacterLedgerRecorder.OpenCharacterAsync(p, s, token,
            retryDelay: async cancellation => { waiting.TrySetResult(); await retryRelease.Task.WaitAsync(cancellation); }));
        Task closing = Task.CompletedTask;
        try
        {
            var previous = new CharacterInventoryProjector(2000); previous.Begin(oldSession);
            var accepted = previous.Project(new(null, 10), DateTimeOffset.UtcNow, 1).Observation!;
            old.TryEnqueue(accepted); await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            closing = old.DisposeAsync().AsTask();
            recorder.Select(Character); await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(recorder.Status.Phase == RecordingPhase.Opening && !recorder.PendingTransition.IsCompleted && !old.Status.Accepting &&
                recorder.TryEnqueue(accepted) == AdmissionResult.Closed, "Retiring lease faulted the new recorder or allowed admission before ownership.");
            var excluded = false;
            try { await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Character); }
            catch (LedgerLeaseUnavailableException) { excluded = true; }
            check(excluded, "Workspace's immediate single-writer exclusion was weakened by recorder retry.");
            writeRelease.Set(); await closing; retryRelease.TrySetResult();
            await recorder.PendingTransition.WaitAsync(TimeSpan.FromSeconds(5));
            var ready = recorder.Status;
            check(ready is { Phase: RecordingPhase.Ready, Error: null, Storage.Accepting: true } && ready.Session != oldSession && old.Status is { CleanShutdown: true, Completed: 1 },
                "New recorder did not acquire a fresh session after retiring queue drained.");
            check(recorder.TryEnqueue(accepted) == AdmissionResult.WrongSession, "New owner accepted an old session's retry.");
            var reader = new LedgerReader(path, Character, LedgerPurpose.Character);
            check((await reader.HistoryAsync(All)).Items.Length == 1 && (await reader.DashboardAsync(All)).Holdings.Single().Quantity == 10,
                "Retiring accepted record was lost or duplicated while ownership changed.");
            var next = new CharacterInventoryProjector(2000); next.Begin(ready.Session);
            recorder.TryEnqueue(next.Project(new(null, 12), DateTimeOffset.UtcNow, 1).Observation!); await recorder.FlushAsync();
            var dashboard = await reader.DashboardAsync(All);
            check(dashboard.Holdings.Single().Quantity == 12 && dashboard.Totals.IsEmpty && (await reader.HistoryAsync(All)).Items.Length == 2,
                "Reload session failed baseline isolation or turned the startup balance into income.");
            Console.WriteLine($"Reload after fix: New={ready.Phase}; OldCompleted={old.Status.Completed}; OldClean={old.Status.CleanShutdown}");
        }
        finally { writeRelease.Set(); retryRelease.TrySetResult(); await closing; await recorder.DisposeAsync(); await old.DisposeAsync(); }
    }

    private static async Task CancelAsync(string config, bool dispose, Action<bool, string> check)
    {
        var path = new LedgerPaths(config).DatabaseFor(Character); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var lease = LedgerWorkspace.AcquireLease(path);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = 0;
        var recorder = new CharacterLedgerRecorder(config, _ => Interlocked.Increment(ref errors), (p, s, token) =>
            CharacterLedgerRecorder.OpenCharacterAsync(p, s, token, retryDelay: async cancellation =>
            { waiting.TrySetResult(); await release.Task.WaitAsync(cancellation); }));
        try
        {
            recorder.Select(Character); await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stale = recorder.PendingTransition;
            if (dispose) await recorder.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            else { recorder.Select(new(GameRegion.Korea, 9761)); await recorder.PendingTransition.WaitAsync(TimeSpan.FromSeconds(5)); }
            await stale;
            check(errors == 0 && (dispose ? recorder.Status.Phase == RecordingPhase.Stopped : recorder.Status is { Phase: RecordingPhase.Ready, Session.Character.ContentId: 9761 }),
                "Superseded lease wait faulted, delayed disposal or replaced the newer character.");
            lease.Dispose(); release.TrySetResult(); await recorder.PendingTransition;
            check(!File.Exists(path), "A cancelled lease wait later created a stale character workspace.");
        }
        finally { release.TrySetResult(); await recorder.DisposeAsync(); }
    }

    private static async Task TimeoutAsync(string config, Action<bool, string> check)
    {
        var path = new LedgerPaths(config).DatabaseFor(Character); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var lease = LedgerWorkspace.AcquireLease(path);
        var clock = new Clock(); var retries = 0; var errors = 0;
        await using var recorder = new CharacterLedgerRecorder(config, _ => Interlocked.Increment(ref errors), (p, s, token) =>
            CharacterLedgerRecorder.OpenCharacterAsync(p, s, token, retryDelay: _ =>
            { retries++; clock.Advance(TimeSpan.FromSeconds(6)); return Task.CompletedTask; }, clock: clock));
        recorder.Select(Character); await recorder.PendingTransition.WaitAsync(TimeSpan.FromSeconds(5));
        var failed = recorder.Status;
        check(failed is { Phase: RecordingPhase.Faulted, Error: not null } && retries == 1 && errors == 1 && !File.Exists(path),
            "A persistent owner conflict retried forever, opened concurrently or hid the fault.");
        lease.Dispose(); recorder.Select(Character); await recorder.PendingTransition;
        check(recorder.Status.Phase == RecordingPhase.Faulted && recorder.Status.Session == failed.Session && retries == 1,
            "Faulted recorder silently reopened after contention rather than requiring explicit restart.");
        recorder.Select(null); await recorder.PendingTransition; recorder.Select(Character); await recorder.PendingTransition;
        check(recorder.Status.Phase == RecordingPhase.Ready && recorder.Status.Session != failed.Session, "Explicit restart after released owner did not recover.");
    }

    private static async Task StaleOwnedOpenAsync(string config, bool dispose, Action<bool, string> check)
    {
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LedgerWorkspace? stale = null;
        var recorder = new CharacterLedgerRecorder(config, null, async (path, session, token) =>
        {
            var opened = await CharacterLedgerRecorder.OpenCharacterAsync(path, session, token);
            if (session.Character == Character)
            {
                stale = opened; acquired.TrySetResult();
                // Once ownership exists, emulate a delayed returning opener without abandoning it.
                await release.Task;
            }
            return opened;
        });
        try
        {
            recorder.Select(Character); await acquired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task next;
            if (dispose) next = recorder.DisposeAsync().AsTask();
            else { recorder.Select(new(GameRegion.Korea, 9761)); next = recorder.PendingTransition; }
            check(!next.IsCompleted && recorder.Status.Phase is RecordingPhase.Opening or RecordingPhase.Closing,
                "A superseded successfully-owned open was abandoned before its normal close.");
            release.TrySetResult(); await next.WaitAsync(TimeSpan.FromSeconds(5));
            check(stale!.Status is { Accepting: false, CleanShutdown: true } &&
                (dispose ? recorder.Status.Phase == RecordingPhase.Stopped : recorder.Status is { Phase: RecordingPhase.Ready, Session.Character.ContentId: 9761 }),
                "A stale acquired workspace leaked its writer or replaced the new requested state.");
            await using var released = await LedgerWorkspace.OpenAsync(new LedgerPaths(config).DatabaseFor(Character), new(Guid.NewGuid(), Character), LedgerPurpose.Character);
            check(released.Status.Accepting, "A cancelled owned open kept the retired character's OS lease.");
        }
        finally { release.TrySetResult(); await recorder.DisposeAsync(); }
    }

    private static async Task OtherFailureAsync(string config, Action<bool, string> check)
    {
        var path = new LedgerPaths(config).DatabaseFor(Character); var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!); await File.WriteAllTextAsync(folder, "offline path blocker");
        var retries = 0;
        await using var recorder = new CharacterLedgerRecorder(config, null, (p, s, token) => CharacterLedgerRecorder.OpenCharacterAsync(p, s, token,
            retryDelay: _ => { retries++; return Task.CompletedTask; }));
        recorder.Select(Character); await recorder.PendingTransition.WaitAsync(TimeSpan.FromSeconds(5));
        check(recorder.Status is { Phase: RecordingPhase.Faulted, Error: not null } && retries == 0,
            "Non-lease filesystem failure was retried or hidden as normal reload contention.");
    }

    private static async Task ProcessLeaseAsync(string config, Action<bool, string> check)
    {
        var path = new LedgerPaths(config).DatabaseFor(Character); var marker = Path.Combine(config, "holder-ready.txt");
        Directory.CreateDirectory(config);
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        info.ArgumentList.Add("--lease-holder-child"); info.ArgumentList.Add(path); info.ArgumentList.Add(marker);
        using var holder = Process.Start(info) ?? throw new InvalidOperationException("Could not start offline lease holder.");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var recorder = new CharacterLedgerRecorder(config, null, (p, s, token) => CharacterLedgerRecorder.OpenCharacterAsync(p, s, token,
            retryDelay: async cancellation => { waiting.TrySetResult(); await release.Task.WaitAsync(cancellation); }));
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(marker)) { if (holder.HasExited) throw new InvalidOperationException(await holder.StandardError.ReadToEndAsync()); await Task.Delay(10, startup.Token); }
            recorder.Select(Character); await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(recorder.Status.Phase == RecordingPhase.Opening && !File.Exists(path), "Separate process lease was not authoritative before SQLite startup.");
            holder.Kill(entireProcessTree: true); await holder.WaitForExitAsync(); release.TrySetResult();
            await recorder.PendingTransition.WaitAsync(TimeSpan.FromSeconds(5));
            check(recorder.Status is { Phase: RecordingPhase.Ready, Error: null }, "OS-released lease after offline child termination did not unblock recorder.");
        }
        finally
        {
            release.TrySetResult();
            if (!holder.HasExited) { holder.Kill(entireProcessTree: true); await holder.WaitForExitAsync(); }
        }
    }
}
