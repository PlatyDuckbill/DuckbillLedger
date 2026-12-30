using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyTrendAdmissionScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var checks = 0;
        void Verify(bool ok, string message) { check(ok, message); checks++; }
        var character = new CharacterKey(GameRegion.Korea, 9957);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var folder = Path.Combine(root, "money-trend-admission"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        foreach (var (sequence, before, after) in new (long, long?, long)[] { (1, null, 1000), (2, 1000, 1010) })
        {
            var envelope = new CaptureEnvelope(character, new(session.Id, "offline-admission", sequence), at.AddTicks(sequence), sequence,
                "offline", "synthetic trend request admission", [new(wallet, 1, before is null, true, [new(gil, "Gil", true, before, after)])],
                before is { } b ? [new(wallet, gil, "Gil", true, FlowKind.Unknown, after-b, Confidence.Unclassified, true, "synthetic quantity")] : []);
            if (writer.TryEnqueue(envelope) != AdmissionResult.Accepted) throw new InvalidOperationException("Admission fixture rejected.");
        }
        await writer.FlushAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken userToken = default;
        // Existing injectable operation provides a deterministic busy interval. It
        // writes no annotation: this tests request ownership, not manual features.
        var browser = new LedgerBrowser(saveAnnotation: async (_, _, token) =>
        {
            userToken = token; entered.TrySetResult(); await release.Task;
            throw new OperationCanceledException();
        });
        try
        {
            var fresh = browser.PendingOperation;
            var foreign = new MoneyFlowSnapshot(Guid.NewGuid(), Guid.Empty, 0, new(at.AddDays(-1), at.AddDays(1)), wallet,
                null, null, null, [], null, 0, 0, 0, 0, 0);
            Verify(!browser.TryLoadMoneyTrend(foreign, StatisticsPeriod.Day) && ReferenceEquals(fresh, browser.PendingOperation),
                "Unprepared trend admission started work.");
            browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
            var money = browser.State.MoneyFlow!;
            Verify(browser.State.Error is null && money.UnresolvedIn == 10 && money.LastBalance == 1010, "Admission money fixture not prepared.");
            Verify(browser.TryLoadMoneyTrend(money, StatisticsPeriod.Day), "Idle matching money request rejected."); await browser.PendingOperation;
            var chart = browser.State.MoneyTrend;
            Verify(chart is not null && chart.Matches(money) && chart.Points.Sum(p=>p.UnresolvedIn) == 10, "Admitted trend lost exact fence/amount.");
            var idle = browser.PendingOperation;
            Verify(!browser.TryLoadMoneyTrend(money with { }, StatisticsPeriod.Day) && ReferenceEquals(idle, browser.PendingOperation) &&
                ReferenceEquals(chart, browser.State.MoneyTrend), "Equal-value stale DTO invalidated graph or replaced work.");
            Verify(!browser.TryLoadMoneyTrend(foreign, StatisticsPeriod.Day) && ReferenceEquals(chart, browser.State.MoneyTrend), "Foreign source accepted.");
            Verify(!browser.TryLoadMoneyTrend(money, (StatisticsPeriod)999) && ReferenceEquals(idle, browser.PendingOperation) &&
                browser.State.Error is null, "Invalid automatic period scheduled a failing request.");
            browser.SaveAnnotation(browser.State.Rows[0], 0, UserClassification.Other, "synthetic held operation");
            var held = browser.PendingOperation;
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Verify(browser.State.Busy && !userToken.IsCancellationRequested, "Held user operation not active.");
            Verify(!browser.TryLoadMoneyTrend(money, StatisticsPeriod.Week), "Graph preparation interrupted held user operation.");
            Verify(ReferenceEquals(held, browser.PendingOperation) && !userToken.IsCancellationRequested && browser.State.Busy,
                "Rejected request changed task/cancelled user ownership.");
            Verify(ReferenceEquals(chart, browser.State.MoneyTrend) && ReferenceEquals(money, browser.State.MoneyFlow),
                "Rejected request cleared graph or money while user operation active.");
            release.TrySetResult(); await held;
            Verify(!browser.State.Busy && browser.State.Error is null && ReferenceEquals(chart, browser.State.MoneyTrend),
                "Held-operation completion failed to preserve current graph.");
            Verify(browser.TryLoadMoneyTrend(money, StatisticsPeriod.Week), "Rejected busy request poisoned later retry."); await browser.PendingOperation;
            Verify(browser.State.MoneyTrend is { Period: StatisticsPeriod.Week } week && week.Matches(money), "Retry changed period/fence.");
            browser.Refresh(); await browser.PendingOperation;
            var refreshed = browser.State.MoneyFlow!; idle = browser.PendingOperation;
            Verify(!ReferenceEquals(money, refreshed) && refreshed.Fence == money.Fence, "Same-fence refresh fixture failed.");
            Verify(!browser.TryLoadMoneyTrend(money, StatisticsPeriod.Day) && ReferenceEquals(idle, browser.PendingOperation) && browser.State.MoneyTrend is null,
                "Old draw frame accepted after same-fence refresh.");
            Verify(browser.TryLoadMoneyTrend(refreshed, StatisticsPeriod.Month), "Fresh draw after source refresh rejected."); await browser.PendingOperation;
            Verify(browser.State.MoneyTrend is { Period: StatisticsPeriod.Month } month && month.Matches(refreshed), "Fresh request used old view.");
            browser.CreateOffline(Path.Combine(folder, "second")); await browser.PendingOperation;
            var second = browser.State.MoneyFlow!; idle = browser.PendingOperation;
            Verify(!browser.TryLoadMoneyTrend(refreshed, StatisticsPeriod.Day) && ReferenceEquals(idle, browser.PendingOperation) &&
                ReferenceEquals(second, browser.State.MoneyFlow), "Old source frame scheduled against replacement ledger.");
            Verify(browser.TryLoadMoneyTrend(second, StatisticsPeriod.Day), "New source matching request rejected."); await browser.PendingOperation;
            Verify(browser.State.MoneyTrend!.Matches(second), "New source graph crossed dataset/revision.");
            await browser.StopAsync(); idle = browser.PendingOperation; chart = browser.State.MoneyTrend;
            Verify(!browser.TryLoadMoneyTrend(second, StatisticsPeriod.Day) && ReferenceEquals(idle, browser.PendingOperation) &&
                ReferenceEquals(chart, browser.State.MoneyTrend), "Stopped browser admission mutated state or task.");
            await File.WriteAllTextAsync(Path.Combine(folder, "summary.json"), JsonSerializer.Serialize(new { Synthetic=true, Checks=checks,
                Scope="Real managed browser/SQLite with deterministic injected busy operation;no annotation write,game,userDB or visual proof." }));
        }
        finally { release.TrySetResult(); await browser.StopAsync(); }
    }
}
