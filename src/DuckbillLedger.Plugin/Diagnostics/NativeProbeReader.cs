using DuckbillLedger.Core.Diagnostics;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace DuckbillLedger.Plugin.Diagnostics;

internal readonly record struct ContainerProbe(ProbeReadiness State, int Slots);
internal readonly record struct RetainerProbe(bool Available, bool Ready, ulong SelectedCandidate, uint? CandidateGil);

/// <summary>Read-only, Framework-only observations. No pointer escapes and no ownership/freshness claims.</summary>
internal sealed unsafe class NativeProbeReader
{
    public RetainerProbe Retainer()
    {
        if (RetainerManager.Addresses.Instance.Value == 0) return default;
        var manager = RetainerManager.Instance();
        if (manager is null || manager->MaxRetainerEntitlement > 10) return default;
        if (!manager->IsReady) return new(true, false, 0, null);
        var candidate = manager->LastSelectedRetainerId;
        uint? gil = null;
        var matches = 0;
        foreach (ref readonly var retainer in manager->Retainers)
        {
            if (candidate == 0 || retainer.RetainerId != candidate) continue;
            matches++;
            gil = retainer.Gil;
        }
        // A selected ID not present exactly once in the manager is not usable even as a named candidate.
        return new(true, true, matches == 1 ? candidate : 0, matches == 1 ? gil : null);
    }

    public ContainerProbe Container(int type)
    {
        if (InventoryManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.GetInventoryContainer.Value == 0)
            return default;
        var manager = InventoryManager.Instance();
        if (manager is null) return default;
        var container = manager->GetInventoryContainer((InventoryType)type);
        if (container is null || (int)container->Type != type || container->Size is < 0 or > 1000) return default;
        if (!container->IsLoaded) return new(ProbeReadiness.Unloaded, container->Size);
        if (container->Size > 0 && container->Items is null) return default;
        return new(ProbeReadiness.Loaded, container->Size);
    }

    public ProbeWallet Wallet(uint itemId)
    {
        // KR report2 shows gil (Item 1) in Currency while CurrencyManager.HasItem(1) is false.
        // Use the named gil reader instead; absence from the wallet buckets is not a zero balance.
        if (itemId == 1)
        {
            if (InventoryManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.GetGil.Value == 0)
                return new(ProbeWalletState.Unavailable, 0, ProbeWalletSource.InventoryManagerGil);
            var inventory = InventoryManager.Instance();
            return inventory is null ? new(ProbeWalletState.Unavailable, 0, ProbeWalletSource.InventoryManagerGil)
                : new(ProbeWalletState.Present, inventory->GetGil(), ProbeWalletSource.InventoryManagerGil);
        }
        if (itemId == 0 || CurrencyManager.Addresses.Instance.Value == 0 ||
            CurrencyManager.Addresses.HasItem.Value == 0 || CurrencyManager.Addresses.GetItemCount.Value == 0)
            return default;
        var manager = CurrencyManager.Instance();
        if (manager is null) return default;
        return manager->HasItem(itemId) ? new(ProbeWalletState.Present, manager->GetItemCount(itemId), ProbeWalletSource.CurrencyManager)
            : new(ProbeWalletState.NotPresent, 0, ProbeWalletSource.CurrencyManager);
    }
}
