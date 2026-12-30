using DuckbillLedger.Core.Ledger;

internal static class MoneySourceChecks
{
    public static void Run(Action<bool, string> check)
    {
        var first = new MoneySourceRow(FlowCause.NpcPurchase, 1000, 30, 2000, 70);
        var second = new MoneySourceRow(FlowCause.GilObtained, 3000, 90, 0, 10);
        var snapshot = new MoneyFlowSnapshot(Guid.Empty, Guid.Empty, 1,
            new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1)),
            new("character", 99, 2000), null, null, null, [first, second], null, 999, 888, 1, 2, 3);
        check(snapshot.ExpenseShare(first, false) == .25m && snapshot.ExpenseShare(second, false) == .75m,
            "Confirmed expense shares used income, unresolved outflow or estimated amounts.");
        check(snapshot.ExpenseShare(first, true) == .5m && snapshot.ExpenseShare(second, true) == .5m,
            "Estimated expense shares did not follow the displayed expense denominator.");
        check(snapshot.IncomeShare(first, false) == .25m && snapshot.IncomeShare(first, true) == .5m,
            "Expense comparison changed income shares.");
        var empty = snapshot with { Sources = [] };
        check(empty.ExpenseShare(first, true) == 0 && empty.ExpenseShare(first, false) == 0,
            "Empty source denominator did not remain safe.");
        var onlyEstimates = snapshot with { Sources = [first with { ConfirmedExpense = 0 }, second with { ConfirmedExpense = 0 }] };
        check(onlyEstimates.ExpenseShare(onlyEstimates.Sources[0], false) == 0,
            "Hidden estimates created a confirmed expense share.");
        check(onlyEstimates.ExpenseShare(onlyEstimates.Sources[0], true) == .875m,
            "Estimated-only source shares used the wrong total.");
        var large = first with { ConfirmedExpense = long.MaxValue, EstimatedExpense = 0 };
        check((snapshot with { Sources = [large] }).ExpenseShare(large, false) == 1m,
            "Large valid expense share overflowed before decimal division.");
        var overflow = first with { ConfirmedExpense = long.MaxValue, EstimatedExpense = 1 };
        var rejected = false;
        try { _ = (snapshot with { Sources = [overflow] }).ExpenseShare(overflow, true); }
        catch (OverflowException) { rejected = true; }
        check(rejected, "Overflowing expense totals silently wrapped into a share.");
    }
}
