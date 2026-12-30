using DuckbillLedger.Core.Inventory;

namespace DuckbillLedger.Core.Diagnostics;

public enum ProbeMode { Stopped, Baseline, Observe }
public enum ProbeRecordKind { Session, RetainerCandidate, ContainerState, Inventory, Log }
public enum ProbeReadiness { Unknown, Unloaded, Loaded }
public enum ProbeActor { Unknown, Local, OtherPlayer, NonPlayer }
public enum ProbeFault { None, ServiceResolution, CaptureFailed, CharacterChanged }
public enum ProbeInventoryKind { None, Added, Removed, Changed }
public enum ProbeWalletState { Unavailable, NotPresent, Present }
public enum ProbeWalletSource { None, CurrencyManager, InventoryManagerGil }
public enum ProbeArea { Unknown, CharacterContainers, RetainerContainers }
public enum ProbeCostKind { Tick, Inventory, Log }
public enum ProbeCostPhase { Steady, Start, ContextPoll }

public readonly record struct ProbeItem(uint ItemId, int Quantity, bool Hq, bool Collectable, uint Collectability);
public readonly record struct ProbeWallet(ProbeWalletState State, uint Count, ProbeWalletSource Source = ProbeWalletSource.None);
public readonly record struct ProbeParameters(byte IntegerMask, int P0, int P1, int P2, int P3, int P4, int P5);

/// <summary>Sanitized diagnostic values only. Candidate aliases never establish container ownership.</summary>
public readonly record struct ProbeRecord(
    long Sequence, DateTimeOffset ObservedAt, int Epoch, ProbeRecordKind Kind,
    int Container = 0, int Slot = 0, ProbeReadiness Readiness = ProbeReadiness.Unknown,
    int CandidateAlias = 0, ProbeItem Before = default, ProbeItem After = default,
    ProbeWallet Wallet = default, uint LogId = 0, int ParameterCount = 0,
    ProbeParameters Parameters = default, ProbeActor SourceActor = ProbeActor.Unknown,
    ProbeActor TargetActor = ProbeActor.Unknown, int ContainerSlots = 0,
    bool RetainerReady = false, uint? CandidateGil = null, ProbeInventoryKind InventoryKind = ProbeInventoryKind.None,
    bool RetainerAvailable = false, long MonotonicTicks = 0,
    ProbeArea Area = ProbeArea.Unknown, long Batch = 0, InventoryAdmission? Guard = null);

public readonly record struct ProbeCost(long Ordinal, DateTimeOffset ObservedAt, long MonotonicTicks,
    int Epoch, ProbeCostKind Kind, double Milliseconds, long? AllocatedBytes,
    long Batch = 0, int Input = 0, int Visited = 0, int Captured = 0, int RetainerAdded = 0, uint LogId = 0,
    ProbeCostPhase Phase = ProbeCostPhase.Steady);

public sealed record ProbeSeries(double[] Values)
{
    public ProbeStatistics Statistics()
    {
        if (Values.Length == 0) return default;
        var sorted = (double[])Values.Clone();
        Array.Sort(sorted);
        return new(sorted.Length, sorted.Average(), sorted[(int)Math.Ceiling(sorted.Length * .95) - 1],
            sorted[(int)Math.Ceiling(sorted.Length * .99) - 1], sorted[^1]);
    }
}

public readonly record struct ProbeStatistics(int Count, double Mean, double P95, double P99, double Max);
public sealed record ProbeMetrics(ProbeSeries FrameInterval, ProbeSeries OwnCallback, ProbeSeries OwnTick,
    ProbeSeries OwnFrame, long CallbackCount, long CallbackAllocatedBytes,
    long TotalFrames = 0, double RunMaxOwnFrame = 0);

public sealed record ProbeSnapshot(
    ProbeMode Mode, ProbeFault Fault, bool InventoryServiceResolved, bool BaselineClean,
    bool CharacterLoaded, int Epoch, long InventoryBatches, long InventoryChanges, long MetadataOnly,
    long IgnoredChanges, long InvalidValues, long LostSamples, long WrongThread, long BudgetExceeded,
    long TruncatedParameters, long Overwritten, ProbeMetrics Baseline, ProbeMetrics Observation,
    ProbeRecord[] Records, ProbeCost[]? WorstCosts = null, InventoryGuardSummary? Guard = null);
