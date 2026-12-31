using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public enum RecordingPhase { Stopped, Opening, Ready, Closing, Faulted }
public sealed record ClosedRecording(LedgerSession Session, string Path, LedgerStorageStatus Storage);
public sealed record CharacterRecordingStatus(RecordingPhase Phase, LedgerSession Session, string? Path,
    LedgerStorageStatus? Storage, ClosedRecording? LastClosed, string? Error);

/// <summary>Serializes character transitions outside the caller/game thread. Superseded opens
/// dispose their own workspace; no old writer is ever reused for another character.</summary>
public sealed class CharacterLedgerRecorder : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly LedgerPaths paths;
    private readonly Action<Exception>? reportError;
    private readonly Func<string, LedgerSession, CancellationToken, Task<LedgerWorkspace>> openWorkspace;
    private CancellationTokenSource? openingCancellation;
    private Task operation = Task.CompletedTask;
    private LedgerWorkspace? workspace;
    private CharacterRecordingStatus state = new(RecordingPhase.Stopped, default, null, null, null, null);
    private long generation;
    private bool disposed;

    public CharacterLedgerRecorder(string configDirectory, Action<Exception>? reportError = null)
        : this(configDirectory, reportError, (path, session, token) => OpenCharacterAsync(path, session, token)) { }

    internal CharacterLedgerRecorder(string configDirectory, Action<Exception>? reportError,
        Func<string, LedgerSession, Task<LedgerWorkspace>> openWorkspace)
        : this(configDirectory, reportError, AdaptOpen(openWorkspace)) { }

    internal CharacterLedgerRecorder(string configDirectory, Action<Exception>? reportError,
        Func<string, LedgerSession, CancellationToken, Task<LedgerWorkspace>> openWorkspace)
    { paths = new(configDirectory); this.reportError = reportError; this.openWorkspace = openWorkspace ?? throw new ArgumentNullException(nameof(openWorkspace)); }

    private static Func<string, LedgerSession, CancellationToken, Task<LedgerWorkspace>> AdaptOpen(Func<string, LedgerSession, Task<LedgerWorkspace>> open)
    { ArgumentNullException.ThrowIfNull(open); return (path, session, _) => open(path, session); }

    internal static async Task<LedgerWorkspace> OpenCharacterAsync(string path, LedgerSession session, CancellationToken token,
        TimeSpan? leaseWait = null, Func<CancellationToken, Task>? retryDelay = null, TimeProvider? clock = null)
    {
        var budget = leaseWait ?? TimeSpan.FromSeconds(5);
        if (budget <= TimeSpan.Zero || budget > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(leaseWait));
        clock ??= TimeProvider.System;
        var started = clock.GetTimestamp();
        LedgerLeaseUnavailableException? conflict = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (conflict is not null && clock.GetElapsedTime(started) >= budget) throw conflict;
            try
            {
                // Once an open owns a workspace, never abandon it through WaitAsync(token).
                // The transition retains it only if current, otherwise closes it normally.
                return await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character).ConfigureAwait(false);
            }
            catch (LedgerLeaseUnavailableException exception)
            {
                conflict = exception;
                if (clock.GetElapsedTime(started) >= budget) throw;
                await (retryDelay?.Invoke(token) ?? Task.Delay(50, token)).ConfigureAwait(false);
            }
        }
    }

    public CharacterRecordingStatus Status
    {
        get
        {
            lock (gate)
            {
                var storage = workspace?.Status ?? state.Storage;
                var snapshot = state with { Storage = storage };
                // Retryable write failures keep admission open. A closed, unclean owned worker
                // cannot keep reporting Ready; polling must not reopen it implicitly.
                return state.Phase == RecordingPhase.Ready && storage is { Accepting: false, CleanShutdown: false }
                    ? snapshot with { Phase = RecordingPhase.Faulted, Error = storage.Error ?? "Recording worker ended unexpectedly; review unsaved state." }
                    : snapshot;
            }
        }
    }
    /// <summary>The domains that the open ledger had before this session.</summary>
    public IReadOnlyCollection<string> StoredDomains { get { lock (gate) return workspace?.StoredDomains ?? []; } }
    public Task PendingTransition { get { lock (gate) return operation; } }

    public void Select(CharacterKey? character)
    {
        if (character is not null && !character.Value.IsValid) throw new ArgumentException("Valid character required.", nameof(character));
        lock (gate)
        {
            if (disposed) return;
            if (character is { } same && state.Session.Character == same && state.Phase is RecordingPhase.Opening or RecordingPhase.Ready or RecordingPhase.Faulted) return;
            if (character is null && state.Phase is RecordingPhase.Stopped or RecordingPhase.Closing) return;
            Transition(character);
        }
    }

    // Called with gate held; only immutable IDs/paths cross into this owned asynchronous job.
    private void Transition(CharacterKey? character)
    {
        var version = ++generation;
        openingCancellation?.Cancel();
        var source = character is null ? null : new CancellationTokenSource();
        openingCancellation = source;
        var previous = operation;
        var old = workspace; workspace = null;
        var session = character is { } key ? new LedgerSession(Guid.NewGuid(), key) : default;
        var path = character is { } selected ? paths.DatabaseFor(selected) : null;
        state = state with { Phase = character is null ? RecordingPhase.Closing : RecordingPhase.Opening,
            Session = session, Path = path, Storage = null, Error = null };
        operation = Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                if (old is not null) await CloseAsync(old).ConfigureAwait(false);
                lock (gate) if (generation != version) return;
                if (character is null)
                { lock (gate) if (generation == version) state = state with { Phase = RecordingPhase.Stopped }; return; }
                var opened = await openWorkspace(path!, session, source!.Token).ConfigureAwait(false);
                var retain = false;
                lock (gate)
                    if (generation == version && !disposed)
                    {
                        workspace = opened; retain = true;
                        state = state with { Phase = RecordingPhase.Ready, Storage = opened.Status };
                    }
                if (!retain) await CloseAsync(opened).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (source?.IsCancellationRequested == true) { }
            catch (Exception exception)
            {
                lock (gate) if (generation == version) state = state with { Phase = RecordingPhase.Faulted, Error = exception.Message };
                try { reportError?.Invoke(exception); } catch { }
            }
            finally
            {
                if (source is not null)
                {
                    lock (gate) if (ReferenceEquals(openingCancellation, source)) openingCancellation = null;
                    source.Dispose();
                }
            }
        });
    }

    private async Task CloseAsync(LedgerWorkspace value)
    {
        await value.DisposeAsync().ConfigureAwait(false);
        lock (gate) state = state with { LastClosed = new(value.Session, value.DatabasePath, value.Status) };
    }

    public AdmissionResult TryEnqueue(CaptureEnvelope envelope)
    {
        lock (gate)
        {
            if (disposed || workspace is null) return AdmissionResult.Closed;
            return workspace.TryEnqueue(envelope);
        }
    }

    public Task<UserAnnotationReceipt> SaveAnnotationAsync(LedgerReader reader, UserAnnotationCommand command, CancellationToken token = default)
    {
        LedgerWorkspace? active;
        lock (gate)
        {
            active = workspace is { } current && current.Session.Character == reader.Character && current.Purpose == reader.Purpose &&
                string.Equals(current.DatabasePath, reader.DatabasePath, StringComparison.OrdinalIgnoreCase) ? current : null;
        }
        return LedgerAnnotations.SaveAsync(reader, command, active, token);
    }

    public Task<UserLinkReceipt> SaveLinkAsync(LedgerReader reader, UserLinkCommand command, CancellationToken token = default)
    {
        LedgerWorkspace? active;
        lock (gate)
        {
            active = workspace is { } current && current.Session.Character == reader.Character && current.Purpose == reader.Purpose &&
                string.Equals(current.DatabasePath, reader.DatabasePath, StringComparison.OrdinalIgnoreCase) ? current : null;
        }
        return LedgerUserLinks.SaveAsync(reader, command, active, token);
    }

    public AdmissionResult ReportGap(LedgerSession session, IReadOnlyCollection<LedgerDomain> domains, string reason)
    {
        lock (gate) return disposed || workspace is null ? AdmissionResult.Closed : workspace.ReportGap(session, domains, reason);
    }

    public async Task FlushAsync(CancellationToken token = default)
    {
        LedgerWorkspace active;
        lock (gate) active = workspace ?? throw new InvalidOperationException("Recording workspace is not ready.");
        await active.FlushAsync(token).ConfigureAwait(false);
    }

    public AdmissionResult ReportEquipmentGap(LedgerSession session, string reason, int container = EquipmentObservation.Container)
    {
        lock (gate) return disposed || workspace is null ? AdmissionResult.Closed : workspace.ReportEquipmentGap(session, reason, container);
    }

    public async ValueTask DisposeAsync()
    {
        Task pending;
        lock (gate)
        {
            if (!disposed) { Transition(null); disposed = true; }
            pending = operation;
        }
        await pending.ConfigureAwait(false);
    }
}
