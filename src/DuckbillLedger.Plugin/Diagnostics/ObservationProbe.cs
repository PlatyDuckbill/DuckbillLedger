using System.Diagnostics;
using Dalamud.Game.Chat;
using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Diagnostics;
using DuckbillLedger.Core.Inventory;

namespace DuckbillLedger.Plugin.Diagnostics;

/// <summary>M0 instruments observations only. Does not classify transactions, persist or claim ownership.</summary>
internal sealed class ObservationProbe : IDisposable
{
    private static readonly int[] Containers =
    [
        (int)GameInventoryType.Inventory1, (int)GameInventoryType.Inventory2,
        (int)GameInventoryType.Inventory3, (int)GameInventoryType.Inventory4,
        (int)GameInventoryType.Currency, (int)GameInventoryType.Crystals,
        (int)GameInventoryType.EquippedItems,
        (int)GameInventoryType.RetainerPage1, (int)GameInventoryType.RetainerPage2,
        (int)GameInventoryType.RetainerPage3, (int)GameInventoryType.RetainerPage4,
        (int)GameInventoryType.RetainerPage5, (int)GameInventoryType.RetainerPage6,
        (int)GameInventoryType.RetainerPage7, (int)GameInventoryType.RetainerEquippedItems,
        (int)GameInventoryType.RetainerGil, (int)GameInventoryType.RetainerCrystals,
        (int)GameInventoryType.RetainerMarket,
    ];
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IFramework framework;
    private readonly IPlayerState player;
    private readonly IPluginLog log;
    private readonly NativeProbeReader native = new();
    private readonly object gate = new();
    private readonly BoundedBuffer<ProbeRecord> records = new(512);
    private readonly Dictionary<ulong, int> retainerAliases = new(10);
    private readonly ContainerProbe[] lastContainers = new ContainerProbe[Containers.Length];
    private readonly bool[] containerInitialized = new bool[Containers.Length];
    private readonly ProbeMeasurements baseline = new();
    private readonly ProbeMeasurements observation = new();
    private readonly ProbeWorstCosts worstCosts = new();
    private readonly OwnedInventoryState inventoryState = new();
    private long guardSequence, guardLastLost;
    private long costOrdinal;
    private ProbeServices? services;
    private bool initialized;
    private int requestedMode;
    private ProbeMode mode;
    private ProbeFault fault;
    private bool serviceResolved, baselineClean = true, subscribed, characterLoaded, retainerInitialized;
    private volatile bool disposed;
    private ulong characterId;
    private string characterName = string.Empty;
    private ushort homeWorld;
    private RetainerProbe lastRetainer;
    private int candidateAlias, epoch;
    private long sequence, lastContextAt;
    private long batches, changes, metadataOnly, ignored, invalid, lost, wrongThread, budgetExceeded, truncatedParameters;

    public ObservationProbe(IDalamudPluginInterface pluginInterface, IFramework framework, IPlayerState player, IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.framework = framework;
        this.player = player;
        this.log = log;
    }

    public void Initialize()
    {
        if (disposed || initialized) return;
        // Idle handler only checks flags; inventory/chat services are not resolved at plugin load.
        framework.Update += Tick;
        initialized = true;
    }

    public void Request(ProbeMode desired)
    {
        if (!disposed && Enum.IsDefined(desired)) Volatile.Write(ref requestedMode, (int)desired);
    }

    public void MarkExternalInventoryUse()
    {
        // Body recording activates the same scoped scanner and adds its own Framework work.
        // A diagnostic baseline taken alongside/after it cannot represent a clean unloaded service.
        lock (gate) { serviceResolved = true; baselineClean = false; }
    }

    public ProbeSnapshot Snapshot()
    {
        lock (gate)
            return new(mode, fault, serviceResolved, baselineClean, characterLoaded, epoch,
                batches, changes, metadataOnly, ignored, invalid, Interlocked.Read(ref lost),
                Interlocked.Read(ref wrongThread), budgetExceeded, truncatedParameters, records.Overwritten,
                baseline.Copy(), observation.Copy(), records.Copy(), worstCosts.Copy(), inventoryState.Summary());
    }

