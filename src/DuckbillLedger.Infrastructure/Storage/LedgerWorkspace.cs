using System.Diagnostics;
using System.Threading.Channels;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Core.Capture;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed record LedgerWorkspaceOptions(int QueueCapacity = 65_536, long QueueBytes = 32 * 1024 * 1024,
    int BatchSize = 512, int CommitMilliseconds = 1000, int ShutdownMilliseconds = 2000);

/// <summary>One connection and one writer task, with non-blocking bounded admission. All SQLite
/// operations, including startup and disposal, run outside game/UI callbacks.</summary>
public sealed class LedgerWorkspace : ILedgerWorkspace
{
    private readonly object gate = new();
    private readonly Channel<QueuedCapture> queue;
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly Dictionary<string, PendingGap> gaps = new(StringComparer.Ordinal);
    private readonly HashSet<string> domains = new(StringComparer.Ordinal);
    private sealed record FlushRequest(long Target, long GapTarget, TaskCompletionSource Completion);
    private readonly List<FlushRequest> flushes = [];
    private long gapGeneration, committedGapGeneration;
    private readonly LedgerWorkspaceOptions options;
    private readonly string path;
    private readonly LedgerPurpose purpose;
    private readonly LedgerWriteHooks? hooks;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task worker;
    private LedgerStorageStatus status = new(true, LedgerAvailability.Loading, 0, 0, 0, 0, 0, 0, 0, null, null, false, "");
    private bool stopping, workerStopped;
    private long stopAt;

    public LedgerSession Session { get; }
    public Guid Dataset { get; private set; }
    /// <summary>The domains that the ledger had when it was opened.</summary>
    public IReadOnlyCollection<string> StoredDomains { get; private set; } = [];
    public string DatabasePath => path;
    public LedgerPurpose Purpose => purpose;
    public LedgerAvailability Availability => Status.Availability;
    public LedgerStorageStatus Status { get { lock (gate) return status; } }

