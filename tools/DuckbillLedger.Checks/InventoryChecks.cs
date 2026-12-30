using DuckbillLedger.Core;
using DuckbillLedger.Core.Inventory;

internal static class InventoryChecks
{
    public static void Run(Action<bool, string> check)
    {
        var state = new OwnedInventoryState();
        var session = Guid.NewGuid();
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var item = new AssetKey(AssetNamespace.Item, 4220);
        InventoryValue G(long quantity) => new(gil, quantity);
        InventoryValue I(long quantity) => new(item, quantity);
        void Seed(InventoryContext context, int container, long seq, params InventoryValue[] values) =>
            check(state.TrySetBaseline(context, container, seq, values, SnapshotEvidence.VerifiedReceipt, Guid.NewGuid()),
                "Explicit simulated receipt baseline was rejected.");

        state.BeginSession(session, new(GameRegion.Korea, 100));
        var body = state.CharacterContext;
        state.SelectRetainer(201);
        var r1 = state.RetainerContext;
        var r1Gil = new InventoryDomain(r1.Owner, 12000);
        check(G(0).IsValid && !G(0).IsEmpty && !default(AssetKey).IsValid,
            "Known zero currency was confused with an empty or unknown value.");
        check(!state.TrySetBaseline(r1, 12000, 1, [G(0)], SnapshotEvidence.Unverified) &&
            !state.TrySetBaseline(r1, 12000, 1, [G(0)], SnapshotEvidence.CurrentCharacterView) &&
            !state.TrySetBaseline(r1, 12000, 1, [G(0)], SnapshotEvidence.VerifiedReceipt),
            "Retainer baseline accepted Ready/Loaded-style evidence without a receipt.");

        // These receipts are synthetic test inputs. Runtime does not issue them.
        Seed(body, 2000, 1, G(92075));
        Seed(r1, 12000, 1, G(0));
        var source = state.Observe(body, 2000, 0, 2, G(92075), G(91075));
        var target = state.Observe(r1, 12000, 0, 2, G(0), G(1000));
        var receipt = new TransferReceipt(Guid.NewGuid(), session, source.Delta!.Value.Domain,
            target.Delta!.Value.Domain, gil, 1000, 2, 2);
        check(source.HasChange && target.HasChange &&
            VerifiedTransferMatcher.Match(receipt, source.Delta.Value, target.Delta.Value)?.Quantity == 1000,
            "Verified body-to-retainer deposit did not conserve 1000 gil.");
        check(state.Observe(body, 2000, 0, 3, G(91075), G(0)).HasChange &&
            state.Observe(r1, 12000, 0, 3, G(1000), G(92075)).HasChange,
            "Deposit of remaining balance to known zero failed.");
        check(state.Observe(body, 2000, 0, 4, G(0), G(92075)).HasChange &&
            state.Observe(r1, 12000, 0, 4, G(92075), G(0)).HasChange,
            "Withdrawal from known zero wallet failed.");

        // Actual report3 failure trigger: public SDK compares cached R1 against incoming R2.
        state.SelectRetainer(202);
        var r2 = state.RetainerContext;
        var r2Gil = new InventoryDomain(r2.Owner, 12000);
        var switched = state.Observe(r2, 12000, 0, 5, G(0), G(460_000_000));
        check(switched.Admission == InventoryAdmission.AwaitingSnapshot && !switched.HasChange,
            "Switch to R2 manufactured 460 million gil income.");
        var pending = state.View(r2Gil)!;
        check(pending.LastBaseline.Length == 0 && pending.PendingAfter[0] == G(460_000_000) &&
            pending.Availability == DomainAvailability.AwaitingSnapshot,
            "Unverified switch was lost or silently promoted to a baseline.");
        check(state.View(r1Gil)!.LastBaseline[0] == G(0), "R2 replaced R1's private baseline.");
        check(state.Observe(r1, 12000, 0, 6, G(0), G(1)).Admission == InventoryAdmission.StaleContext,
            "Late R1 callback was accepted under R2.");
        check(!state.TrySetBaseline(r2, 12000, 5, [G(460_000_000)], SnapshotEvidence.VerifiedReceipt, Guid.NewGuid()),
            "Snapshot at or before a pending event overwrote newer observations.");
        Seed(r2, 12000, 6, G(460_000_000));
        check(state.View(r2Gil)!.PendingAfter.Count == 0, "Receipt promotion left stale pending values.");
        var out5000 = state.Observe(r2, 12000, 0, 7, G(460_000_000), G(459_995_000));
        var in5000 = state.Observe(body, 2000, 0, 7, G(92075), G(97075));
        var withdrawReceipt = new TransferReceipt(Guid.NewGuid(), session, r2Gil, in5000.Delta!.Value.Domain, gil, 5000, 7, 7);
        check(VerifiedTransferMatcher.Match(withdrawReceipt, out5000.Delta!.Value, in5000.Delta.Value) is not null,
            "R2 withdrawal failed after an explicit simulated fresh receipt.");
        check(state.Observe(body, 2000, 0, 8, G(97075), G(92075)).HasChange &&
            state.Observe(r2, 12000, 0, 8, G(459_995_000), G(460_000_000)).HasChange &&
            state.View(r2Gil)!.LastBaseline[0].Quantity + state.View(in5000.Delta.Value.Domain)!.LastBaseline[0].Quantity == 460_092_075,
            "R2 round-trip did not conserve the observed combined balance.");

        state.SelectRetainer(0);
        state.SelectRetainer(202);
        var reopened = state.RetainerContext;
        check(reopened != r2 && state.View(r2Gil)!.LastBaseline[0] == G(460_000_000),
            "Reopen discarded historical baseline or reused the previous context.");
        check(state.Observe(reopened, 12000, 0, 9, G(0), G(460_000_000)).Admission == InventoryAdmission.AwaitingSnapshot &&
            !state.TrySetBaseline(r2, 12000, 10, [G(1)], SnapshotEvidence.VerifiedReceipt, Guid.NewGuid()),
            "Same-retainer reopen reused continuity or accepted an old receipt context.");
        Seed(reopened, 12000, 10, G(460_000_000));
        var mismatch = state.Observe(reopened, 12000, 0, 11, G(7), G(8));
        check(mismatch.Admission == InventoryAdmission.BeforeMismatch && !mismatch.HasChange &&
            state.View(r2Gil)!.Availability == DomainAvailability.NeedsReconciliation &&
            state.View(r2Gil)!.LastBaseline[0] == G(460_000_000),
            "Unexpected SDK Before was adopted instead of requiring reconciliation.");
        check(!state.Observe(reopened, 12000, 0, 12, G(8), G(9)).HasChange &&
            state.Observe(reopened, 12000, 0, 12, G(9), G(10)).Admission == InventoryAdmission.StaleSequence,
            "Mismatch recovery or duplicate event bypassed reconciliation.");
        check(!state.TrySetBaseline(reopened, 12000, 13, [new(gil, -1)], SnapshotEvidence.VerifiedReceipt, Guid.NewGuid()) &&
            state.View(r2Gil)!.LastBaseline[0] == G(460_000_000), "Invalid snapshot mutated the last baseline.");
        Seed(reopened, 12000, 13, G(460_000_000));
        check(state.Observe(reopened, 12000, 0, 14, G(460_000_000), G(460_000_000)).Admission == InventoryAdmission.NoChange,
            "Unchanged values became a transaction.");
        var isolated = state.View(r2Gil)!;
        isolated.LastBaseline[0] = G(999);
        check(state.View(r2Gil)!.LastBaseline[0] == G(460_000_000), "UI snapshot could mutate capture state.");
        state.InvalidateContinuity();
        check(!state.Observe(reopened, 12000, 0, 15, G(460_000_000), G(1)).HasChange,
            "Capture gap was bridged as a huge spend.");

        // Per-slot items: movements/replacements cannot become same-asset transfers by amount alone.
        Seed(body, 0, 1, I(1));
        Seed(reopened, 10003, 1, default(InventoryValue));
        var itemOut = state.Observe(body, 0, 0, 2, I(1), default).Delta!.Value;
        var itemIn = state.Observe(reopened, 10003, 0, 2, default, I(1)).Delta!.Value;
        var itemReceipt = new TransferReceipt(Guid.NewGuid(), session, itemOut.Domain, itemIn.Domain, item, 1, 2, 2);
        check(VerifiedTransferMatcher.Match(itemReceipt, itemOut, itemIn) is not null,
            "Verified item4220 transfer with empty slots was rejected.");
        check(VerifiedTransferMatcher.Match(itemReceipt with { Id = Guid.Empty }, itemOut, itemIn) is null &&
            VerifiedTransferMatcher.Match(itemReceipt, itemOut with { Evidence = SnapshotEvidence.CurrentCharacterView }, itemIn) is null,
            "Equal amounts without verified receipt/evidence were matched.");
        check(VerifiedTransferMatcher.Match(itemReceipt with { Quantity = 2 }, itemOut, itemIn) is null &&
            VerifiedTransferMatcher.Match(itemReceipt with { FromSequence = 3 }, itemOut, itemIn) is null &&
            VerifiedTransferMatcher.Match(itemReceipt with { Session = Guid.NewGuid() }, itemOut, itemIn) is null,
            "Receipt did not bind quantity, event sequence and session.");
        check(VerifiedTransferMatcher.Match(itemReceipt with { Asset = gil }, itemOut, itemIn) is null &&
            VerifiedTransferMatcher.Match(itemReceipt, itemOut, itemIn with { Before = new(new AssetKey(AssetNamespace.Item, 42582), 1) }) is null,
            "Asset replacement became a transfer.");
        check(VerifiedTransferMatcher.Match(itemReceipt, itemOut with { Sequence = 0 }, itemIn) is null &&
            VerifiedTransferMatcher.Match(itemReceipt, itemOut, itemIn with { Context = itemIn.Context with { Owner = body.Owner } }) is null,
            "Invalid sequence or mismatched context owner was matched.");
        check(state.TrySetBaseline(body, 1, 1, [I(1)], SnapshotEvidence.CurrentCharacterView) &&
            state.Observe(body, 1, 0, 2, I(1), default).Delta!.Value.Evidence == SnapshotEvidence.CurrentCharacterView,
            "Character observations lost their lower evidence level.");
        check(state.Observe(body, -1, 0, 99, default, default).Admission == InventoryAdmission.Invalid &&
            state.Observe(body, 0, 1000, 99, default, default).Admission == InventoryAdmission.Invalid &&
            state.View(itemOut.Domain)!.Availability == DomainAvailability.NeedsReconciliation &&
            !state.Observe(body, 0, 0, 100, default, I(1)).HasChange,
            "Invalid sample was accepted or left a damaged domain's continuity intact.");
        var oldBody = body;
        state.BeginSession(Guid.NewGuid(), new(GameRegion.Korea, 101));
        check(state.View(r1Gil) is null && state.Summary() == default &&
            state.Observe(oldBody, 2000, 0, 100, G(92075), G(1)).Admission == InventoryAdmission.StaleContext,
            "Previous character/session inventory leaked into the next session.");
        body = state.CharacterContext;
        for (var i = 0; i < 128; i++) state.Observe(body, i, 0, 1, default, I(1));
        check(state.Summary().Domains == 128 &&
            state.Observe(body, 128, 0, 1, default, I(1)).Admission == InventoryAdmission.CapacityExceeded,
            "Domain retention was unbounded.");
        state.Clear();
        check(state.Summary() == default && state.CharacterContext == default && state.RetainerContext == default,
            "Reset retained private inventory state.");

        state.BeginSession(Guid.NewGuid(), new(GameRegion.Korea, 100));
        state.SelectRetainer(201);
        r1 = state.RetainerContext;
        for (var i = 0; i < 1000; i++) state.Observe(r1, 10000, i, i + 1, default, I(1));
        for (var i = 1001; i <= 1100; i++) state.Observe(r1, 10000, 0, i, default, I(1));
        var allocationBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 1101; i <= 101100; i++) state.Observe(r1, 10000, 0, i, default, I(1));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocationBefore;
        check(allocated == 0, $"Warmed Core staging allocated {allocated} bytes for repeated known slots.");
        check(state.View(new(r1.Owner, 10000))!.PendingAfter.Count == 1000 && state.Summary().Domains == 1,
            "Repeated pending changes grew retained state beyond slot/domain bounds.");
    }
}
