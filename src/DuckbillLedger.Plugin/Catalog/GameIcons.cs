using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core;
using DuckbillLedger.Plugin.UI;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Catalog;

/// <summary>The pictures that the game itself has for its items, and the symbol font of the host. Drawing thread only.
/// The host loads the pictures and lets them go when nobody asks for them, so nothing here has to be disposed.</summary>
internal sealed class GameIcons(IDataManager data, ITextureProvider textures) : ILedgerIcons
{
    private readonly Dictionary<(AssetNamespace Namespace, uint Id, bool Hq), ISharedImmediateTexture?> found = [];

    public ImFontPtr Symbols => UiBuilder.IconFont;

    public bool TryItem(AssetKey asset, out ImTextureID picture)
    {
        picture = default; var key = (asset.Namespace, asset.Id, asset.IsHq);
        if (!found.TryGetValue(key, out var texture)) found[key] = texture = Find(asset);
        if (texture?.GetWrapOrDefault() is not { } wrap) return false;
        picture = wrap.Handle; return true;
    }

    private ISharedImmediateTexture? Find(AssetKey asset)
    {
        // A missing picture never stops the page. The name is still there.
        try
        {
            uint icon = asset.Namespace switch
            {
                AssetNamespace.Item when data.GetExcelSheet<Item>().TryGetRow(asset.Id, out var item) => item.Icon,
                AssetNamespace.EventItem when data.GetExcelSheet<EventItem>().TryGetRow(asset.Id, out var item) => item.Icon,
                _ => 0
            };
            return icon != 0 && textures.TryGetFromGameIcon(new GameIconLookup(icon, asset.IsHq), out var texture) ? texture : null;
        }
        catch (Exception) { return null; }
    }
}
