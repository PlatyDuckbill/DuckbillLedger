using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

/// <summary>A way is often paid right before the area changes, which makes the pipeline forget every record that still waits. Synthetic numbers only.</summary>
internal static class PaidServiceScenarios
{
    private const long Second = 1000; private const ulong Self = 9977;
    private static readonly DateTimeOffset At = new(2027, 1, 2, 15, 23, 0, TimeSpan.Zero);
    private static readonly LedgerSession Session = new(Guid.NewGuid(), new(GameRegion.Korea, Self));
    private static readonly AssetKey Gil = ServicePrices.Gil, Points = ServicePrices.Points;
    private static long made;

    private static CaptureEnvelope Own(AssetKey asset, long before, long after, long ticks = 10_000) => new(Session.Character, new(Session.Id, asset == Points ? CharacterCurrencyProjector.Source : CharacterInventoryProjector.Source, ++made), At.AddMilliseconds(ticks), ticks, "offline/v1", "synthetic",
        [new(new("character", Self, asset == Gil ? 2000 : CharacterCurrencyProjector.WalletContainer(29)), 1, false, true, [new(asset, "Item", true, before, after)])], []) { Place = new(128) };
    private static ServicePayment Paid(CaptureEnvelope q, FlowCause cause, long amount) => new(new(Session.Id, CauseLogContracts.LogSource, ++made), Guid.NewGuid(), cause, 1003584, amount, 0, q.Id.ToString(), q.ObservedAt, q.MonotonicTicks);

    // The area changes before the two seconds are over in which a record waits for its reason.
    public static async Task RunAsync(Action<bool, string> check)
    {
        long clock = 10_100; var results = new List<CaptureEnvelope>(); int Count() { lock (results) return results.Count; }
        async Task Wait(Func<bool> done) { for (var i = 0; i < 400 && !done(); i++) await Task.Delay(5); }
        await using var pipeline = new CharacterCausePipeline(value => { lock (results) results.Add(value); return AdmissionResult.Accepted; }, clock: () => Volatile.Read(ref clock), ticksPerSecond: Second);
        pipeline.Begin(Session); var q = Own(Gil, 1000, 960); var proof = Paid(q, FlowCause.PaidTravel, 40);
        check(pipeline.AddQuantity(q), "The pipeline refused a record."); await Wait(() => pipeline.Status.Matching.Quantities == 1); pipeline.Invalidate(); await Wait(() => pipeline.Status.Matching.Quantities == 0);
        Volatile.Write(ref clock, 30_000); pipeline.AddMove(proof); await Task.Delay(120); check(Count() == 0, "Evidence without its record gave a result.");
        check(pipeline.AddExplained(q, proof), "The pipeline refused a proven record."); await Wait(() => Count() > 0); check(Count() == 1 && results[0] is { ContractVersion: ServicePayment.Version, Flows: [{ Cause: FlowCause.PaidTravel, Quantity: 40 }] }, "A payment right before an area change was lost.");
        // The usual case: the record still waits, and must not be used twice.
        var ticket = Own(Points, 90, 80, 40_000); var paid = Paid(ticket, FlowCause.LotteryTicket, 10); Volatile.Write(ref clock, 41_300); pipeline.AddQuantity(ticket); pipeline.AddExplained(ticket, paid); await Wait(() => pipeline.Status.Matching.Moves == 1); check(Count() == 1, "A payment was named too early.");
        Volatile.Write(ref clock, 42_100); await Wait(() => Count() > 1); await Task.Delay(120); check(Count() == 2 && results[1].Flows is [{ Cause: FlowCause.LotteryTicket }], "A payment was not named exactly once.");
    }
}
