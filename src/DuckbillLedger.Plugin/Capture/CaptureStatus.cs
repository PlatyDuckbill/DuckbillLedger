using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Diagnostics;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Infrastructure.Diagnostics;
using DuckbillLedger.Infrastructure.Storage;

namespace DuckbillLedger.Plugin.Capture;

internal sealed record RetainerReceiveStatus(bool Requested, bool Active, int Hooks, int InFlight, string? Error,
    string Environment, RetainerReceiveSnapshot Data);

internal sealed record CaptureStatus(bool Requested, bool Active, bool NeedsBags, bool NeedsGil, bool NeedsCrystals, bool NeedsEquipped, bool NeedsKeyItems,
    int ObservedArmouryContainers, int ObservedCurrencies, int ValidCurrencyContracts, long Reads, long Rejected, string? Error, CharacterRecordingStatus Recording,
    int ValidContracts, bool ContractsReady, CausePipelineStatus Causes, long IgnoredLogs, long LostCauseCallbacks,
    RetainerEvidenceSnapshot Retainers, RetainerReceiveStatus Receiving, ReadbackDiagnostics? Readback, SavedRetainers? Holdings = null, ExplainedCounts Explained = default, SavedBozja? Bozja = null)
{
    /// <summary>The recording stopped by itself and begins again after a wait.</summary>
    public bool Restarting => Requested && !Active && Error is not null;
    /// <summary>The one word shown beside the pages. A paused recording with an error is a problem, not a pause.</summary>
    public RecordingState State =>
        Error is not null || Recording.Error is not null || Recording.Phase == RecordingPhase.Faulted ||
        Recording.Storage is { } storage && (storage.Error is not null || storage.Availability == Core.LedgerAvailability.Unavailable || storage.Rejected > 0) ? RecordingState.Problem :
        !Requested ? RecordingState.Paused :
        Active && Recording.Phase == RecordingPhase.Ready ? RecordingState.Recording : RecordingState.Waiting;
}

internal enum RecordingState { Recording, Waiting, Paused, Problem }
