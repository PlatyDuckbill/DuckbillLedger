using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

/// <summary>Stored sources that people think of as one. A group exists only when reading:
/// no record, total or export is saved with it.</summary>
public enum MoneySourceGroup { Duty = 1 }

public static class MoneySourceGroups
{
    public static readonly ImmutableArray<MoneySourceGroup> All = [MoneySourceGroup.Duty];
    private static readonly ImmutableArray<FlowCause> Duty = [FlowCause.RouletteBonus, FlowCause.AdventurerBonus, FlowCause.FirstTimeBonus, FlowCause.DutyGil];

    public static ImmutableArray<FlowCause> Causes(MoneySourceGroup group) => group == MoneySourceGroup.Duty ? Duty : throw new ArgumentOutOfRangeException(nameof(group));
    public static MoneySourceGroup? Of(FlowCause cause) => Duty.Contains(cause) ? MoneySourceGroup.Duty : null;
    /// <summary>The group that holds every one of these sources, if there is one.</summary>
    public static MoneySourceGroup? Of(ImmutableArray<FlowCause> causes) =>
        causes.IsDefaultOrEmpty || Of(causes[0]) is not { } group || causes.Any(cause => Of(cause) != group) ? null : group;
}
