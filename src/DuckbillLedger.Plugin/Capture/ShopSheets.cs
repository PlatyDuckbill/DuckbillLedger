using System.Collections.Immutable;
using System.Runtime.InteropServices;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>The shops of the game data as price lines. Only sheets are used here, so that a tool can check the same code against the installed game.</summary>
internal static class ShopSheets
{
    public static IReadOnlyDictionary<AssetKey, ImmutableArray<ShopOffer>> Read(ExcelSheet<TomestonesItem> tomestoneSheet, ExcelSheet<SpecialShop> shops, ExcelSheet<GCScripShopCategory> categories, SubrowExcelSheet<GCScripShopItem> seals, ExcelSheet<Item> items, ExcelSheet<TripleTriadCardResident> cards)
    {
        var tomestones = tomestoneSheet.Where(row => row.Tomestones.RowId != 0 && row.Item.RowId != 0).GroupBy(row => row.Tomestones.RowId).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Item.RowId);
        var special = Special(shops, tomestones);
        var companies = categories.ToDictionary(row => row.RowId, row => ItemNotice.Seals(row.GrandCompany.RowId)?.Id ?? 0);
        var company = seals.SelectMany(rows => rows).Where(row => row.Item.RowId != 0).Select(row => ShopOffers.Read(row.RowId, [(row.Item.RowId, 1u, false)],
            [new ShopOffers.Cost(companies.GetValueOrDefault(row.RowId), row.CostGCSeals, ShopOffers.ItemCost, 0)], tomestones));
        return ShopOffers.Index(special.Concat(company).OfType<ShopOffer>(), Cards(items, cards).OfType<ShopOffer>());
    }

    private const uint CardUse = 3357;
    // The item names its card, and the card what it gives at the counter of the Gold Saucer. Some cards are not taken there.
    private static IEnumerable<ShopOffer?> Cards(ExcelSheet<Item> items, ExcelSheet<TripleTriadCardResident> cards) => items.Where(row => row.ItemAction.RowId != 0 && row.ItemAction.ValueNullable?.Action.RowId == CardUse)
        .Select(row => cards.TryGetRow(row.ItemAction.Value.Data[0], out var card) && card.SaleValue > 0 ? ShopOffers.Card(row.RowId, card.SaleValue) : null);

    // Each shop has room for sixty lines and most are empty. Nothing is made for those: together they were over 100 MB of memory to clean up, while the game waits.
    private static IEnumerable<ShopOffer?> Special(ExcelSheet<SpecialShop> shops, IReadOnlyDictionary<uint, uint> tomestones)
    {
        var received = new List<(uint Id, uint Count, bool Hq)>(); var costs = new List<ShopOffers.Cost>();
        foreach (var shop in shops)
        {
            var lines = shop.Item;
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i]; received.Clear(); costs.Clear();
                var gives = line.ReceiveItems;
                for (var n = 0; n < gives.Count; n++) { var part = gives[n]; if (part.Item.RowId != 0) received.Add((part.Item.RowId, part.ReceiveCount, part.ReceiveHq)); }
                if (received.Count == 0) continue;
                var takes = line.ItemCosts;
                for (var n = 0; n < takes.Count; n++) { var cost = takes[n]; if (cost.CurrencyCost != 0) costs.Add(new(cost.ItemCost.RowId, cost.CurrencyCost, cost.CostType, cost.CollectabilityCost)); }
                if (costs.Count > 0) yield return ShopOffers.Read(shop.RowId, CollectionsMarshal.AsSpan(received), CollectionsMarshal.AsSpan(costs), tomestones);
            }
        }
    }

    /// <summary>How the use of an item shows.</summary>
    public static UseWay Use(Item row) => row.ItemAction.ValueNullable is { } action ? UseWay.Read(action.Action.RowId, action.Data[0], action.Data[1], action.DataHQ[1], row.CastTimeSeconds, row.Cooldowns) : default;

    public const string Appraisers = "LotteryExchangeShop";
    private const int AppraisedItems = 32;

    /// <summary>The items that are opened: from the bags, by the kind of their use, and at a person, by the table of the appraisers.</summary>
    public static ImmutableDictionary<uint, ImmutableArray<Openable>> Openable(ExcelSheet<Item> items, ExcelSheet<RawRow> appraisers)
    {
        var bags = items.Where(row => row.RowId > 19 && row.ItemAction.RowId != 0 && !row.Name.IsEmpty && row.ItemAction.IsValid)
            .Select(row => (Item: row.RowId, Way: Openables.Read(row.ItemAction.Value.Action.RowId, row.ItemAction.Value.Data[0]))).Where(row => row.Way is not null).Select(row => (row.Item, row.Way!));
        // The name comes first, then 32 items, and then how many of each are taken.
        var people = appraisers.Where(row => row.Columns.Count > 2 * AppraisedItems).SelectMany(row => Openables.Appraiser(Numbers(row, 1), Numbers(row, 1 + AppraisedItems)));
        return Openables.Index(bags.Concat(people));
    }

    private static uint[] Numbers(RawRow row, int first) => [.. Enumerable.Range(first, AppraisedItems).Select(column => row.ReadColumn(column) switch
    { uint value => value, int value and > 0 => (uint)value, ushort value => value, short value and > 0 => (uint)value, byte value => value, sbyte value and > 0 => (uint)value, _ => 0u })];
}
