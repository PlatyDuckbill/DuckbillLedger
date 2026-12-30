using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CaptureScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9001);
    private static readonly AssetKey Item = new(AssetNamespace.Item, 4220);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, At.AddDays(1)));
    private const int Currency = 2000;
    private static CharacterInventoryFrame Frame(long? gil, params (int Bag, InventoryValue[] Slots)[] filled)
    {
        var result = ImmutableArray.CreateBuilder<CharacterBag>(4);
        for (var i = 0; i < 4; i++)
            result.Add(new(i, (filled.FirstOrDefault(f => f.Bag == i).Slots ?? [default]).ToImmutableArray()));
        return new(result.MoveToImmutable(), gil);
    }
    private static CharacterInventoryProjector Projector(LedgerSession session)
    { var value = new CharacterInventoryProjector(Currency); value.Begin(session); return value; }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character);
        var p = Projector(session);
        check(p.Project(new(null, null), At, 0).Observation is null && p.NeedsBags && p.NeedsGil, "Unavailable data became zero.");
        var first = p.Project(Frame(0, (0, [new(Item, 10), default])), At, 1).Observation!;
        check(first.IsValid && first.Updates.Length == 5 && first.Updates.All(u => u.IsBaseline) && first.Flows.IsEmpty, "Starting holdings became income or incomplete coverage.");
        check(first.Updates.Single(u => u.Domain.Container == Currency).Values.Single().After == 0, "Known zero gil lost.");
        check(p.Project(Frame(0, (0, [new(Item, 4), new(Item, 6)])), At, 2).Observation is null, "Stack split invented a change.");
        check(p.Project(Frame(0, (0, [new(Item, 6), default, new(Item, 4)])), At, 3).Observation is null, "Slot rearrangement invented a change.");
        var move = p.Project(Frame(0, (1, [new(Item, 10)])), At, 4).Observation!;
        check(move.Updates.Length == 2 && move.Flows.IsEmpty && move.Updates.SelectMany(u => u.Values).Sum(v => v.After - v.Before) == 0,
            "Internal bag move invented income or lost location deltas.");
        var spend = p.Project(Frame(0), At, 5).Observation!;
        check(spend.Flows.IsEmpty && spend.Updates.Single().Values.Single() is { Before: 10, After: 0 }, "Bag disappearance inferred a cause.");
        var increase = p.Project(Frame(100), At, 6).Observation!;
        check(increase.Flows.Single() is { Kind: FlowKind.Unknown, Confidence: Confidence.Unclassified, IsOutflow: false, Quantity: 100 }, "Unclassified gil became confirmed income.");
        var decrease = p.Project(Frame(90), At, 7).Observation!;
        check(decrease.Flows.Single() is { IsOutflow: true, Quantity: 10 }, "Gil direction lost.");
        var gap = p.Project(new(null, 90), At, 8);
        check(gap.Gaps.Length == 4 && gap.Observation is null && p.NeedsBags && !p.NeedsGil, "Bag loss contaminated wallet or became empty inventory.");
        var back = p.Project(Frame(90, (3, [new(Item, 200)])), At, 9).Observation!;
        check(back.Updates.Length == 4 && back.Updates.All(u => u.IsBaseline && u.Epoch == 2) && back.Flows.IsEmpty,
            "Gap reconciliation attributed unobserved activity.");
        check(p.Invalidate().Length == 5 && p.Invalidate().IsEmpty, "Gap reported repeatedly without an observed domain.");
        var hq = new AssetKey(AssetNamespace.Item, Item.Id, true);
        var collectable = new AssetKey(AssetNamespace.Item, Item.Id, false, true, 123);
        var qualities = p.Project(Frame(null, (0, [new(Item, 1), new(hq, 2), new(collectable, 3)])), At, 10).Observation!;
        check(qualities.Updates.Single(u => u.Domain.Container == 0).Values.Length == 3 && p.NeedsGil, "Quality variants or unknown wallet were collapsed.");
        var other = session with { Id = Guid.NewGuid(), Character = new(GameRegion.Korea, 9002) };
        p.Begin(other);
        var reset = p.Project(Frame(50), At, 11).Observation!;
        check(reset.Id.Sequence == 1 && reset.Id.Session == other.Id && reset.Updates.All(u => u.Domain.OwnerId == 9002 && u.IsBaseline), "Character/session projector state leaked.");
        var invalid = false;
        try { p.Project(new([new(0, [new(Item, 1)])], 0), At, 12); } catch (ArgumentException) { invalid = true; }
        check(invalid, "Partial bags were accepted as complete.");
        invalid = false;
        try { p.Project(Frame(-1), At, 12); } catch (ArgumentException) { invalid = true; }
        check(invalid, "Negative gil accepted.");

        await PersistenceAsync(Path.Combine(root, "capture"), session, check);
        await QueueAsync(Path.Combine(root, "capture-queue"), session, check);
        await RecorderAsync(Path.Combine(root, "capture-recorder"), check);
        Console.WriteLine("Character capture projection and recording lifecycle checks passed.");
    }

    private static async Task PersistenceAsync(string root, LedgerSession session, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Character);
        var p = Projector(session);
        var a = p.Project(Frame(100, (0, [new(Item, 7)])), At, 1).Observation!;
        check(writer.TryEnqueue(a) == AdmissionResult.Accepted && writer.TryEnqueue(a) == AdmissionResult.Accepted, "Capture retry admission failed.");
        writer.TryEnqueue(p.Project(Frame(200, (1, [new(Item, 7)])), At.AddSeconds(1), 2).Observation!);
        await writer.FlushAsync();
        var d = await reader.DashboardAsync(All);
        check(d.Holdings.Single(h => h.Asset.Id == 1).Quantity == 200 && d.Holdings.Where(h => h.Asset == Item).Sum(h => h.Quantity) == 7,
            "Saved capture quantities disagree.");
        check(d.Totals.IsEmpty && d.UnconfirmedFlows == 1 && (await reader.HistoryAsync(All)).Items.Length == 2,
            "Capture retry or unclassified transfer contaminated totals.");
        var lost = p.Invalidate();
        check(writer.ReportGap(session with { Id = Guid.NewGuid() }, lost, "test") == AdmissionResult.WrongSession, "Other-session gap accepted.");
        check(writer.ReportGap(session, [new("character", 8000, 0)], "test") == AdmissionResult.Invalid, "Other-character gap accepted.");
        check(writer.ReportGap(session, lost, "offline simulated area transition") == AdmissionResult.Accepted, "Independent gap rejected.");
        await writer.FlushAsync();
        check((await reader.DashboardAsync(All)).Coverage.All(c => c.Coverage == DomainCoverage.Gap) &&
            (await reader.HistoryAsync(All with { GapsOnly = true })).Items.All(i => i.Evidence.Contains("gap_signals=") && !i.Evidence.Contains("lost=")),
            "Gap-only flush lost coverage or claimed a known lost-transaction count.");
        writer.TryEnqueue(p.Project(Frame(0), At.AddSeconds(2), 3).Observation!);
        await writer.FlushAsync();
        d = await reader.DashboardAsync(All);
        check(d.Coverage.All(c => c.Coverage == DomainCoverage.LastKnown) && d.Holdings.Length == 1 && d.Holdings[0].Quantity == 0,
            "Fresh complete baseline did not clear old bag assets/gaps or keep known zero.");
        var browser = new LedgerBrowser(); browser.Open(path, Character, LedgerPurpose.Character); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Dashboard!.Holdings.Single().Quantity == 0 && browser.State.Rows.Length >= 3,
            "Actual saved capture did not reach browser DTOs.");
        await browser.StopAsync();
        var separate = false;
        try { await new LedgerReader(path, Character, LedgerPurpose.Offline).DashboardAsync(All); } catch (InvalidDataException) { separate = true; }
        check(separate, "Real capture accepted as synthetic DB.");
    }

    private static async Task QueueAsync(string root, LedgerSession session, Action<bool, string> check)
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var calls = 0;
        var hook = new LedgerWriteHooks { BeforeTransaction = () => { if (Interlocked.Increment(ref calls) == 1) { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); } } };
        await using var writer = await LedgerWorkspace.OpenForChecksAsync(Path.Combine(root, "ledger.db"), session, LedgerPurpose.Character,
            new(QueueCapacity: 1, BatchSize: 1), hook);
        var p = Projector(session);
        writer.TryEnqueue(p.Project(Frame(100), At, 1).Observation!);
        check(entered.Wait(TimeSpan.FromSeconds(5)), "Queue test writer did not reach controlled transaction.");
        try
        {
            check(writer.TryEnqueue(p.Project(Frame(150), At, 2).Observation!) == AdmissionResult.QueueFull, "In-flight capture escaped queue capacity.");
            check(writer.ReportGap(session, p.Invalidate(), "offline rejected capture") == AdmissionResult.Accepted, "Full queue blocked independent gap.");
        }
        finally { release.Set(); }
        await writer.FlushAsync();
        var reader = new LedgerReader(writer.DatabasePath, Character, LedgerPurpose.Character);
        check((await reader.DashboardAsync(All)).Coverage.All(c => c.Coverage == DomainCoverage.Gap), "Overflow left falsely current holdings.");
        writer.TryEnqueue(p.Project(Frame(175), At, 3).Observation!); await writer.FlushAsync();
        var d = await reader.DashboardAsync(All);
        check(d.Holdings.Single().Quantity == 175 && d.Totals.IsEmpty && d.Coverage.All(c => c.Coverage == DomainCoverage.LastKnown),
            "Rebaseline after rejection lost quantity or manufactured income.");
    }

    private static async Task RecorderAsync(string root, Action<bool, string> check)
    {
        await using var recorder = new CharacterLedgerRecorder(root);
        check(recorder.Status.Phase == RecordingPhase.Stopped, "Recorder auto-started.");
        recorder.Select(Character); await recorder.PendingTransition;
        var first = recorder.Status;
        check(first.Phase == RecordingPhase.Ready && first.Session.IsValid && first.Path!.Contains("ledger"), "Recorder failed to open real-character path.");
        recorder.Select(Character); await recorder.PendingTransition;
        check(recorder.Status.Session == first.Session, "Repeated context check changed sessions.");
        var p = Projector(first.Session);
        var initial = p.Project(Frame(20), At, 1).Observation!;
        check(recorder.TryEnqueue(initial) == AdmissionResult.Accepted, "Active recorder rejected capture.");
        var secondCharacter = new CharacterKey(GameRegion.Korea, 9003);
        recorder.Select(secondCharacter); await recorder.PendingTransition;
        var second = recorder.Status;
        check(second.LastClosed is { Storage.CleanShutdown: true, Storage.Completed: 1 } && second.Path != first.Path,
            "Character transition lost accepted data or reused DB.");
        check(recorder.TryEnqueue(initial) == AdmissionResult.WrongSession, "Old character wrote into new recorder.");
        check((await new LedgerReader(first.Path!, Character, LedgerPurpose.Character).DashboardAsync(All)).Holdings.Single().Quantity == 20,
            "Old character failed to drain during transition.");
        for (var i = 0; i < 15; i++) recorder.Select(i % 2 == 0 ? Character : secondCharacter);
        recorder.Select(null); await recorder.PendingTransition;
        check(recorder.Status.Phase == RecordingPhase.Stopped && recorder.TryEnqueue(initial) == AdmissionResult.Closed,
            "Rapid transitions left active writer/admission.");
        recorder.Select(Character); await recorder.PendingTransition;
        var next = recorder.Status;
        check(next.Phase == RecordingPhase.Ready && next.Session.Id != first.Session.Id, "Restart reused session.");
        check(recorder.TryEnqueue(initial) == AdmissionResult.WrongSession, "Old-session input admitted after restart.");
        p.Begin(next.Session); recorder.TryEnqueue(p.Project(Frame(0), At, 2).Observation!);
        await recorder.DisposeAsync();
        check(recorder.Status.LastClosed is { Storage.CleanShutdown: true, Storage.Pending: 0 } && recorder.Status.Phase == RecordingPhase.Stopped,
            "Dispose failed to drain accepted input.");
        var browser = new LedgerBrowser(); browser.Open(next.Path!, Character, LedgerPurpose.Character); await browser.PendingOperation;
        check(browser.State.Dashboard?.Holdings.Single().Quantity == 0 && browser.State.Dashboard.CleanShutdown, "Restarted recording unavailable in real browser.");
        await browser.StopAsync();
        // An explicit restart is needed after an open failure; Framework polling must not retry I/O every frame.
        var blockedRoot = Path.Combine(root, "blocked"); await File.WriteAllTextAsync(blockedRoot, "offline failure injection");
        await using var failed = new CharacterLedgerRecorder(blockedRoot);
        failed.Select(Character); await failed.PendingTransition;
        var fault = failed.Status;
        check(fault.Phase == RecordingPhase.Faulted && fault.Error is not null, "Open failure hidden.");
        failed.Select(Character); await failed.PendingTransition;
        check(failed.Status.Session == fault.Session, "Faulted open retried from repeated context poll.");
    }
}
