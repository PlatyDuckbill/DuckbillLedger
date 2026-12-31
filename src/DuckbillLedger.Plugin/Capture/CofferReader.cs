using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Kind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework-only copy of the coffers that the client has loaded: their state and the items the game lists in them. No request, action, write or hook, and no pointer escapes.</summary>
internal static unsafe class CofferReader
{
    private const int Maximum = 32;

    public static ImmutableArray<CofferView> Read(IObjectTable objects)
    {
        var result = ImmutableArray.CreateBuilder<CofferView>();
        foreach (var value in objects)
        {
            if (value is null || value.ObjectKind != Kind.Treasure || value.Address == 0) continue;
            var coffer = (Treasure*)value.Address;
            if (coffer->ObjectKind != ObjectKind.Treasure) continue;
            var items = ImmutableArray.CreateBuilder<AssetKey>();
            foreach (var raw in coffer->LootableItemIds)
            {
                if (raw == 0) continue;
                var (id, kind) = ItemUtil.GetBaseId(raw);
                if (id != 0 && kind is ItemKind.Normal or ItemKind.Hq or ItemKind.Collectible) items.Add(new(AssetNamespace.Item, id, kind == ItemKind.Hq, kind == ItemKind.Collectible));
            }
            result.Add(new(value.GameObjectId, (int)coffer->State, coffer->State != Treasure.TreasureState.Unopened || (coffer->Flags & Treasure.TreasureFlags.Opened) != 0, items.ToImmutable(), coffer->CofferKind == Treasure.TreasureKind.TreasureHunt));
            if (result.Count == Maximum) break;
        }
        return result.ToImmutable();
    }
}