    private void Tick(IFramework _)
    {
        if (disposed || mode == ProbeMode.Stopped && Volatile.Read(ref requestedMode) == 0) return;
        if (!framework.IsInFrameworkUpdateThread) { Interlocked.Increment(ref wrongThread); return; }
        if (!Monitor.TryEnter(gate)) { Interlocked.Increment(ref lost); return; }
        var started = Stopwatch.GetTimestamp();
        var phase = ProbeCostPhase.Steady;
        try
        {
            if (disposed) return;
            if (mode != ProbeMode.Stopped) (mode == ProbeMode.Baseline ? baseline : observation).FlushFrame();
            if (mode != ProbeMode.Observe && Volatile.Read(ref requestedMode) == (int)ProbeMode.Observe)
                phase = ProbeCostPhase.Start;
            ApplyMode((ProbeMode)Volatile.Read(ref requestedMode));
            if (mode == ProbeMode.Stopped) return;
            var measurements = mode == ProbeMode.Baseline ? baseline : observation;
            var interval = framework.UpdateDelta.TotalMilliseconds;
            if (double.IsFinite(interval) && interval > 0) measurements.Frames.Add(interval);
            if (mode == ProbeMode.Observe && EnsureCharacter() &&
                Stopwatch.GetElapsedTime(lastContextAt, started).TotalMilliseconds >= 200)
            {
                lastContextAt = started;
                if (phase != ProbeCostPhase.Start) phase = ProbeCostPhase.ContextPoll;
                ReadContext();
            }
        }
        catch (Exception exception) { Fail(ProbeFault.CaptureFailed, exception); }
        finally
        {
            if (mode != ProbeMode.Stopped)
            {
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var measurements = mode == ProbeMode.Baseline ? baseline : observation;
                measurements.Tick.Add(elapsed);
                measurements.PendingOwnMilliseconds += elapsed;
                if (mode == ProbeMode.Observe)
                    worstCosts.Consider(new(++costOrdinal, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(),
                        epoch, ProbeCostKind.Tick, elapsed, null, Phase: phase));
            }
            Monitor.Exit(gate);
        }
    }

    private void ApplyMode(ProbeMode desired)
    {
        if (mode == desired) return;
        Detach();
        mode = ProbeMode.Stopped;
        if (desired == ProbeMode.Stopped) return;
        fault = ProbeFault.None;
        if (desired == ProbeMode.Baseline)
        {
            baseline.Clear();
            baselineClean = !serviceResolved;
            mode = desired;
            return;
        }

        ResetObservations();
        observation.Clear();
        // Resolution itself subscribes the plugin-scoped inventory service. It stays resident until unload.
        serviceResolved = true;
        try { services ??= pluginInterface.Create<ProbeServices>() ?? throw new InvalidOperationException("Probe service resolution returned null."); }
        catch (Exception exception) { Fail(ProbeFault.ServiceResolution, exception); return; }
        subscribed = true;
        services.Inventory.InventoryChangedRaw += InventoryChanged;
        services.Chat.LogMessage += LogMessage;
        mode = ProbeMode.Observe;
    }

    private bool EnsureCharacter()
    {
        var loaded = player.IsLoaded;
        var id = loaded ? player.ContentId : 0;
        if (characterId != 0 && (!loaded || id != characterId))
        {
            // Do not carry old character samples or aliases across logout/character changes.
            ResetObservations();
            fault = ProbeFault.CharacterChanged;
            Volatile.Write(ref requestedMode, 0);
            return false;
        }
        characterLoaded = loaded && id != 0;
        if (!characterLoaded) return false;
        if (characterId == 0)
        {
            characterId = id;
            inventoryState.BeginSession(Guid.NewGuid(), new CharacterKey(GameRegion.Korea, id));
            characterName = player.CharacterName;
            homeWorld = checked((ushort)player.HomeWorld.RowId);
            epoch++;
            Add(new(0, default, epoch, ProbeRecordKind.Session));
        }
        return true;
    }

