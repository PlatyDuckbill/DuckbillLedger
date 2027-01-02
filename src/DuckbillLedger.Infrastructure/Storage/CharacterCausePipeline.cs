using System.Diagnostics;
using System.Threading.Channels;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed record CausePipelineStatus(CauseMatchStatus Matching, int Queued, long Dropped, string? Error);

/// <summary>Only immutable IDs/observations cross this boundary. Candidate graph construction runs
/// on one owned worker, never on Framework/Draw. Context invalidation bypasses the bounded queue.</summary>
public sealed class CharacterCausePipeline : IAsyncDisposable
{
    private sealed record Input(long Generation, long Bytes, CaptureEnvelope? Quantity, CauseLog? Log, IReadEvidence? Move = null);
    private readonly object gate = new();
    private readonly Channel<Input> queue = Channel.CreateBounded<Input>(new BoundedChannelOptions(256)
    { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly Func<CaptureEnvelope, AdmissionResult> emit;
    private readonly Func<long> clock;
    private readonly Action<Exception>? reportError;
    private readonly CharacterCauseMatcher matcher;
    private readonly Task worker;
    private LedgerSession target;
    private long generation, bytes, dropped;
    private int queued;
    private bool disposed;
    private CausePipelineStatus state = new(new(0, 0, 0, 0, 0, 0), 0, 0, null);

    public CharacterCausePipeline(Func<CaptureEnvelope, AdmissionResult> emit, Action<Exception>? reportError = null,
        Func<long>? clock = null, long? ticksPerSecond = null)
    {
        this.emit = emit; this.reportError = reportError; this.clock = clock ?? Stopwatch.GetTimestamp;
        matcher = new(ticksPerSecond ?? Stopwatch.Frequency);
        worker = Task.Run(RunAsync);
    }

    public CausePipelineStatus Status { get { lock (gate) return state with { Queued = queued, Dropped = dropped + state.Matching.Dropped }; } }
    public void Begin(LedgerSession session)
    {
        if (!session.IsValid) throw new ArgumentException("Valid session required.");
        lock (gate)
        {
            if (disposed) return;
            target = session; generation++; dropped = 0;
            state = new(new(0, 0, 0, 0, 0, 0), queued, 0, null); Signal();
        }
    }
    public void Invalidate()
    { lock (gate) { if (disposed) return; generation++; Signal(); } }

    public bool AddQuantity(CaptureEnvelope quantity) => Offer(quantity.Id.Session, quantity.EstimatedBytes, quantity, null);
    public bool AddLog(CauseLog log) => Offer(log.Id.Session, 2048, null, log);
    public bool AddMove(IReadEvidence move) => Offer(move.Id.Session, 1024, null, null, move);
    /// <summary>A record together with what explains it. Loading another area forgets the records that still wait, but one that was already proven stays true.</summary>
    public bool AddExplained(CaptureEnvelope quantity, IReadEvidence move) => Offer(move.Id.Session, quantity.EstimatedBytes + 1024, quantity, null, move);
    private bool Offer(Guid session, long retained, CaptureEnvelope? quantity, CauseLog? log, IReadEvidence? move = null)
    {
        lock (gate)
        {
            if (disposed || !target.IsValid || session != target.Id) return false;
            if (bytes + retained > 4 * 1024 * 1024 || !queue.Writer.TryWrite(new(generation, retained, quantity, log, move)))
            { dropped++; generation++; Signal(); return false; }
            bytes += retained; queued++; Signal(); return true;
        }
    }
    private void Signal() { if (wake.CurrentCount == 0) try { wake.Release(); } catch (SemaphoreFullException) { } }

    private async Task RunAsync()
    {
        var active = default(LedgerSession);
        long version = -1;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                LedgerSession current; long currentVersion;
                lock (gate) { current = target; currentVersion = generation; }
                if (currentVersion != version)
                {
                    if (current != active && current.IsValid) matcher.Begin(current); else matcher.Invalidate();
                    active = current; version = currentVersion;
                }
                try
                {
                    for (var count = 0; count < 256 && queue.Reader.TryRead(out var input); count++)
                    {
                        lock (gate) { queued--; bytes -= input.Bytes; current = target; currentVersion = generation; }
                        // Begin/invalidate may arrive between the loop snapshot and dequeue. Adopt
                        // the latest control generation before deciding whether this input is stale.
                        if (currentVersion != version)
                        {
                            if (current != active && current.IsValid) matcher.Begin(current); else matcher.Invalidate();
                            active = current; version = currentVersion;
                        }
                        if (input.Generation != version)
                        {
                            var session = input.Quantity?.Id.Session ?? input.Log?.Id.Session ?? input.Move!.Id.Session;
                            lock (gate) if (session == target.Id) dropped++;
                            continue;
                        }
                        if (input.Quantity is { } quantity) matcher.AddQuantity(quantity);
                        if (input.Log is { } log) matcher.AddLog(log);
                        if (input.Move is { } move) matcher.AddMove(move);
                    }
                    var results = active.IsValid ? matcher.Advance(clock()) : [];
                    lock (gate)
                    {
                        if (!disposed && generation == version)
                        {
                            foreach (var result in results)
                                if (emit(result) != AdmissionResult.Accepted) { dropped++; matcher.Invalidate(); break; }
                            state = state with { Matching = matcher.Status };
                        }
                    }
                }
                catch (Exception exception)
                {
                    matcher.Invalidate();
                    lock (gate) if (generation == version) state = state with { Matching = matcher.Status, Error = exception.Message };
                    try { reportError?.Invoke(exception); } catch { }
                }
                var pending = matcher.Status;
                await wake.WaitAsync(pending.Quantities > 0 || pending.Logs > 0 || pending.Moves > 0 ? 50 : Timeout.Infinite, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            while (queue.Reader.TryRead(out _)) { }
            lock (gate) { queued = 0; bytes = 0; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) { if (!disposed) { disposed = true; generation++; queue.Writer.TryComplete(); stop.Cancel(); } }
        await worker.ConfigureAwait(false);
    }
}
