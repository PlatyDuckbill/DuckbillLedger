using System.Collections.Immutable;
using DuckbillLedger.Core.Capture;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using FFXIVClientStructs.FFXIV.Client.Game.WKS;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework-only copy of the currencies that are not in the currency container, by public named functions and fields. No request, action, write or hook, and no pointer escapes.
/// Up to three places tell the same amount: the currency store, the count of an item, and the display of the content. KeptSources decides what they mean together.</summary>
internal static unsafe class WalletReader
{
    private const byte HudReady = 3;

    public static KeptReading Read(ImmutableHashSet<uint> valid)
    {
        var sources = new KeptSources(valid);
        if (CurrencyManager.Addresses.Instance.Value != 0 && CurrencyManager.Addresses.HasItem.Value != 0 && CurrencyManager.Addresses.GetItemCount.Value != 0 && CurrencyManager.Instance() is var currencies && currencies is not null)
            foreach (var id in valid) if (currencies->HasItem(id)) sources.Store(id, currencies->GetItemCount(id));
        if (InventoryManager.Addresses.GetInventoryItemCount.Value != 0 && InventoryManager.Instance() is var inventory && inventory is not null)
            foreach (var id in valid) sources.Count(id, inventory->GetInventoryItemCount(id, false, false, false, 0));
        // A display that cannot be read says nothing. The other places still tell their amounts.
        try { Crescent(sources); } catch (Exception exception) when (exception is InvalidOperationException or NullReferenceException) { }
        try { Cosmos(sources); } catch (Exception exception) when (exception is InvalidOperationException or NullReferenceException) { }
        return sources.Take();
    }

    // Only inside Occult Crescent, and only after the game says that the numbers are there.
    private static void Crescent(KeptSources sources)
    {
        if (PublicContentOccultCrescent.GetInstance() is var crescent && crescent is not null && crescent->StateLoaded && PublicContentOccultCrescent.GetMKDData() is var names && names is not null)
        {
            var ids = names->CurrencyItemIds;
            if (ids.Length >= 2 && ids[0] != ids[1] && KeptCurrencyContracts.Crescent.Contains(ids[0]) && KeptCurrencyContracts.Crescent.Contains(ids[1])) { sources.Shown(ids[0], crescent->State.Silver); sources.Shown(ids[1], crescent->State.Gold); }
        }
    }

    // The credits that cosmic exploration shows on its own display.
    private static void Cosmos(KeptSources sources)
    {
        if (WKSManager.Instance() is var cosmos && cosmos is not null && cosmos->IsLoaded && AgentWKSHud.Instance() is var hud && hud is not null && hud->Info is var info && info is not null && info->State == HudReady)
        {
            if (info->CosmoCredits <= info->CosmoCreditsMax) sources.Shown(KeptCurrencyContracts.Cosmocredit, info->CosmoCredits);
            if (info->ZoneCredits <= info->ZoneCreditsMax && info->ZoneCreditsItemId > 0 && KeptCurrencyContracts.Cosmic.Contains((uint)info->ZoneCreditsItemId)) sources.Shown((uint)info->ZoneCreditsItemId, info->ZoneCredits);
        }
    }
}