    private LedgerWorkspace(string path, LedgerSession session, LedgerPurpose purpose,
        LedgerWorkspaceOptions options, LedgerWriteHooks? hooks)
    {
        if (!session.IsValid || !Path.IsPathFullyQualified(path)) throw new ArgumentException("Absolute path and valid session required.");
        if (options.QueueCapacity is < 1 or > 65_536 || options.QueueBytes is < 4096 or > 32 * 1024 * 1024 ||
            options.BatchSize is < 1 or > 512 || options.CommitMilliseconds is < 1 or > 1000 || options.ShutdownMilliseconds is < 1 or > 10_000)
            throw new ArgumentOutOfRangeException(nameof(options));
        this.path = Path.GetFullPath(path); Session = session; this.purpose = purpose; this.options = options; this.hooks = hooks;
        queue = Channel.CreateBounded<QueuedCapture>(new BoundedChannelOptions(options.QueueCapacity)
        { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
        worker = Task.Run(RunAsync);
    }

    public static Task<LedgerWorkspace> OpenAsync(string path, LedgerSession session, LedgerPurpose purpose,
        LedgerWorkspaceOptions? options = null) => OpenForChecksAsync(path, session, purpose, options, null);

    internal static async Task<LedgerWorkspace> OpenForChecksAsync(string path, LedgerSession session, LedgerPurpose purpose,
        LedgerWorkspaceOptions? options, LedgerWriteHooks? hooks)
    {
        var workspace = new LedgerWorkspace(path, session, purpose, options ?? new(), hooks);
        await workspace.ready.Task.ConfigureAwait(false);
        return workspace;
    }

    public AdmissionResult TryEnqueue(CaptureEnvelope envelope)
    {
        if (envelope is null) return AdmissionResult.Invalid;
        if (envelope.Character != Session.Character || envelope.Id.Session != Session.Id) return AdmissionResult.WrongSession;
        if (!envelope.IsValid) return AdmissionResult.Invalid;
        lock (gate)
        {
            if (!status.Accepting) return AdmissionResult.Closed;
            var affected = envelope.Updates.Select(u => u.Domain.ToString()).Concat(envelope.Flows.Select(f => f.Domain.ToString())).Distinct().ToArray();
            var quantityDomains = envelope.Updates.Select(u => u.Domain.ToString()).Distinct().ToArray();
            var causeOnly = envelope.Updates.IsEmpty && (envelope.Equipment is not null || envelope.Id.Source is CauseLogContracts.LogSource or CauseLogContracts.FlowSource or MarketSales.Source || LedgerAnnotations.IsAnnotation(envelope.Id.Source) || LedgerUserLinks.IsLink(envelope.Id.Source));
            if (affected.Any(d => !domains.Contains(d)) && domains.Count + affected.Count(d => !domains.Contains(d)) > 128)
            {
                if (!causeOnly || quantityDomains.Length > 0) foreach (var domain in domains) MarkGap(domain, "domain capacity exceeded");
                return AdmissionResult.Invalid;
            }
            // The place of market income has no balance, so it never needs a gap of its own.
            if (envelope.Id.Source != MarketSales.Source) foreach (var domain in affected) domains.Add(domain);
            var bytes = envelope.EstimatedBytes;
            if (status.Pending >= options.QueueCapacity || status.PendingBytes + bytes > options.QueueBytes ||
                !queue.Writer.TryWrite(new(envelope, status.Accepted + 1, bytes)))
            {
                // Missing interpretation/log evidence is not a lost quantity snapshot.
                if (envelope.Equipment is { } equipment) MarkGap(equipment.Domain.ToString(), "equipment capture queue overflow", equipmentOnly: true);
                foreach (var domain in causeOnly ? quantityDomains : affected.DefaultIfEmpty("*")) MarkGap(domain, "capture queue overflow");
                status = status with { Rejected = status.Rejected + 1 };
                Signal();
                return AdmissionResult.QueueFull;
            }
            status = status with { Accepted = status.Accepted + 1, Pending = status.Pending + 1, PendingBytes = status.PendingBytes + bytes };
            if (status.Pending >= options.BatchSize) Signal();
            return AdmissionResult.Accepted;
        }
    }

    private void MarkGap(string domain, string reason, bool equipmentOnly = false)
    {
        gapGeneration++;
        var key = equipmentOnly ? "equipment/" + domain : domain;
        gaps.TryGetValue(key, out var prior);
        gaps[key] = new(domain, status.Accepted, (prior?.Signals ?? 0) + 1, reason, equipmentOnly);
        status = status with
        {
            GapCount = status.GapCount + 1, PendingGapSignals = gapGeneration - committedGapGeneration,
            Availability = status.Availability == LedgerAvailability.Unavailable ? status.Availability : LedgerAvailability.Gap
        };
    }

    /// <summary>Independent control-plane marker; never waits for the observation queue or does I/O.</summary>
    public AdmissionResult ReportGap(LedgerSession session, IReadOnlyCollection<LedgerDomain> affected, string reason)
    {
        if (session != Session) return AdmissionResult.WrongSession;
        if (affected is null || affected.Count is < 1 or > 128 || string.IsNullOrWhiteSpace(reason) || reason.Length > 256 ||
            affected.Any(d => !d.IsValid || d.Kind == "character" && d.OwnerId != Session.Character.ContentId)) return AdmissionResult.Invalid;
        lock (gate)
        {
            if (!status.Accepting) return AdmissionResult.Closed;
            var names = affected.Select(d => d.ToString()).Distinct().ToArray();
            if (domains.Count + names.Count(n => !domains.Contains(n)) > 128) return AdmissionResult.Invalid;
            foreach (var name in names) { domains.Add(name); MarkGap(name, reason); }
            Signal();
            return AdmissionResult.Accepted;
        }
    }

    public AdmissionResult ReportEquipmentGap(LedgerSession session, string reason, int container = EquipmentObservation.Container)
    {
        if (session != Session) return AdmissionResult.WrongSession;
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 256 || EquipmentObservation.MaximumSlotsFor(container) == 0) return AdmissionResult.Invalid;
        lock (gate)
        {
            if (!status.Accepting) return AdmissionResult.Closed;
            MarkGap(new LedgerDomain("character", Session.Character.ContentId, container).ToString(), reason, equipmentOnly: true);
            Signal(); return AdmissionResult.Accepted;
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FlushRequest request;
        lock (gate)
        {
            if (workerStopped && (status.Pending > 0 || committedGapGeneration < gapGeneration))
                throw new IOException(status.Error ?? "Writer stopped with unsaved records or coverage gaps.");
            if (status.Completed >= status.Accepted && committedGapGeneration >= gapGeneration) return;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            request = new(status.Accepted, gapGeneration, completion);
            flushes.Add(request);
            Signal();
        }
        try { await request.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally { lock (gate) flushes.Remove(request); }
    }

    private void Signal() { if (wake.CurrentCount == 0) try { wake.Release(); } catch (SemaphoreFullException) { } }

    private async Task RunAsync()
    {
        var batch = new List<QueuedCapture>(options.BatchSize);
        var pendingGaps = new Dictionary<string, PendingGap>(StringComparer.Ordinal);
        long pendingGapGeneration = 0;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // The lease also prevents closed-file restore from racing a new writer, including in another process.
            using var lease = AcquireLease(path);
            var existed = File.Exists(path);
            using var db = SqliteRuntime.Open(path, false);
            Dataset = LedgerSchema.Initialize(db, Session.Character, purpose, existed);
            using (var domainQuery = SqliteRuntime.Command(db, "SELECT domain FROM Domains LIMIT 129"))
            using (var domainReader = domainQuery.ExecuteReader())
            {
                while (domainReader.Read()) domains.Add(domainReader.GetString(0));
                if (domains.Count > 128) throw new InvalidDataException("Ledger domain capacity exceeded.");
                StoredDomains = domains.ToHashSet(StringComparer.Ordinal);
            }
            if (SqliteRuntime.String(db, "PRAGMA journal_mode=WAL") != "wal")
                throw new IOException("This database could not enter WAL mode; recording was not started.");
            SqliteRuntime.Execute(db, "PRAGMA synchronous=FULL; PRAGMA wal_autocheckpoint=1000;");
            if (SqliteRuntime.Long(db, "PRAGMA synchronous") != 2) throw new IOException("SQLite FULL durability could not be enabled.");
            using (var transaction = new SqliteUnitOfWork(db))
            {
                var unclean = SqliteRuntime.Long(db, "SELECT coalesce((SELECT clean FROM Sessions ORDER BY rowid DESC LIMIT 1),1)") == 0;
                SqliteRuntime.Execute(db, "INSERT INTO Sessions VALUES($s,$at,NULL,0)", ("$s", Session.Id.ToString("N")), ("$at", DateTimeOffset.UtcNow.UtcTicks));
                SqliteRuntime.Execute(db, "UPDATE Domains SET session=$s,source='',epoch=-1,sequence=0,coverage=1,reason='new session: complete baseline required',block_ticket=-1", ("$s", Session.Id.ToString("N")));
                if (unclean) LedgerWriter.WriteGap(db, Session, new("*", 0, 0, "unclean previous shutdown; unobserved interval"));
                else LedgerEquipment.InvalidateSession(db, Session, 0, "new equipment session: complete baseline required");
                transaction.Commit();
                var savedTicks = SqliteRuntime.Long(db, "SELECT coalesce((SELECT committed FROM Observations ORDER BY commit_id DESC LIMIT 1),0)");
                lock (gate) status = status with { Availability = unclean ? LedgerAvailability.Gap : LedgerAvailability.Ready,
                    GapCount = unclean ? 1 : 0, LastCommit = LedgerWriter.MaximumCommit(db), SqliteVersion = SqliteRuntime.Version,
                    LastSavedAt = savedTicks == 0 ? null : LedgerReader.At(savedTicks) };
            }
            ready.TrySetResult();
            while (true)
            {
                bool shouldStop;
                lock (gate) shouldStop = stopping;
                if (!shouldStop && batch.Count == 0)
                    await wake.WaitAsync(options.CommitMilliseconds).ConfigureAwait(false);
                while (batch.Count < options.BatchSize && queue.Reader.TryRead(out var capture)) batch.Add(capture);
                lock (gate)
                {
                    foreach (var gap in gaps.Values)
                    {
                        var key = gap.EquipmentOnly ? "equipment/" + gap.Domain : gap.Domain;
                        pendingGaps.TryGetValue(key, out var prior);
                        pendingGaps[key] = gap with { BlockTicket = Math.Max(gap.BlockTicket, prior?.BlockTicket ?? 0), Signals = gap.Signals + (prior?.Signals ?? 0) };
                    }
                    gaps.Clear();
                    pendingGapGeneration = gapGeneration;
                    shouldStop = stopping;
                }
                if (batch.Count > 0 || pendingGaps.Count > 0)
                {
                    try
                    {
                        var maximum = LedgerWriter.Write(db, Session, batch, pendingGaps.Values.ToArray(), hooks);
                        lock (gate)
                        {
                            committedGapGeneration = pendingGapGeneration;
                            status = status with { Completed = status.Completed + batch.Count, Pending = status.Pending - batch.Count,
                                PendingGapSignals = gapGeneration - committedGapGeneration,
                                PendingBytes = status.PendingBytes - batch.Sum(b => b.Bytes), LastCommit = maximum,
                                LastSavedAt = DateTimeOffset.UtcNow, Error = null,
                                Availability = status.GapCount > 0 ? LedgerAvailability.Gap : LedgerAvailability.Ready };
                            CompleteFlushes();
                        }
                        batch.Clear(); pendingGaps.Clear();
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        lock (gate) status = status with { Availability = LedgerAvailability.Unavailable, Error = exception.Message };
                        if (shouldStop && Stopwatch.GetTimestamp() >= Volatile.Read(ref stopAt)) break;
                        await Task.Delay(100).ConfigureAwait(false);
                        continue;
                    }
                }
                lock (gate) shouldStop = stopping && status.Pending == 0 && gaps.Count == 0;
                if (shouldStop)
                {
                    SqliteRuntime.Execute(db, "UPDATE Sessions SET clean=1,ended=$at WHERE id=$s", ("$at", DateTimeOffset.UtcNow.UtcTicks), ("$s", Session.Id.ToString("N")));
                    SqliteRuntime.Execute(db, "PRAGMA wal_checkpoint(PASSIVE)");
                    lock (gate) status = status with { CleanShutdown = true };
                    break;
                }
                if (stopping && Stopwatch.GetTimestamp() >= Volatile.Read(ref stopAt)) break;
                if (batch.Count == 0 && Status.Pending > 0) Signal();
            }
        }
        catch (Exception exception)
        {
            lock (gate) status = status with { Availability = LedgerAvailability.Unavailable, Error = exception.Message };
            ready.TrySetException(exception);
        }
        finally
        {
            lock (gate)
            {
                // Publish finalization under the same gate as FlushAsync registration. Task.IsCompleted
                // is still false here and cannot prevent a late, permanently uncompleted flush.
                workerStopped = true;
                var unsaved = status.Pending > 0 || committedGapGeneration < gapGeneration;
                status = status with { Accepting = false,
                    Availability = unsaved ? LedgerAvailability.Unavailable : status.Availability,
                    Error = unsaved ? status.Error ?? "Shutdown deadline reached; unsaved captures or coverage gaps remain." : status.Error };
                foreach (var flush in flushes) flush.Completion.TrySetException(new IOException(status.Error ?? "Writer stopped before requested flush."));
                flushes.Clear();
            }
            hooks?.AfterStopped?.Invoke();
        }
    }

    private void CompleteFlushes()
    {
        for (var i = flushes.Count - 1; i >= 0; i--)
            if (flushes[i].Target <= status.Completed && flushes[i].GapTarget <= committedGapGeneration)
            { flushes[i].Completion.TrySetResult(); flushes.RemoveAt(i); }
    }

    internal static FileStream AcquireLease(string path)
    {
        try { return new(path + ".writer.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        // Only OS sharing/lock conflicts are eligible for the recorder's bounded startup wait.
        // Permissions, path failures and other I/O errors keep their original failure behavior.
        catch (IOException exception) when ((exception.HResult & 0xffff) is 32 or 33)
        { throw new LedgerLeaseUnavailableException(exception); }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (!stopping)
            {
                stopping = true;
                stopAt = Stopwatch.GetTimestamp() + options.ShutdownMilliseconds * Stopwatch.Frequency / 1000;
                status = status with { Accepting = false };
                Signal();
            }
        }
        // The owned worker closes its own connection. No cross-thread forced disposal or orphan writer.
        await worker.ConfigureAwait(false);
    }
}
