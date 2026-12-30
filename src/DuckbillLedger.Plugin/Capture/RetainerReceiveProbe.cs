using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Diagnostics;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Diagnostics;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Network;
using FFXIVClientStructs.FFXIV.Client.Network;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Opt-in observation of four named incoming handlers only. Original receives unchanged
/// arguments exactly once in finally. Payload fields are copied before original; no pointer is queued.</summary>
internal sealed unsafe class RetainerReceiveProbe(IGameInteropProvider interop, IGameGui gui, IPluginLog log) : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ItemHandler(uint target, InventoryItemPacket* packet);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CurrencyHandler(uint target, InventoryItemCurrencyPacket* packet);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SymbolicHandler(uint target, InventoryItemSymbolicPacket* packet);
    private readonly RetainerReceivePipeline pipeline = new([
        (int)InventoryType.RetainerPage1, (int)InventoryType.RetainerPage2, (int)InventoryType.RetainerPage3,
        (int)InventoryType.RetainerPage4, (int)InventoryType.RetainerPage5, (int)InventoryType.RetainerPage6,
        (int)InventoryType.RetainerPage7, (int)InventoryType.RetainerEquippedItems,
        (int)InventoryType.RetainerGil, (int)InventoryType.RetainerCrystals, (int)InventoryType.RetainerMarket]);
    private Hook<ItemHandler>? item, update;
    private Hook<CurrencyHandler>? currency;
    private Hook<SymbolicHandler>? symbolic;
    private int requested, inFlight, enabled;
    private bool disposed;
    private Guid session;
    private string? error;
    private string environment = "GameBuild=not-captured; ClientLanguage=not-observed";
    public RetainerReceiveStatus Status => new(Volatile.Read(ref requested) != 0, enabled != 0, enabled,
        Volatile.Read(ref inFlight), error, environment, pipeline.Snapshot);
    public void Request(bool value)
    {
        if (value && (disposed || enabled < 0)) return;
        Volatile.Write(ref requested, value ? 1 : 0);
        // Close managed admission immediately; hook mutation waits for Framework Update.
        if (!value) pipeline.Stop();
    }
    public void Update(LedgerSession current, string language)
    {
        if (disposed) return;
        if (Volatile.Read(ref requested) == 0) { if (enabled > 0) Stop(); pipeline.RefreshCounters(); return; }
        try
        {
            if (pipeline.Faulted) throw new InvalidOperationException("Managed receive worker failed.");
            if (enabled != 0 && session != current.Id) { Stop(); return; }
            if (enabled == 0)
            {
                var addresses = new nint[] { PacketDispatcher.Addresses.HandleInventoryItemPacket.Value,
                    PacketDispatcher.Addresses.HandleInventoryItemUpdatePacket.Value,
                    PacketDispatcher.Addresses.HandleInventoryItemCurrencyPacket.Value,
                    PacketDispatcher.Addresses.HandleInventoryItemSymbolicPacket.Value };
                if (addresses.Any(a => a == 0) || addresses.Distinct().Count() != 4)
                    throw new InvalidOperationException("Missing or duplicate named receive addresses.");
                item ??= interop.HookFromAddress<ItemHandler>(addresses[0], ItemDetour);
                update ??= interop.HookFromAddress<ItemHandler>(addresses[1], UpdateDetour);
                currency ??= interop.HookFromAddress<CurrencyHandler>(addresses[2], CurrencyDetour);
                symbolic ??= interop.HookFromAddress<SymbolicHandler>(addresses[3], SymbolicDetour);
                if (new[] { item.Address, update.Address, currency.Address, symbolic.Address }.Distinct().Count() != 4)
                    throw new InvalidOperationException("Receive addresses resolve to the same target.");
                session = current.Id; pipeline.Begin(); PublishContext();
                environment = $"ClientLanguage={language}; GameBuild=not-captured; StopwatchFrequency={Stopwatch.Frequency}; " +
                    $"Dalamud={typeof(IGameInteropProvider).Assembly.GetName().Version}/{typeof(IGameInteropProvider).Module.ModuleVersionId}; " +
                    $"ClientStructs={typeof(PacketDispatcher).Assembly.GetName().Version}/{typeof(PacketDispatcher).Module.ModuleVersionId}";
                item.Enable(); update.Enable(); currency.Enable(); symbolic.Enable(); enabled = 4; error = null;
            }
            else PublishContext();
            pipeline.RefreshCounters();
        }
        catch (Exception exception)
        {
            error = exception.GetType().Name;
            log.Error(exception, "DuckbillLedger: retainer receive diagnostic stopped; ledger recording continues");
            Stop();
        }
    }
    private void PublishContext()
    {
        ulong candidate = 0; Span<(ulong Id, long Gil)> listed = stackalloc (ulong, long)[10]; var count = 0;
        if (RetainerManager.Addresses.Instance.Value != 0)
        {
            var manager = RetainerManager.Instance();
            if (manager is not null && manager->IsReady && manager->MaxRetainerEntitlement <= 10)
            {
                var id = manager->LastSelectedRetainerId; var matches = 0;
                foreach (ref readonly var r in manager->Retainers)
                {
                    if (r.RetainerId == 0) continue;
                    if (r.RetainerId == id) matches++;
                    if (count < listed.Length) listed[count++] = (r.RetainerId, r.Gil);
                }
                if (matches == 1) candidate = id;
            }
        }
        var normal = gui.GetAddonByName("InventoryRetainer");
        var large = gui.GetAddonByName("InventoryRetainerLarge");
        pipeline.SetContext(candidate, !normal.IsNull && normal.IsVisible || !large.IsNull && large.IsVisible,
            System.Environment.CurrentManagedThreadId);
        pipeline.SetListedGil(listed[..count]);
    }
    public void Stop()
    {
        Volatile.Write(ref requested, 0); pipeline.Stop();
        if (enabled < 0) return; // No per-frame retry/log loop after a backend teardown failure.
        var failed = false;
        Disable(item); Disable(update); Disable(currency); Disable(symbolic);
        enabled = failed ? -1 : 0;
        void Disable<T>(Hook<T>? hook) where T : Delegate
        {
            if (hook is null || hook.IsDisposed) return;
            try { hook.Disable(); }
            catch (Exception ex) { failed = true; error = "HookStopFailed"; log.Error(ex, "DuckbillLedger: receive hook disable failed"); }
        }
        // Keep disabled hooks/delegates alive for reuse and already-entered callbacks until unload.
    }
    private void Capture(RetainerReceivePipeline.Context c, RetainerReceiveKind kind, uint context, int container,
        int slot, bool empty, bool unknown, bool target = false, int gilOwners = RetainerReceiveStep.NotCompared)
    {
        if (pipeline.IsRetainer(container)) pipeline.Admit(c, new(kind, context, container, slot, empty, unknown, target,
            System.Environment.CurrentManagedThreadId == c.FrameworkThread, Stopwatch.GetTimestamp(), gilOwners));
    }
    private void ItemDetour(uint target, InventoryItemPacket* packet)
    {
        Interlocked.Increment(ref inFlight);
        var c = pipeline.Current;
        try { try { if (c is not null && packet is not null) Capture(c, RetainerReceiveKind.Item, packet->ContextId, packet->InventoryType, packet->Slot, packet->ItemId == 0 && packet->Quantity == 0, false); }
            catch { pipeline.Fault(c); } }
        finally { try { item!.OriginalDisposeSafe(target, packet); } finally { Interlocked.Decrement(ref inFlight); } }
    }
    private void UpdateDetour(uint target, InventoryItemPacket* packet)
    {
        Interlocked.Increment(ref inFlight);
        var c = pipeline.Current;
        try { try { if (c is not null && packet is not null) Capture(c, RetainerReceiveKind.Update, packet->ContextId, packet->InventoryType, packet->Slot, packet->ItemId == 0 && packet->Quantity == 0, false); }
            catch { pipeline.Fault(c); } }
        finally { try { update!.OriginalDisposeSafe(target, packet); } finally { Interlocked.Decrement(ref inFlight); } }
    }
    private void CurrencyDetour(uint target, InventoryItemCurrencyPacket* packet)
    {
        Interlocked.Increment(ref inFlight);
        var c = pipeline.Current;
        try { try { if (c is not null && packet is not null) Capture(c, RetainerReceiveKind.Currency, packet->ContextId, packet->InventoryType, packet->Slot, packet->ItemId == 0 && packet->Quantity == 0, false,
                gilOwners: packet->InventoryType == (int)InventoryType.RetainerGil ? pipeline.GilOwners(packet->Quantity) : RetainerReceiveStep.NotCompared); }
            catch { pipeline.Fault(c); } }
        finally { try { currency!.OriginalDisposeSafe(target, packet); } finally { Interlocked.Decrement(ref inFlight); } }
    }
    private void SymbolicDetour(uint target, InventoryItemSymbolicPacket* packet)
    {
        Interlocked.Increment(ref inFlight);
        var c = pipeline.Current;
        try { try { if (c is not null && packet is not null)
            {
                var source = pipeline.IsRetainer(packet->InventoryType);
                Capture(c, RetainerReceiveKind.Symbolic, packet->ContextId, source ? packet->InventoryType : packet->TargetInventoryType,
                    source ? packet->Slot : packet->TargetSlot, false, true, !source);
            } } catch { pipeline.Fault(c); } }
        finally { try { symbolic!.OriginalDisposeSafe(target, packet); } finally { Interlocked.Decrement(ref inFlight); } }
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true; Stop();
        DisposeHook(item); DisposeHook(update); DisposeHook(currency); DisposeHook(symbolic);
        _ = pipeline.DisposeAsync().AsTask().ContinueWith(static t => { _ = t.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        void DisposeHook<T>(Hook<T>? hook) where T : Delegate
        { try { hook?.Dispose(); } catch (Exception ex) { log.Error(ex, "DuckbillLedger: receive hook disposal failed"); } }
    }
}
