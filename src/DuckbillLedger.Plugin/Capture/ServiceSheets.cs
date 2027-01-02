using System.Collections.Immutable;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>What one person of the game data takes for a service. Only sheets are used here, so that a tool can check the same code against the installed game.</summary>
internal static class ServiceSheets
{
    public static ImmutableArray<ServicePrice> Read(uint person, ExcelSheet<ENpcBase> people, ExcelSheet<Warp> ways, ExcelSheet<ChocoboTaxiStand> stands, ExcelSheet<MateriaGrade> grades, ExcelSheet<TripleTriad> matches, ExcelSheet<CustomTalk> talks)
    {
        if (!people.TryGetRow(person, out var row)) return [];
        var found = ImmutableArray.CreateBuilder<ServicePrice>();
        foreach (var handler in row.ENpcData)
        {
            var id = handler.RowId;
            if (id == 0) continue;
            if (id == ServicePrices.Melding) found.AddRange(grades.Where(grade => grade.MeldFee > 0).Select(grade => new ServicePrice(FlowCause.MeldFee, grade.MeldFee)));
            else if (id == ServicePrices.DailyLottery) found.Add(new(FlowCause.LotteryTicket, ServicePrices.LotteryTicket));
            else if (id is ServicePrices.WeeklySale or ServicePrices.WeeklyPrize) found.Add(new(FlowCause.WeeklyLottery, 0));
            else if (id == ShopOffers.PointCounter) found.Add(new(FlowCause.PointExchange, 0));
            else if (ways.TryGetRow(id, out var way)) { if (way.WarpCondition.ValueNullable is { Gil: > 0 } terms && way.TerritoryType.RowId > 0) found.Add(new(FlowCause.PaidTravel, terms.Gil, way.TerritoryType.RowId)); }
            else if (stands.TryGetRow(id, out var stand)) found.AddRange(stand.TargetLocations.Where(ride => ride.RowId != 0 && ride.ValueNullable is { Fare: > 0 }).Select(ride => new ServicePrice(FlowCause.ChocoboPorter, ride.Value.Fare)));
            else if (matches.TryGetRow(id, out var match)) { if (match.Fee > 0) found.Add(new(FlowCause.CardMatch, match.Fee)); }
            else if (talks.TryGetRow(id, out var talk) && talk.Name.ExtractText().StartsWith(ServicePrices.EventTalk, StringComparison.Ordinal))
                found.AddRange(talk.Script.Where(line => line.ScriptArg > 0 && line.ScriptInstruction.ExtractText() == ServicePrices.EventPrice).Select(line => new ServicePrice(FlowCause.EventFee, line.ScriptArg)));
        }
        return [.. found.Distinct()];
    }
}
