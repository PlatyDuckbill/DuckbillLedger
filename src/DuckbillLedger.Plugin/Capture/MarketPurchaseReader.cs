using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>The purchase message names the item but not the price. The game keeps its last purchase beside it.
/// Framework-only copy of that record: no request, write or hook, and no pointer escapes.</summary>
internal static unsafe class MarketPurchaseReader
{
    public static bool TryRead(AssetKey bought, int quantity, out AssetKey asset, out int gil)
    {
        asset = bought; gil = 0;
        var proxy = InfoProxyItemSearch.Instance();
        if (proxy is null) return false;
        var last = proxy->LastPurchasedMarketboardItem; var total = (long)last.UnitPrice * last.Quantity + last.TotalTax;
        if (last.ItemId != bought.Id || last.Quantity != quantity || last.UnitPrice == 0 || total > int.MaxValue || bought.IsHq && !last.IsHqItem) return false;
        asset = new(AssetNamespace.Item, bought.Id, last.IsHqItem); gil = (int)total; return true;
    }
}