    private void ReadContext()
    {
        UpdateRetainer();
        for (var i = 0; i < Containers.Length; i++)
        {
            var value = native.Container(Containers[i]);
            if (containerInitialized[i] && lastContainers[i] == value) continue;
            containerInitialized[i] = true;
            lastContainers[i] = value;
            Add(new(0, default, epoch, ProbeRecordKind.ContainerState, Container: Containers[i],
                Readiness: value.State, ContainerSlots: value.Slots, CandidateAlias: IsRetainer(Containers[i]) ? candidateAlias : 0));
        }
    }

    private void UpdateRetainer()
    {
        var value = native.Retainer();
        if (retainerInitialized && value == lastRetainer) return;
        retainerInitialized = true;
        if (value.SelectedCandidate != lastRetainer.SelectedCandidate || value.Ready != lastRetainer.Ready || value.Available != lastRetainer.Available)
            epoch++;
        lastRetainer = value;
        // Candidate selection only: no Ready/Loaded/timeout path may promote a fresh baseline.
        inventoryState.SelectRetainer(value.Available && value.Ready ? value.SelectedCandidate : 0);
        candidateAlias = 0;
        if (value.SelectedCandidate != 0)
        {
            if (!retainerAliases.TryGetValue(value.SelectedCandidate, out candidateAlias) && retainerAliases.Count < 10)
            {
                candidateAlias = retainerAliases.Count + 1;
                retainerAliases.Add(value.SelectedCandidate, candidateAlias);
            }
        }
        Add(new(0, default, epoch, ProbeRecordKind.RetainerCandidate, CandidateAlias: candidateAlias,
            RetainerReady: value.Ready, CandidateGil: value.CandidateGil, RetainerAvailable: value.Available));
    }

    private void InventoryChanged(IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (!EnterCapture(out var started, out var allocated)) return;
        var input = 0;
        var visited = 0;
        var captured = 0;
        var retainerAdded = 0;
        long batch = 0;
        try
        {
            if (!EnsureCharacter()) return;
            if (guardLastLost != Interlocked.Read(ref lost)) inventoryState.InvalidateContinuity();
            guardLastLost = Interlocked.Read(ref lost);
            batch = ++batches;
            input = events.Count;
            changes += input;
            UpdateRetainer();
            foreach (var change in events)
            {
                if (visited >= 512 || visited > 0 && (visited & 15) == 0 && Stopwatch.GetElapsedTime(started).TotalMilliseconds > 1)
                {
                    lost += events.Count - visited;
                    budgetExceeded++;
                    inventoryState.InvalidateContinuity();
                    break;
                }
                visited++;
                GameInventoryType inventory;
                uint slot;
                ProbeItem before = default, after = default;
                ProbeInventoryKind kind;
                switch (change)
                {
                    case InventoryItemAddedArgs added:
                        inventory = added.Inventory; slot = added.Slot; kind = ProbeInventoryKind.Added;
                        if (!Included((int)inventory)) { ignored++; continue; }
                        if (!TryCopy(added.Item, out after)) { InvalidInventory(); continue; }
                        break;
                    case InventoryItemRemovedArgs removed:
                        inventory = removed.Inventory; slot = removed.Slot; kind = ProbeInventoryKind.Removed;
                        if (!Included((int)inventory)) { ignored++; continue; }
                        if (!TryCopy(removed.Item, out before)) { InvalidInventory(); continue; }
                        break;
                    case InventoryItemChangedArgs changed:
                        inventory = changed.Inventory; slot = changed.Slot; kind = ProbeInventoryKind.Changed;
                        if (!Included((int)inventory)) { ignored++; continue; }
                        if (!TryCopy(changed.OldItemState, out before) || !TryCopy(changed.Item, out after)) { InvalidInventory(); continue; }
                        break;
                    default: ignored++; continue;
                }
                if (slot >= 1000) { InvalidInventory(); continue; }
                if (before == after) { metadataOnly++; continue; }
                var retainerArea = IsRetainer((int)inventory);
                if (retainerArea && kind == ProbeInventoryKind.Added) retainerAdded++;
                var container = native.Container((int)inventory);
                var wallet = inventory == GameInventoryType.Currency ? native.Wallet(after.ItemId != 0 ? after.ItemId : before.ItemId) : default;
                InventoryAdmission? admission = null;
                if (retainerArea)
                    admission = inventoryState.Observe(inventoryState.RetainerContext, (int)inventory, (int)slot,
                        ++guardSequence, GuardValue(before), GuardValue(after)).Admission;
                Add(new(0, default, epoch, ProbeRecordKind.Inventory, (int)inventory, (int)slot, container.State,
                    retainerArea ? candidateAlias : 0, before, after, wallet,
                    ContainerSlots: container.Slots, InventoryKind: kind,
                    RetainerReady: lastRetainer.Ready, RetainerAvailable: lastRetainer.Available,
                    Area: retainerArea ? ProbeArea.RetainerContainers : ProbeArea.CharacterContainers, Batch: batch, Guard: admission));
                captured++;
            }
        }
        catch (Exception exception) { Fail(ProbeFault.CaptureFailed, exception); }
        finally { ExitCapture(started, allocated, ProbeCostKind.Inventory, batch, input, visited, captured, retainerAdded); }
    }

