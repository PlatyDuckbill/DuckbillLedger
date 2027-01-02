using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private string Source(FlowCause cause, MoneySourceGroup? group) => group == MoneySourceGroup.Duty ? T(TextKey.DutyIncome) : Cause(cause);

    /// <summary>Gil and items that came together have the name of the gil, and what an exchange gave has the name of the exchange. What two players gave each other is one trade.</summary>
    private string? Together(LedgerActivity row)
    {
        return TradedBoth(row) ? T(TextKey.TradedBoth) : TogetherCause(row) is { } main ? Cause(main) : null;
    }

    private static bool TradedBoth(LedgerActivity row) => row.Causes is { IsDefaultOrEmpty: false, Length: > 1 } && row.Causes.All(cause => cause is FlowCause.ItemHandedOver or FlowCause.Received);

    private static FlowCause? TogetherCause(LedgerActivity row) => row.Causes is { IsDefaultOrEmpty: false, Length: > 1 } && BesideItems(row) is
        [FlowCause.QuestGil or FlowCause.GilObtained or FlowCause.DutyGil or FlowCause.RouletteBonus or FlowCause.AdventurerBonus or FlowCause.FirstTimeBonus or FlowCause.ServerBonus or FlowCause.ItemExchange] and var others ? others[0] : null;

    private static bool Received(FlowCause cause) => cause is FlowCause.ItemObtained or FlowCause.DutyLoot or FlowCause.DutyFinish or FlowCause.EnemyDrop;
    /// <summary>What is left when the items that came at the same moment are put aside.</summary>
    private static ImmutableArray<FlowCause> BesideItems(LedgerActivity row) => row.Causes.IsDefaultOrEmpty ? [] : [.. row.Causes.Where(cause => !Received(cause))];

    private string ActivityKind(LedgerActivity row)
    {
        if (row.Cause != FlowCause.Unspecified) return Cause(row.Cause);
        if (Together(row) is { } together) return together;
        if (!row.Causes.IsDefaultOrEmpty && row.Causes.Length > 1) return T(TextKey.MultipleAutomaticSources);
        if (row.ObservationKind == QuantityObservationKind.Baseline) return T(TextKey.BaselineObservation);
        if (row.ObservationKind == QuantityObservationKind.Mixed) return T(TextKey.MixedBaselineObservation);
        if (row.ObservationKind == QuantityObservationKind.Unknown) return T(TextKey.ObservationTypeUnknown);
        return row.Kind switch
        {
            "Baseline" => T(TextKey.StartingHoldings), "Equipment" => T(TextKey.EquipmentAttributes),
            "Evidence" => T(TextKey.CauseLogEvidence), "Gap" => T(TextKey.CoverageGap),
            "Annotation" => T(TextKey.UserAnnotation), "UserLink" => T(TextKey.UserLinks),
            _ => row.FlowKind switch { FlowKind.Acquisition => T(TextKey.Acquired), FlowKind.Expenditure => T(TextKey.Expended),
                FlowKind.Transfer => T(TextKey.FlowTransfer), FlowKind.Conversion => T(TextKey.Conversion), _ => T(TextKey.QuantityChange) },
        };
    }

    private bool NeutralObservation(LedgerActivity row) => row.ObservationKind == QuantityObservationKind.Baseline || row.Kind == "Equipment";

    private string ActivityState(LedgerActivity row) => NeutralObservation(row) ? T(TextKey.ObservationRecord) : C(row.Confidence);

    private string SelectedMoneyQuality(MoneySourceRow selected,bool? expenseOnly = null)
    {
        var confirmed = expenseOnly != true && selected.ConfirmedIncome > 0 || expenseOnly != false && selected.ConfirmedExpense > 0;
        var estimated = expenseOnly != true && selected.EstimatedIncome > 0 || expenseOnly != false && selected.EstimatedExpense > 0;
        return T((confirmed,estimated) switch
        {
            (true,true) => TextKey.MoneySelectedBoth,
            (true,false) => TextKey.Confirmed,
            (false,true) => TextKey.Estimated,
            _ => TextKey.Unknown
        });
    }

    private string ActivityQuality(LedgerActivity row) =>
        (row.SelectedMoney is { } selected ? SelectedMoneyQuality(selected) : ActivityState(row)) +
        (row.ObservationKind == QuantityObservationKind.Unknown ? " · " + T(TextKey.ObservationTypeUnknown) : "") +
        (row.HasGap ? " · " + T(TextKey.UnappliedChanges) : "") + (row.HasAdditionalChanges ? " · " + T(TextKey.AdditionalChanges) : "");

    private string ActivitySummary(LedgerActivity row, LedgerBrowserState state)
    {
        if (row.SelectedMoney is { } money) return $"+{money.Income(true):N0} / -{money.Expense(true):N0}";
        if (row.Amounts.IsEmpty && row.ObservationKind == QuantityObservationKind.Baseline)
            return T(row.HasGap ? TextKey.Unverified : TextKey.EmptyBaselineObservation);
        var summary = string.Join(" / ", row.Amounts.Take(3).Select(amount => ActivityAmount(amount, state)));
        return row.Amounts.Length > 3 ? summary + $" +{row.Amounts.Length - 3}" : summary;
    }

    private void DrawSelectedMoney(LedgerActivity row)
    {
        if (row.SelectedMoney is { } money) DrawSelectedMoney(money);
    }

    private void DrawSelectedMoney(MoneySourceRow money)
    {
        ImGui.TextWrapped(T(TextKey.MoneySelectedAmount) + (money.Cause == FlowCause.Unspecified ? "" : " · " + Source(money.Cause, money.Group)));
        if (money.ConfirmedIncome > 0 || money.ConfirmedExpense > 0)
            ImGui.TextWrapped($"{T(TextKey.Confirmed)} +{money.ConfirmedIncome:N0} / -{money.ConfirmedExpense:N0}");
        if (money.EstimatedIncome > 0 || money.EstimatedExpense > 0)
            ImGui.TextWrapped($"{T(TextKey.Estimated)} +{money.EstimatedIncome:N0} / -{money.EstimatedExpense:N0}");
        ImGui.TextDisabled(T(TextKey.MoneyOriginalAmounts));
    }

    private TextKey? ActivityNotice(LedgerActivity row) => row.ObservationKind switch
    {
        QuantityObservationKind.Baseline => TextKey.BaselineObservationNotice,
        QuantityObservationKind.Mixed => TextKey.MixedBaselineNotice,
        QuantityObservationKind.Unknown => TextKey.ObservationTypeUnknown,
        _ => null,
    };
}
