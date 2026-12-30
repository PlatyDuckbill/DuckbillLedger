using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>The shops of the game data as price lines. Only sheets are used here, so that a tool can check the same code against the installed game.</summary>
internal static class ShopSheets
{
    public static ImmutableDictionary<AssetKey, ImmutableArray<ShopOffer>> Read(ExcelSheet<TomestonesItem> tomestoneSheet, ExcelSheet<SpecialShop> shops, ExcelSheet<GCScripShopCategory> categories, SubrowExcelSheet<GCScripShopItem> seals)
    {
        var tomestones = tomestoneSheet.Where(row => row.Tomestones.RowId != 0 && row.Item.RowId != 0).GroupBy(row => row.Tomestones.RowId).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Item.RowId);
        var special = shops.SelectMany(shop => shop.Item.Select(line => ShopOffers.Read(shop.RowId, line.ReceiveItems.Select(part => (part.Item.RowId, part.ReceiveCount, part.ReceiveHq)),
            line.ItemCosts.Select(cost => new ShopOffers.Cost(cost.ItemCost.RowId, cost.CurrencyCost, cost.CostType, cost.CollectabilityCost)), tomestones)));
        var companies = categories.ToDictionary(row => row.RowId, row => ItemNotice.Seals(row.GrandCompany.RowId)?.Id ?? 0);
        var company = seals.SelectMany(rows => rows).Where(row => row.Item.RowId != 0).Select(row => ShopOffers.Read(row.RowId, [(row.Item.RowId, 1u, false)],
            [new ShopOffers.Cost(companies.GetValueOrDefault(row.RowId), row.CostGCSeals, ShopOffers.ItemCost, 0)], tomestones));
        return ShopOffers.Index(special.Concat(company).OfType<ShopOffer>());
    }
}