    private static bool TryCopy(in GameInventoryItem value, out ProbeItem result)
    {
        result = default;
        if (value.IsEmpty) return true;
        var id = value.BaseItemId;
        var quantity = value.Quantity;
        if (id == 0 || quantity < 0) return false;
        var collectable = value.IsCollectable;
        result = new(id, quantity, value.IsHq, collectable, collectable ? value.SpiritbondOrCollectability : 0);
        return true;
    }

    private static InventoryValue GuardValue(ProbeItem item) => item.ItemId == 0 ? default :
        new(new AssetKey(AssetNamespace.Item, item.ItemId, item.Hq, item.Collectable,
            item.Collectable ? item.Collectability : null), item.Quantity);

    private void InvalidInventory()
    {
        invalid++;
        inventoryState.InvalidateContinuity();
    }

    private void LogMessage(ILogMessage message)
    {
        if (!EnterCapture(out var started, out var allocated)) return;
        uint candidateLog = 0;
        try
        {
            // Offline KR sheet candidates only; no rule is classified as a confirmed transaction.
            if (message.LogMessageId is not (28 or 734 or 735 or 745 or 748 or 1688) || !EnsureCharacter()) return;
            candidateLog = message.LogMessageId;
            var count = message.ParameterCount;
            if (count is < 0 or > 128) { invalid++; return; }
            Span<int> values = stackalloc int[6];
            values.Clear();
            byte mask = 0;
            for (var i = 0; i < Math.Min(6, count); i++)
                if (message.TryGetIntParameter(i, out var number)) { values[i] = number; mask |= (byte)(1 << i); }
            if (count > 6) truncatedParameters++;
            var source = Actor(message.SourceEntity);
            var target = Actor(message.TargetEntity);
            // Do not retain other players' acquisition/transaction details.
            if (source == ProbeActor.OtherPlayer && target != ProbeActor.Local) { ignored++; return; }
            Add(new(0, default, epoch, ProbeRecordKind.Log, LogId: message.LogMessageId, ParameterCount: count,
                Parameters: new(mask, values[0], values[1], values[2], values[3], values[4], values[5]),
                SourceActor: source, TargetActor: target));
        }
        catch (Exception exception) { Fail(ProbeFault.CaptureFailed, exception); }
        finally { ExitCapture(started, allocated, ProbeCostKind.Log, logId: candidateLog); }
    }

