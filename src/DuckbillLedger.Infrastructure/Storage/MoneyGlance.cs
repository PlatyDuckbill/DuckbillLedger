using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

/// <summary>The income and the expense of one short period, as the first page shows them. Gil without a known source is beside them.</summary>
public sealed record MoneyGlanceValue(CharacterKey Character, MoneyPeriodPreset Period, HistoryRange Range, long Income, long Expense, long UnknownIn, long UnknownOut)
{
    public long Net => Income - Expense;
}

/// <summary>Keeps the totals of the recorded character ready while no window is open. It looks only at numbers that the recorder
/// already has, and reads the ledger on a thread of its own, only after something was saved or the period moved on.</summary>
public sealed class MoneyGlance(Action<Exception>? reportError = null, TimeProvider? timeProvider = null)
{
    private sealed record Wanted(string Path, CharacterKey Character, long Commit, MoneyPeriodPreset Period, DateTimeOffset From);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly CancellationTokenSource stop = new();
    private volatile MoneyGlanceValue? value;
    private Task reading = Task.CompletedTask;
    private Wanted? read;
    private long started;
    private TimeSpan cost;
    private volatile bool failed;
    private bool reported;

    public Task Pending => reading;
    /// <summary>Null until the ledger of this character and this period was read.</summary>
    public MoneyGlanceValue? Value => value;

    /// <summary>Called from time to time by one thread. It never waits. True when a read was started.</summary>
    public bool Follow(CharacterRecordingStatus recording, MoneyPeriodPreset period, DateTimeOffset? session)
    {
        if (stop.IsCancellationRequested || !reading.IsCompleted) return false;
        if (recording is not { Phase: RecordingPhase.Ready, Path: { } path, Storage: { } storage }) { value = null; read = null; return false; }
        var range = MoneyPeriods.Range(period, clock.GetUtcNow(), clock.LocalTimeZone, session: session); var character = recording.Session.Character;
        var wanted = new Wanted(path, character, storage.LastCommit, period, range.FromUtc);
        if (wanted == read) return false;
        // Another character, period or day must not show the old numbers. New records can wait a moment.
        var other = read is null || read with { Commit = wanted.Commit } != wanted;
        if (other) value = null;
        else if (clock.GetElapsedTime(started) < LedgerBrowser.LiveRefreshInterval(cost) || failed && clock.GetElapsedTime(started) < TimeSpan.FromMinutes(1)) return false;
        read = wanted; started = clock.GetTimestamp(); failed = false; var token = stop.Token;
        reading = Task.Run(async () =>
        {
            try
            {
                var money = await new LedgerReader(path, character, LedgerPurpose.Character).MoneyFlowAsync(range, cancellationToken: token).ConfigureAwait(false);
                value = new(character, period, range, money.Income(true), money.Expense(true), money.UnresolvedIn, money.UnresolvedOut);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception exception)
            {
                // Old numbers would look like today's. One line in the log is enough for one cause.
                value = null; failed = true; if (!reported) { reported = true; reportError?.Invoke(exception); }
            }
            finally { cost = clock.GetElapsedTime(started); }
        }, CancellationToken.None);
        return true;
    }

    public async Task StopAsync()
    {
        stop.Cancel();
        await reading.ConfigureAwait(false);
    }
}
