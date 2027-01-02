using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>What the shops of the game data take and give, and the items that can teach something. Read once, away from game callbacks. Without it nothing is explained by it.</summary>
internal sealed class GameShopOffers(IDataManager data, IPluginLog log)
{
    private Task<IReadOnlyDictionary<AssetKey, ImmutableArray<ShopOffer>>>? offers;
    private Task<ImmutableHashSet<uint>>? usable;
    private Task<ImmutableDictionary<uint, ImmutableArray<Openable>>>? opened;

    public void Start()
    {
        offers ??= Task.Run(() =>
        {
            try { return ShopSheets.Read(data.GetExcelSheet<TomestonesItem>(), data.GetExcelSheet<SpecialShop>(), data.GetExcelSheet<GCScripShopCategory>(), data.GetSubrowExcelSheet<GCScripShopItem>(), data.GetExcelSheet<Item>(), data.GetExcelSheet<TripleTriadCardResident>()); }
            catch (Exception exception) { log.Warning(exception, "DuckbillLedger: shop prices unavailable; exchanges at shops stay changes of quantity"); return ImmutableDictionary<AssetKey, ImmutableArray<ShopOffer>>.Empty; }
        });
        opened ??= Task.Run(() =>
        {
            try { return ShopSheets.Openable(data.GetExcelSheet<Item>(), data.GetExcelSheet<RawRow>(null, ShopSheets.Appraisers)); }
            catch (Exception exception) { log.Warning(exception, "DuckbillLedger: items that are opened are unavailable; they stay changes of quantity"); return ImmutableDictionary<uint, ImmutableArray<Openable>>.Empty; }
        });
        usable ??= Task.Run(() =>
        {
            try { return data.GetExcelSheet<Item>().Where(row => row.RowId > 19 && row.ItemAction.RowId != 0).Select(row => row.RowId).ToImmutableHashSet(); }
            catch (Exception exception) { log.Warning(exception, "DuckbillLedger: usable items unavailable; items that teach something stay changes of quantity"); return []; }
        });
    }

    public IReadOnlyDictionary<AssetKey, ImmutableArray<ShopOffer>> Offers => offers is { IsCompletedSuccessfully: true } loaded ? loaded.Result : ImmutableDictionary<AssetKey, ImmutableArray<ShopOffer>>.Empty;
    public ImmutableDictionary<uint, ImmutableArray<Openable>> Opened => opened is { IsCompletedSuccessfully: true } loaded ? loaded.Result : ImmutableDictionary<uint, ImmutableArray<Openable>>.Empty;
    public bool Usable(uint item) => usable is { IsCompletedSuccessfully: true } loaded && loaded.Result.Contains(item);
    public UseWay? Use(uint item) => Usable(item) && Row(item) is { } row ? ShopSheets.Use(row) : null;
    public Item? Row(uint item) => data.GetExcelSheet<Item>().TryGetRow(item, out var row) ? row : null;
}