    private ProbeActor Actor(ILogMessageEntity? entity)
    {
        if (entity is null) return ProbeActor.Unknown;
        if (!entity.IsPlayer) return entity.ObjStrId != 0 ? ProbeActor.NonPlayer : ProbeActor.Unknown;
        var name = entity.Name.ExtractText();
        if (string.IsNullOrEmpty(name) || homeWorld == 0 || entity.HomeWorldId == 0) return ProbeActor.Unknown;
        return entity.HomeWorldId == homeWorld && string.Equals(name, characterName, StringComparison.Ordinal)
            ? ProbeActor.Local : ProbeActor.OtherPlayer;
    }

    private bool EnterCapture(out long started, out long allocated)
    {
        started = allocated = 0;
        if (disposed || mode != ProbeMode.Observe || Volatile.Read(ref requestedMode) != (int)ProbeMode.Observe) return false;
        if (!framework.IsInFrameworkUpdateThread) { Interlocked.Increment(ref wrongThread); return false; }
        started = Stopwatch.GetTimestamp();
        allocated = GC.GetAllocatedBytesForCurrentThread();
        if (Monitor.TryEnter(gate))
        {
            if (!disposed && mode == ProbeMode.Observe && Volatile.Read(ref requestedMode) == (int)ProbeMode.Observe) return true;
            Monitor.Exit(gate);
            return false;
        }
        Interlocked.Increment(ref lost);
        return false;
    }

    private void ExitCapture(long started, long allocated, ProbeCostKind kind, long batch = 0,
        int input = 0, int visited = 0, int captured = 0, int retainerAdded = 0, uint logId = 0)
    {
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        observation.Callbacks.Add(elapsed);
        observation.PendingOwnMilliseconds += elapsed;
        observation.CallbackCount++;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        observation.CallbackAllocatedBytes += bytes;
        worstCosts.Consider(new(++costOrdinal, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(),
            epoch, kind, elapsed, bytes, batch, input, visited, captured, retainerAdded, logId));
        Monitor.Exit(gate);
    }

    private void Add(ProbeRecord record) => records.Add(record with
    {
        Sequence = ++sequence, ObservedAt = DateTimeOffset.UtcNow, MonotonicTicks = Stopwatch.GetTimestamp(),
    });
    private static bool IsRetainer(int type) => type is >= (int)GameInventoryType.RetainerPage1 and <= (int)GameInventoryType.RetainerPage7
        or (int)GameInventoryType.RetainerEquippedItems or (int)GameInventoryType.RetainerGil
        or (int)GameInventoryType.RetainerCrystals or (int)GameInventoryType.RetainerMarket;
    private static bool Included(int type) => Array.IndexOf(Containers, type) >= 0;

    private void ResetObservations()
    {
        records.Clear();
        worstCosts.Clear();
        inventoryState.Clear();
        guardSequence = guardLastLost = 0;
        costOrdinal = 0;
        retainerAliases.Clear();
        Array.Clear(lastContainers);
        Array.Clear(containerInitialized);
        retainerInitialized = false;
        lastRetainer = default;
        characterId = 0;
        characterName = string.Empty;
        homeWorld = 0;
        characterLoaded = false;
        candidateAlias = 0;
        lastContextAt = 0;
        batches = changes = metadataOnly = ignored = invalid = lost = wrongThread = budgetExceeded = truncatedParameters = 0;
    }

    private void Fail(ProbeFault reason, Exception exception)
    {
        fault = reason;
        Volatile.Write(ref requestedMode, 0);
        Detach();
        mode = ProbeMode.Stopped;
        log.Error(exception, "DuckbillLedger M0 stopped: {Reason}", reason);
    }

    private void Detach()
    {
        if (!subscribed || services is null) return;
        services.Inventory.InventoryChangedRaw -= InventoryChanged;
        services.Chat.LogMessage -= LogMessage;
        subscribed = false;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Volatile.Write(ref requestedMode, 0);
        if (initialized) framework.Update -= Tick;
        lock (gate)
        {
            Detach();
            mode = ProbeMode.Stopped;
            ResetObservations();
        }
    }

}
