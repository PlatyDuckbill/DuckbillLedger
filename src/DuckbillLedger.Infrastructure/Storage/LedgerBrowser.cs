using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed record LedgerBrowserState(string? Path, CharacterKey Character, LedgerPurpose Purpose,
    HistoryFilter Filter, bool UsesDefaultPeriod, DashboardSnapshot? Dashboard, HistoryPage? Page,
    ImmutableArray<HistoryItem> Rows, ObservationDetail? Detail, RestorePreview? Restore,
    bool Busy, string? Error, string? Result, BackupProgress? BackupProgress,
    ActivityPage? ActivitiesPage = null, ImmutableArray<LedgerActivity> Activities = default,
    ActivityDetail? ActivityDetail = null, ImmutableArray<AssetHoldingTotal> AssetTotals = default,
    string? ViewError = null, Guid? LiveSession = null, CharacterCaptureScopeSnapshot? CaptureScope = null,
    BackupCatalogSnapshot? Backups = null, DataArtifact? Artifact = null,
    long RawHistoryOffset = 0, long ActivityHistoryOffset = 0, StoredLedgerCatalogSnapshot? StoredLedgers = null,
    StatisticsPage? Statistics = null, UserAnnotationPage? UserAnnotations = null, StatisticsExportProgress? CsvProgress = null,
    QuantityStatisticsPage? QuantityStatistics = null, UserLinkPage? UserLinks = null, UserLinkDraft? LinkDraft = null,
    UserClassificationComparison? AnnotationComparison = null, HistoricalBalancePage? HistoricalBalances = null,
    FlowTrendSnapshot? FlowTrend = null, EquipmentHistoryPage? Equipment = null, MoneyFlowSnapshot? MoneyFlow = null,
    MoneyTrendSnapshot? MoneyTrend = null, MoneyPeriodPreset? MoneyPeriod = null, CauseLogWindow? NearbyCauseLogs = null,
    OriginalLookup? OriginalLookup = null, HistoryReturnPoint? HistoryReturn = null)
{
    // A balance inspection does not replace a separate lookup in the history tab.
    public OriginalLookup? BalanceOriginal { get; init; }
    public HistoricalBalancePage? WalletBalances { get; init; }
    public OriginalLookup? WalletOriginal { get; init; }
    public MoneyComparison? PeriodComparison { get; init; }
    public AssetChangePage? AssetChanges { get; init; }
    public MoneyPlacePage? MoneyPlaces { get; init; }
    /// <summary>Saved beside this ledger file. A backup in another folder has none.</summary>
    public RetainerBook Retainers { get; init; } = RetainerBook.Empty;
    public BozjaNotes Bozja { get; init; } = BozjaNotes.Empty;
    public UnresolvedGilReview? UnresolvedReview { get; init; }
    public SourceGilReview? SourceReview { get; init; }
    public IGilReview? GilReview => (IGilReview?)SourceReview ?? UnresolvedReview;
    public OriginalLookup? ReviewOriginal { get; init; }
    public OriginalLookup? UnresolvedOriginal
    {
        get => UnresolvedReview is not null ? ReviewOriginal : null;
        init => ReviewOriginal = value;
    }
    public bool InspectingMoney => GilReview is not null || WalletBalances is not null || PeriodComparison is not null ||
        MoneyTrend is { } chart && MoneyFlow is { } money && chart.Matches(money) && chart.WindowToUtc < chart.Range.ToUtc;
}

/// <summary>UI-independent asynchronous browser. Draw reads a single immutable state snapshot.
/// New requests cancel and join old requests; generation checks discard stale results.</summary>
public sealed partial class LedgerBrowser
{
    public const int MaximumHistoryRows = 2000;
    private readonly object gate = new();
    private readonly Action<Exception>? reportError;
    private readonly TimeProvider timeProvider;
    private readonly bool includeCaptureScope;
    private readonly Func<LedgerReader, RestorePreview, CancellationToken, Task<RestoreResult>> restoreClosed;
    private readonly Func<LedgerReader, UserAnnotationCommand, CancellationToken, Task<UserAnnotationReceipt>> saveAnnotation;
    private readonly Func<LedgerReader, UserLinkCommand, CancellationToken, Task<UserLinkReceipt>> saveLink;
    private int defaultMonths;
    private LedgerBrowserState state;
    private CancellationTokenSource? cancellation;
    private Task operation = Task.CompletedTask;
    private int generation;
    private bool stopped;
    private long? lastLiveRefresh;
    private TimeSpan viewReadTime;

    /// <summary>Time between the starts of two automatic updates. A large ledger can take
    /// seconds to read, so reading stays within a fifth of the time up to the longest wait.</summary>
    public static TimeSpan LiveRefreshInterval(TimeSpan readTime) =>
        TimeSpan.FromTicks(Math.Clamp(readTime.Ticks, TimeSpan.FromSeconds(0.4).Ticks, TimeSpan.FromSeconds(3).Ticks) * 5);
    private long restoreVersion;
    private bool restoreOperation;
    private bool restoreApplication;
    private long dataEpoch, stateDataEpoch;

    public LedgerBrowser(int defaultMonths = HistoryRange.DefaultMonths, Action<Exception>? reportError = null, TimeProvider? timeProvider = null,
        bool includeCaptureScope = false, Func<LedgerReader, UserAnnotationCommand, CancellationToken, Task<UserAnnotationReceipt>>? saveAnnotation = null,
        Func<LedgerReader, UserLinkCommand, CancellationToken, Task<UserLinkReceipt>>? saveLink = null, Func<CharacterKey, DateTimeOffset?>? sessionStart = null)
        : this(defaultMonths, reportError, timeProvider, includeCaptureScope, LedgerDataManagement.RestoreClosedAsync, saveAnnotation, saveLink) => this.sessionStart = sessionStart;

    internal LedgerBrowser(int defaultMonths, Action<Exception>? reportError, TimeProvider? timeProvider, bool includeCaptureScope,
        Func<LedgerReader, RestorePreview, CancellationToken, Task<RestoreResult>> restoreClosed,
        Func<LedgerReader, UserAnnotationCommand, CancellationToken, Task<UserAnnotationReceipt>>? saveAnnotation = null,
        Func<LedgerReader, UserLinkCommand, CancellationToken, Task<UserLinkReceipt>>? saveLink = null)
    {
        this.reportError = reportError;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.includeCaptureScope = includeCaptureScope;
        this.restoreClosed = restoreClosed ?? throw new ArgumentNullException(nameof(restoreClosed));
        this.saveAnnotation = saveAnnotation ?? ((reader, command, token) => LedgerAnnotations.SaveAsync(reader, command, token: token));
        this.saveLink = saveLink ?? ((reader, command, token) => LedgerUserLinks.SaveAsync(reader, command, token: token));
        this.defaultMonths = defaultMonths;
        state = new(null, default, LedgerPurpose.Offline,
            new(HistoryRange.RecentMonths(this.timeProvider.GetLocalNow(), defaultMonths)), true, null, null, [], null, null, false, null, null, null);
    }

    private readonly Func<CharacterKey, DateTimeOffset?>? sessionStart;

    /// <summary>When the character of this ledger came into the game. Null: not known, so there is no such period to choose.</summary>
    public DateTimeOffset? SessionStart(LedgerBrowserState s) => s.Path is not null && s.Purpose == LedgerPurpose.Character ? sessionStart?.Invoke(s.Character) : null;

    public LedgerBrowserState State { get { lock (gate) return state; } }
    public Task PendingOperation { get { lock (gate) return operation; } }

    public void Open(string path, CharacterKey character, LedgerPurpose purpose)
    {
        ClearRestorePreview();
        lock (gate) state = state with { Backups = null, Artifact = null };
        Start((s, token) =>
        {
            var next = SwitchSource(s, System.IO.Path.GetFullPath(path), character, purpose);
            MoneyPeriodPreset? first; lock (gate) first = startPeriod;
            // Only the first ledger of this window. A period that the user chose stays when another ledger opens.
            if (first is { } period && s.Path is null && s.UsesDefaultPeriod)
                next = next with { UsesDefaultPeriod = period == MoneyPeriodPreset.DefaultRecent, MoneyPeriod = period, Filter = new(next.Filter.Range) };
            return LoadAsync(next, token, resetDataActions: true);
        }, needsExistingSnapshot: false);
    }

    private MoneyPeriodPreset? startPeriod;

    /// <summary>The period that the first opened ledger shows. Without one, the default number of months is shown.</summary>
    public void SetStartPeriod(MoneyPeriodPreset period)
    {
        if (!MoneyPeriods.Follows(period)) throw new ArgumentOutOfRangeException(nameof(period));
        lock (gate) startPeriod = period;
    }

    private string? recordedPath;
    private Guid recordedSession;

    /// <summary>Opens the ledger being recorded, once for each recording session. A ledger that the
    /// user chose stays open. A failed open is reported and not repeated.</summary>
    public bool FollowRecording(CharacterRecordingStatus recording)
    {
        if (recording is not { Phase: RecordingPhase.Ready, Path: { } path } || !recording.Session.IsValid) return false;
        lock (gate)
        {
            if (stopped || state.Busy || state.Restore is not null || recordedSession == recording.Session.Id) return false;
            var open = state is { Path: { } shown, Purpose: LedgerPurpose.Character } && SamePath(shown, path);
            if (!open && state.Path is { } other && (recordedPath is null || !SamePath(other, recordedPath))) return false;
            recordedSession = recording.Session.Id; recordedPath = path;
            if (!open) Open(path, recording.Session.Character, LedgerPurpose.Character);
            return !open;
        }
    }

    /// <summary>The user asks for the ledger being recorded. Later sessions are followed again.</summary>
    public void OpenRecording(CharacterRecordingStatus recording)
    {
        if (recording is not { Phase: RecordingPhase.Ready, Path: { } path } || !recording.Session.IsValid) return;
        lock (gate) { recordedSession = recording.Session.Id; recordedPath = path; }
        Open(path, recording.Session.Character, LedgerPurpose.Character);
    }

    public void CreateOffline(string root)
    {
        ClearRestorePreview();
        lock (gate) state = state with { Backups = null, Artifact = null };
        Start(async (s, token) =>
        {
            var path = await OfflineFixture.CreateAsync(root, token).ConfigureAwait(false);
            return await LoadAsync(SwitchSource(s, path, OfflineFixture.Character, LedgerPurpose.Offline), token, resetDataActions: true).ConfigureAwait(false);
        }, needsExistingSnapshot: false);
    }

    private static LedgerBrowserState SwitchSource(LedgerBrowserState s, string path, CharacterKey character, LedgerPurpose purpose)
    {
        // A location contains its owner. It and any constraints derived from that
        // owner's statistics cannot be carried into a different saved ledger.
        if (s.Path is not null && (s.Character != character || s.Purpose != purpose || !SamePath(s.Path, path)))
            s = s with { Filter = new(s.Filter.Range), LiveSession = null, HistoryReturn = null };
        return s with { Path = path, Character = character, Purpose = purpose };
    }

    public void Refresh(HistoryFilter? filter = null, bool? useDefaultPeriod = null) => Start((s, token) => LoadAsync(s with
    {
        Filter = filter ?? s.Filter,
        UsesDefaultPeriod = useDefaultPeriod ?? (filter is null && s.UsesDefaultPeriod),
        MoneyPeriod = filter is not null || useDefaultPeriod is not null ? null : s.MoneyPeriod,
    }, token));

    /// <summary>Clear narrowing conditions while retaining the applied period and its relative/custom mode.</summary>
    public void ResetFilters() => Start((s, token) => LoadAsync(s with { Filter = new(s.Filter.Range) }, token));

    public void OpenMoneyHistory(MoneyFlowSnapshot snapshot, FlowCause? cause = null, bool includeEstimates = true) => Start(async (s, token) =>
    {
        if (!ReferenceEquals(s.MoneyFlow, snapshot) || s.Dashboard is not { } view ||
            view.Dataset != snapshot.Dataset || view.Revision != snapshot.Revision || view.Fence != snapshot.Fence ||
            cause is { } selected && !snapshot.Sources.Any(row => row.Cause == selected &&
                (row.Income(includeEstimates) != 0 || row.Expense(includeEstimates) != 0)))
            throw new InvalidOperationException("Money flow selection changed; refresh it first.");
        return await OpenHistoryAtAsync(s, snapshot.History(cause, includeEstimates), HistoryOrigin.Dashboard, token).ConfigureAwait(false);
    });

    public void OpenUnresolvedMoneyHistory(MoneyFlowSnapshot snapshot) => Start(async (s, token) =>
    {
        if (!ReferenceEquals(s.MoneyFlow, snapshot) || s.Dashboard is not { } view ||
            view.Dataset != snapshot.Dataset || view.Revision != snapshot.Revision || view.Fence != snapshot.Fence)
            throw new InvalidOperationException("Money flow selection changed; refresh it first.");
        return await OpenHistoryAtAsync(s, snapshot.UnresolvedHistory(), HistoryOrigin.Dashboard, token).ConfigureAwait(false);
    });

    /// <summary>Admit a prepared-view request from a possibly stale UI frame without
    /// cancelling a newer user operation or clearing its graph. Admission and Start
    /// share the same gate; a rejected request has no state/task side effects.</summary>
    public bool TryLoadMoneyTrend(MoneyFlowSnapshot expected, StatisticsPeriod period)
    {
        lock (gate)
        {
            if (stopped || state.Busy || state.Restore is not null || stateDataEpoch != dataEpoch ||
                state.WalletBalances is not null || state.PeriodComparison is not null || !Enum.IsDefined(period) ||
                !ReferenceEquals(state.MoneyFlow, expected) || state.Dashboard is not { } view ||
                view.Dataset != expected.Dataset || view.Revision != expected.Revision || view.Fence != expected.Fence)
                return false;
            LoadMoneyTrend(period);
            return true;
        }
    }

    public void LoadMoneyTrend(StatisticsPeriod period)
    {
        lock (gate)
        {
            state = state with { MoneyTrend = null };
            Start(async (s, token) =>
            {
                var money = s.MoneyFlow ?? throw new InvalidOperationException("Open money flow first.");
                return s with { MoneyTrend = await Reader(s).MoneyTrendAsync(money.Range, period, timeProvider.LocalTimeZone,
                    fence: money.Fence, dataset: money.Dataset, revision: money.Revision, cancellationToken: token).ConfigureAwait(false) };
            });
        }
    }

    public bool TryNextMoneyTrend(LedgerBrowserState expected, bool first = false, bool newer = false)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || expected.WalletBalances is not null || expected.PeriodComparison is not null || expected.MoneyFlow is not { } money ||
                expected.MoneyTrend is not { } trend || !trend.Matches(money) ||
                first && trend.WindowToUtc == trend.Range.ToUtc ||
                WindowTarget(trend.NewerWindowEnds, trend.WindowToUtc, trend.OlderWindowToUtc, first, newer) is null) return false;
            StartMoneyWindow(first, newer);
            return true;
        }
    }

    public void NextMoneyTrend(bool first = false) => StartMoneyWindow(first, false);

    private void StartMoneyWindow(bool first, bool newer) => Start(async (s, token) =>
    {
        if (s.MoneyTrend is not { } trend ||
            WindowTarget(trend.NewerWindowEnds, trend.WindowToUtc, trend.OlderWindowToUtc, first, newer) is not { } target) return s;
        if (s.MoneyFlow is not { } money || !trend.Matches(money)) throw new InvalidOperationException("Money trend changed.");
        var next = await Reader(s).MoneyTrendAsync(trend.Range, trend.Period,
            TimeZoneInfo.FromSerializedString(trend.CalendarRules), target.End,
            trend.Fence, trend.Dataset, trend.Revision, token).ConfigureAwait(false);
        return s with { MoneyTrend = next with { NewerWindowEnds = target.Newer } };
    });

    public void OpenMoneyTrendHistory(MoneyTrendSnapshot snapshot, MoneyTrendPoint point) => Start(async (s, token) =>
    {
        if (!ReferenceEquals(s.MoneyTrend, snapshot) || s.MoneyFlow is not { } money || !snapshot.Matches(money) ||
            !snapshot.Points.Contains(point) || !point.HasEvidence)
            throw new InvalidOperationException("Money trend selection changed; refresh it first.");
        return await OpenHistoryAtAsync(s, snapshot.History(point), HistoryOrigin.Dashboard, token).ConfigureAwait(false);
    });

    public void ClearLinkDraft() { lock (gate) state = state with { LinkDraft = null }; }

    public void PrepareLink(HistoryItem first, HistoryItem second)
    {
        // Failed or cancelled replacement must not leave an older pair available to save.
        ClearLinkDraft();
        Start(async (s, token) =>
        {
            var view = s.Dashboard ?? throw new InvalidOperationException("Open a saved database first.");
            return s with { LinkDraft = await Reader(s).PrepareLinkAsync(first, second, view.Dataset, view.Revision, view.Fence, token).ConfigureAwait(false) };
        });
    }

    public void SaveLink(UserLinkDraft draft, UserLinkKind kind, bool active, string note) => Start(async (s, token) =>
    {
        if (s.LinkDraft != draft || s.Dashboard is not { } view || view.Dataset != draft.Dataset || view.Revision != draft.Revision)
            throw new InvalidOperationException("Link selection changed; prepare it again.");
        var receipt = await saveLink(Reader(s), new(Guid.NewGuid(), draft.Dataset, draft.Revision, draft.First, draft.Second,
            draft.Previous?.Commit ?? 0, kind, active, note, timeProvider.GetUtcNow()), token).ConfigureAwait(false);
        if (!receipt.Applied) throw new InvalidOperationException(receipt.Error);
        var updated = await LoadAsync(s, CancellationToken.None).ConfigureAwait(false);
        return updated with { UserLinks = await Reader(updated).LinksAsync(updated.Filter, new(IncludeInactive: true),
            fence: updated.Dashboard!.Fence, dataset: draft.Dataset, revision: draft.Revision).ConfigureAwait(false) };
    });

    public void LoadLinks(UserLinkQuery query, bool refresh = false) => Start(async (s, token) =>
    {
        if (refresh) s = await LoadAsync(s, token).ConfigureAwait(false);
        var view = s.Dashboard ?? throw new InvalidOperationException("Open a saved database first.");
        return s with { UserLinks = await Reader(s).LinksAsync(s.Filter, query, fence: view.Fence,
            dataset: view.Dataset, revision: view.Revision, cancellationToken: token).ConfigureAwait(false), Detail = null };
    });

    public void NextLinks(bool first = false) => Start(async (s, token) =>
    {
        if (s.UserLinks is not { } page || !first && page.NextBeforeCommit is null) return s;
        return s with { UserLinks = await Reader(s).LinksAsync(s.Filter, page.Query, beforeCommit: first ? null : page.NextBeforeCommit,
            fence: page.Fence, dataset: page.Dataset, revision: page.Revision, cancellationToken: token).ConfigureAwait(false), Detail = null };
    });

    public void ExpandLinkTarget(long commit) => Start(async (s, token) =>
    {
        var page = s.UserLinks ?? throw new InvalidOperationException("Load user links first.");
        if (!page.Items.Any(row => row.First.Commit == commit || row.Second.Commit == commit))
            throw new InvalidOperationException("Record is outside the displayed link page.");
        return s with { Detail = await Reader(s).DetailAsync(commit, token, page.Dataset, page.Revision, page.Fence).ConfigureAwait(false) };
    });

    public void ExportLinks(string destination) => Start(async (s, token) =>
    {
        var page = s.UserLinks ?? throw new InvalidOperationException("Load user links first.");
        var currentGeneration = Volatile.Read(ref generation);
        var progress = new InlineProgress<StatisticsExportProgress>(p =>
        { lock (gate) if (!token.IsCancellationRequested && generation == currentGeneration) state = state with { CsvProgress = p }; });
        var count = await LedgerDataManagement.ExportLinksCsvAsync(Reader(s), s.Filter, page, destination, token, progress).ConfigureAwait(false);
        return s with { CsvProgress = null, Result = $"{count} · {destination}", Artifact = new(DataArtifactKind.Csv, System.IO.Path.GetFullPath(destination), timeProvider.GetUtcNow(), page.Dataset) };
    });

    public void LoadHistoricalBalances(AssetKey asset, LedgerDomain domain, StatisticsPeriod period, bool refresh = false)
    {
        lock (gate)
        {
            state = state with { HistoricalBalances = null, BalanceOriginal = null };
            Start(async (s, token) =>
            {
                if (refresh) s = await LoadAsync(s, token).ConfigureAwait(false);
                var view = s.Dashboard ?? throw new InvalidOperationException("Open a saved database first.");
                return s with { HistoricalBalances = await Reader(s).HistoricalBalancesAsync(s.Filter.Range, asset, domain, period, timeProvider.LocalTimeZone,
                    fence: view.Fence, dataset: view.Dataset, revision: view.Revision, cancellationToken: token).ConfigureAwait(false) };
            });
        }
    }

    public void NextHistoricalBalances(bool first = false) => StartBalanceWindow(first, false);

    private void StartBalanceWindow(bool first, bool wallet, bool newer = false) => Start(async (s, token) =>
    {
        var page = wallet ? s.WalletBalances : s.HistoricalBalances;
        if (page is null || WindowTarget(page.NewerWindowEnds, page.WindowToUtc, page.OlderWindowToUtc, first, newer) is not { } target) return s;
        var next = await Reader(s).ReadBalanceWindowAsync(page, TimeZoneInfo.FromSerializedString(page.CalendarRules),
            target.End, token).ConfigureAwait(false);
        next = next with { NewerWindowEnds = target.Newer };
        return wallet ? s with { WalletOriginal = null, WalletBalances = next } :
            s with { BalanceOriginal = null, HistoricalBalances = next };
    });

    public void LoadEquipment(bool refresh = false, LedgerDomain? domain = null)
    {
        lock (gate)
        {
            state = state with { Equipment = null };
            Start(async (s, token) =>
            {
                if (refresh) s = await LoadAsync(s, token).ConfigureAwait(false);
                var view = s.Dashboard ?? throw new InvalidOperationException("Open a saved database first.");
                return s with { Equipment = await Reader(s).EquipmentAsync(s.Filter.Range, fence: view.Fence, dataset: view.Dataset,
                    revision: view.Revision, cancellationToken: token, domain: domain).ConfigureAwait(false) };
            });
        }
    }

    public void NextEquipment(bool first = false) => Start(async (s, token) =>
    {
        if (s.Equipment is not { } page || !first && page.Next is null) return s;
        return s with { Equipment = await Reader(s).EquipmentAsync(page.Range, first ? null : page.Next,
            page.Fence, page.Dataset, page.Revision, cancellationToken: token, domain: page.Selection).ConfigureAwait(false) };
    });

    public void ExportEquipment(string destination) => Start(async (s, token) =>
    {
        var page = s.Equipment ?? throw new InvalidOperationException("Load equipment observations first.");
        var currentGeneration = Volatile.Read(ref generation);
        var progress = new InlineProgress<StatisticsExportProgress>(p =>
        { lock (gate) if (!token.IsCancellationRequested && generation == currentGeneration) state = state with { CsvProgress = p }; });
        var count = await LedgerDataManagement.ExportEquipmentCsvAsync(Reader(s), page, destination, progress, token).ConfigureAwait(false);
        return s with { CsvProgress = null, Result = $"{count} · {destination}", Artifact = new(DataArtifactKind.Csv, System.IO.Path.GetFullPath(destination), timeProvider.GetUtcNow(), page.Dataset) };
    });

    /// <summary>Prepared UI requests must not cancel a newer manual operation. Reject
    /// stale snapshots without mutating tasks, pages or restore previews.</summary>
    public bool TryLoadStatistics(DashboardSnapshot expected, StatisticsPeriod period, bool quantities = false, bool refresh = false)
    {
        lock (gate)
        {
            if (expected is null || stopped || state.Busy || state.Path is null || state.Restore is not null || !Enum.IsDefined(period) ||
                !ReferenceEquals(state.Dashboard, expected)) return false;
            if (quantities) LoadQuantityStatistics(period, refresh); else LoadStatistics(period, refresh);
            return true;
        }
    }

    public void LoadQuantityStatistics(StatisticsPeriod period, bool refresh = false) => Start(async (s, token) =>
    {
        if (refresh) s = await LoadAsync(s, token).ConfigureAwait(false);
        var view = s.Dashboard ?? throw new InvalidOperationException("Open a saved database first.");
        return s with { QuantityStatistics = await Reader(s).QuantityStatisticsAsync(s.Filter, period, timeProvider.LocalTimeZone,
            fence: view.Fence, dataset: view.Dataset, revision: view.Revision, cancellationToken: token).ConfigureAwait(false) };
    });

    public void LoadStatistics(StatisticsPeriod period, bool refresh = false) => Start(async (s, token) =>
    {
        if (refresh) s = await LoadAsync(s, token).ConfigureAwait(false);
        var view = s.Dashboard ?? throw new InvalidOperationException("Open a saved database first.");
        return s with { FlowTrend = null, Statistics = await Reader(s).StatisticsAsync(s.Filter, period, timeProvider.LocalTimeZone,
            fence: view.Fence, dataset: view.Dataset, revision: view.Revision, cancellationToken: token).ConfigureAwait(false) };
    });

    public void LoadFlowTrend(PeriodFlowRow selection, StatisticsPage snapshot)
    {
        lock (gate)
        {
            state = state with { FlowTrend = null };
            Start(async (s, token) =>
            {
                if (!ReferenceEquals(s.Statistics, snapshot) || !snapshot.Rows.Contains(selection))
                    throw new InvalidOperationException("Statistics selection changed; load its trend again.");
                return s with { FlowTrend = await Reader(s).FlowTrendAsync(s.Filter, selection.Asset, selection.IsCurrency, selection.Cause,
                    snapshot.Period, TimeZoneInfo.FromSerializedString(snapshot.CalendarRules), snapshot.WindowToUtc, snapshot.Fence,
                    snapshot.Dataset, snapshot.Revision, token).ConfigureAwait(false) };
            });
        }
    }

    public void LoadAnnotations(UserAnnotationQuery query, bool refresh = false) => Start(async (s, token) =>
    {
        if (refresh) s = await LoadAsync(s, token).ConfigureAwait(false);
        var view = s.Dashboard ?? throw new InvalidOperationException("Open a saved database first.");
        return s with { AnnotationComparison = null, UserAnnotations = await Reader(s).AnnotationsAsync(s.Filter, query, fence: view.Fence,
            dataset: view.Dataset, revision: view.Revision, cancellationToken: token).ConfigureAwait(false), Detail = null };
    });

    public void LoadAnnotationComparison() => Start(async (s, token) =>
    {
        var page = s.UserAnnotations ?? throw new InvalidOperationException("Load user annotations first.");
        return s with { AnnotationComparison = await Reader(s).AnnotationComparisonAsync(s.Filter, page.Query, page.Fence,
            page.Dataset, page.Revision, token).ConfigureAwait(false) };
    });

    public void ExportAnnotationComparison(string destination) => Start(async (s, token) =>
    {
        var comparison = s.AnnotationComparison ?? throw new InvalidOperationException("Load classification comparison first.");
        var count = await LedgerDataManagement.ExportAnnotationComparisonCsvAsync(Reader(s), s.Filter, comparison, destination, token).ConfigureAwait(false);
        return s with { Result = $"{count} · {destination}", Artifact = new(DataArtifactKind.Csv, System.IO.Path.GetFullPath(destination), timeProvider.GetUtcNow(), comparison.Dataset) };
    });

    public void NextAnnotations(bool first = false) => Start(async (s, token) =>
    {
        if (s.UserAnnotations is not { } page || !first && page.NextBeforeCommit is null) return s;
        return s with { UserAnnotations = await Reader(s).AnnotationsAsync(s.Filter, page.Query,
            beforeCommit: first ? null : page.NextBeforeCommit, fence: page.Fence, dataset: page.Dataset,
            revision: page.Revision, cancellationToken: token).ConfigureAwait(false), Detail = null };
    });

    public void ExpandAnnotationTarget(long commit) => Start(async (s, token) =>
    {
        var page = s.UserAnnotations ?? throw new InvalidOperationException("Load user annotations first.");
        if (!page.Items.Any(row => row.Record.Commit == commit)) throw new InvalidOperationException("Record is outside the displayed annotation page.");
        return s with { Detail = await Reader(s).DetailAsync(commit, token, page.Dataset, page.Revision, page.Fence).ConfigureAwait(false) };
    });

    public void ExportAnnotations(string destination) => Start(async (s, token) =>
    {
        var page = s.UserAnnotations ?? throw new InvalidOperationException("Load user annotations first.");
        var count = await LedgerDataManagement.ExportAnnotationsCsvAsync(Reader(s), s.Filter, page, destination, token).ConfigureAwait(false);
        return s with { Result = $"{count} · {destination}", Artifact = new(DataArtifactKind.Csv, destination, timeProvider.GetUtcNow(), page.Dataset) };
    });

    /// <summary>Called only for visible live-data tabs. Uses committed managed status;
    /// never polls disk, interrupts a user operation, or advances history while it is being inspected.</summary>
    public bool RefreshLiveView(CharacterRecordingStatus recording)
        => RefreshSavedView(recording, false);

    private bool RefreshSavedView(CharacterRecordingStatus recording, bool rangeChanged, bool withChart = false)
    {
        var saved = SavedView(recording);
        if (saved is null) return false;
        lock (gate)
        {
            if (stopped || state.Busy || state.Error is not null || state.Restore is not null || state.HistoryReturn is not null || state.InspectingMoney ||
                state.Purpose != LedgerPurpose.Character || state.Dashboard is not { } dashboard ||
                state.Character != saved.Session.Character || !string.Equals(state.Path, saved.Path, StringComparison.OrdinalIgnoreCase)) return false;
            if (!rangeChanged && state.LiveSession == saved.Session.Id && saved.Storage.LastCommit <= dashboard.Fence &&
                saved.Storage.CleanShutdown == dashboard.CleanShutdown) return false;
            var now = timeProvider.GetTimestamp();
            // A new session, a normal stop or a new day should not wait behind a slow read.
            var wait = LiveRefreshInterval(rangeChanged || state.LiveSession != saved.Session.Id ||
                saved.Storage.CleanShutdown != dashboard.CleanShutdown ? TimeSpan.Zero : viewReadTime);
            if (lastLiveRefresh is { } previous && timeProvider.GetElapsedTime(previous, now) < wait) return false;
            lastLiveRefresh = now;
            Start(async (s, token) =>
            {
                var next = (await LoadAsync(s, token).ConfigureAwait(false)) with { LiveSession = saved.Session.Id };
                return withChart ? await WithShownViewsAsync(next, s, token).ConfigureAwait(false) : next;
            });
            return true;
        }
    }

    // Publish the new totals and their chart together. The chart would otherwise
    // disappear and load again after every saved change.
    private async Task<LedgerBrowserState> WithMoneyTrendAsync(LedgerBrowserState s, StatisticsPeriod period, CancellationToken token)
    {
        if (s.MoneyFlow is not { } money) return s;
        var started = timeProvider.GetTimestamp();
        try
        {
            var next = s with { MoneyTrend = await Reader(s).MoneyTrendAsync(money.Range, period, timeProvider.LocalTimeZone,
                fence: money.Fence, dataset: money.Dataset, revision: money.Revision, cancellationToken: token).ConfigureAwait(false) };
            lock (gate) viewReadTime += timeProvider.GetElapsedTime(started);
            return next;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Keep the saved totals. The page requests the chart itself and shows its error.
            try { reportError?.Invoke(exception); } catch { }
            return s;
        }
    }

    public void SetDefaultMonths(int months)
    {
        if (months is < 1 or > HistoryRange.MaxDefaultMonths) throw new ArgumentOutOfRangeException(nameof(months));
        lock (gate) defaultMonths = months;
    }

    public void NextPage(bool startNewWindow = false) => Start(async (s, token) =>
    {
        if (s.Page?.Next is null || !startNewWindow && s.Rows.Length >= MaximumHistoryRows) return s;
        var page = await Reader(s).HistoryAsync(s.Filter, cursor: s.Page.Next, fence: s.Page.Fence,
            dataset: s.Page.Dataset, revision: s.Page.Revision, cancellationToken: token).ConfigureAwait(false);
        return s with { Page = page, Rows = startNewWindow ? page.Items : s.Rows.AddRange(page.Items), Detail = null,
            RawHistoryOffset = startNewWindow ? checked(s.RawHistoryOffset + s.Rows.Length) : s.RawHistoryOffset };
    });

    public void Expand(long commit) => Start(async (s, token) =>
    {
        var page = s.Page ?? throw new InvalidOperationException("Open saved history first.");
        var reader = Reader(s);
        var detail = await reader.DetailAsync(commit, token, page.Dataset, page.Revision, page.Fence).ConfigureAwait(false);
        var logs = CanInspectLogs(detail) ? await reader.CauseLogWindowAsync(commit, page.Fence, page.Dataset, page.Revision, token).ConfigureAwait(false) : null;
        return s with { Detail = detail, NearbyCauseLogs = logs };
    });

    private static bool CanInspectLogs(ObservationDetail detail) => LedgerReader.CanInspectCauseLogs(detail);

    public void SaveAnnotation(HistoryItem target, long expectedPrevious, UserClassification classification, string note) => Start(async (s, token) =>
    {
        var dashboard = s.Dashboard ?? throw new InvalidOperationException("Open a saved database first.");
        var receipt = await saveAnnotation(Reader(s), new(Guid.NewGuid(), dashboard.Dataset, dashboard.Revision, target,
            expectedPrevious, classification, note, timeProvider.GetUtcNow()), token).ConfigureAwait(false);
        if (!receipt.Applied) throw new InvalidOperationException(receipt.Error);
        // A committed edit remains stored even if this UI generation is cancelled/replaced.
        var updated = await LoadAsync(s, CancellationToken.None).ConfigureAwait(false);
        return updated with { Detail = await Reader(updated).DetailAsync(target.Commit, dataset: dashboard.Dataset,
            revision: dashboard.Revision, fence: updated.Dashboard!.Fence).ConfigureAwait(false) };
    });

    public void NextActivities(bool startNewWindow = false) => Start(async (s, token) =>
    {
        if (s.ActivitiesPage?.Next is null || !startNewWindow && s.Activities.Length >= MaximumHistoryRows) return s;
        var page = await Reader(s).ActivitiesAsync(s.Filter, cursor: s.ActivitiesPage.Next, fence: s.ActivitiesPage.Fence,
            dataset: s.ActivitiesPage.Dataset, revision: s.ActivitiesPage.Revision, cancellationToken: token).ConfigureAwait(false);
        return s with { ActivitiesPage = page, Activities = startNewWindow ? page.Items : s.Activities.AddRange(page.Items), ActivityDetail = startNewWindow ? null : s.ActivityDetail,
            ActivityHistoryOffset = startNewWindow ? checked(s.ActivityHistoryOffset + s.Activities.Length) : s.ActivityHistoryOffset };
    });

    /// <summary>Return to the first 200 in the same frozen snapshot; no OFFSET or retained row cache.</summary>
    public void FirstHistoryPage(bool rawHistory) => Start(async (s, token) =>
    {
        if (rawHistory && s.Page is { } raw)
        {
            var page = await Reader(s).HistoryAsync(s.Filter, fence: raw.Fence, dataset: raw.Dataset, revision: raw.Revision, cancellationToken: token).ConfigureAwait(false);
            return s with { Page = page, Rows = page.Items, Detail = null, RawHistoryOffset = 0 };
        }
        if (!rawHistory && s.ActivitiesPage is { } grouped)
        {
            var page = await Reader(s).ActivitiesAsync(s.Filter, fence: grouped.Fence, dataset: grouped.Dataset, revision: grouped.Revision, cancellationToken: token).ConfigureAwait(false);
            return s with { ActivitiesPage = page, Activities = page.Items, ActivityDetail = null, ActivityHistoryOffset = 0 };
        }
        return s;
    });

    public void ExpandActivity(long root) => Start(async (s, token) =>
    {
        if (s.ActivitiesPage is not { } page) return s;
        var reader = Reader(s);
        var detail = await reader.ActivityDetailAsync(root, page.Fence, page.Dataset, page.Revision, token).ConfigureAwait(false);
        var original = detail.Records.FirstOrDefault(record => record.Item.Commit == root);
        var logs = original is not null && CanInspectLogs(original)
            ? await reader.CauseLogWindowAsync(root, page.Fence, page.Dataset, page.Revision, token).ConfigureAwait(false) : null;
        return s with { ActivityDetail = detail, NearbyCauseLogs = logs };
    });

    public void Export(string destination) => Start(async (s, token) =>
    {
        var page = s.Page ?? throw new InvalidOperationException("Load saved history first.");
        var currentGeneration = Volatile.Read(ref generation);
        var progress = new InlineProgress<StatisticsExportProgress>(p =>
        { lock (gate) if (!token.IsCancellationRequested && generation == currentGeneration) state = state with { CsvProgress = p }; });
        var count = await LedgerDataManagement.ExportCsvAsync(Reader(s), s.Filter, page, destination, progress, token).ConfigureAwait(false);
        return s with { CsvProgress = null, Result = $"CSV: {count} → {destination}", Artifact = new(DataArtifactKind.Csv, System.IO.Path.GetFullPath(destination), timeProvider.GetUtcNow(), page.Dataset) };
    });

    public void ExportActivities(string destination) => Start(async (s, token) =>
    {
        var page = s.ActivitiesPage ?? throw new InvalidOperationException("Load grouped history first.");
        var currentGeneration = Volatile.Read(ref generation);
        var progress = new InlineProgress<StatisticsExportProgress>(p =>
        { lock (gate) if (!token.IsCancellationRequested && generation == currentGeneration) state = state with { CsvProgress = p }; });
        var count = await LedgerDataManagement.ExportActivitiesCsvAsync(Reader(s), s.Filter with { Largest = false }, page, destination, progress, token).ConfigureAwait(false);
        return s with { CsvProgress = null, Result = $"{count} · {destination}", Artifact = new(DataArtifactKind.Csv, System.IO.Path.GetFullPath(destination), timeProvider.GetUtcNow(), page.Dataset) };
    });

    public void ExportStatistics(string destination) => Start(async (s, token) =>
    {
        var page = s.Statistics ?? throw new InvalidOperationException("Load statistics first.");
        var currentGeneration = Volatile.Read(ref generation);
        var progress = new InlineProgress<StatisticsExportProgress>(p =>
        { lock (gate) if (!token.IsCancellationRequested && generation == currentGeneration) state = state with { CsvProgress = p }; });
        var count = await LedgerDataManagement.ExportStatisticsCsvAsync(Reader(s), s.Filter, page, destination, progress, token).ConfigureAwait(false);
        return s with { CsvProgress = null, Result = $"{count} · {destination}", Artifact = new(DataArtifactKind.Csv, System.IO.Path.GetFullPath(destination), timeProvider.GetUtcNow(), page.Dataset) };
    });

    public void ExportQuantityStatistics(string destination) => Start(async (s, token) =>
    {
        var page = s.QuantityStatistics ?? throw new InvalidOperationException("Load quantity statistics first.");
        var currentGeneration = Volatile.Read(ref generation);
        var progress = new InlineProgress<StatisticsExportProgress>(p =>
        { lock (gate) if (!token.IsCancellationRequested && generation == currentGeneration) state = state with { CsvProgress = p }; });
        var count = await LedgerDataManagement.ExportQuantityStatisticsCsvAsync(Reader(s), s.Filter, page, destination, progress, token).ConfigureAwait(false);
        return s with { CsvProgress = null, Result = $"{count} · {destination}", Artifact = new(DataArtifactKind.Csv, System.IO.Path.GetFullPath(destination), timeProvider.GetUtcNow(), page.Dataset) };
    });

    public void ExportHistoricalBalances(string destination) => StartBalanceExport(destination, false);

    private void StartBalanceExport(string destination, bool wallet) => Start(async (s, token) =>
    {
        var page = (wallet ? s.WalletBalances : s.HistoricalBalances) ?? throw new InvalidOperationException("Load historical balances first.");
        var currentGeneration = Volatile.Read(ref generation);
        var progress = new InlineProgress<StatisticsExportProgress>(p =>
        { lock (gate) if (!token.IsCancellationRequested && generation == currentGeneration) state = state with { CsvProgress = p }; });
        var count = await LedgerDataManagement.ExportHistoricalBalancesCsvAsync(Reader(s), page, destination, progress, token).ConfigureAwait(false);
        return s with { CsvProgress = null, Result = $"{count} · {destination}", Artifact = new(DataArtifactKind.Csv, System.IO.Path.GetFullPath(destination), timeProvider.GetUtcNow(), page.Dataset) };
    });

    public void Backup(string destination, string? preferencesJson = null) => Start(async (s, token) =>
    {
        // This progress callback only updates managed browser state and never touches ImGui/game services.
        var currentGeneration = Volatile.Read(ref generation);
        var progress = new InlineProgress<BackupProgress>(p =>
        { lock (gate) if (!token.IsCancellationRequested && generation == currentGeneration) state = state with { BackupProgress = p }; });
        var result = await LedgerDataManagement.BackupAsync(Reader(s), destination, progress, preferencesJson, token).ConfigureAwait(false);
        return s with { Result = $"{result.Directory} · commit {result.Manifest.LastCommit}", BackupProgress = null, Artifact = new(DataArtifactKind.Backup, result.Directory, timeProvider.GetUtcNow(), result.Manifest.Dataset) };
    });

    public void LoadBackups(string root) => Start(async (s, token) => s with
    {
        Backups = await BackupCatalog.ListAsync(root, Reader(s), s.Dashboard?.Dataset ?? throw new InvalidOperationException("Open a saved database first."), token).ConfigureAwait(false),
    });

    public void LoadStoredLedgers(string configRoot) => Start(async (s, token) => s with
    { StoredLedgers = await StoredLedgerCatalog.ListAsync(configRoot, token).ConfigureAwait(false) }, needsExistingSnapshot: false);

    public void ClearRestorePreview()
    {
        lock (gate)
        {
            restoreVersion++;
            state = state with { Restore = null };
            if (restoreOperation)
            {
                cancellation?.Cancel();
                if (!restoreApplication)
                {
                    generation++;
                    state = state with { Busy = false, BackupProgress = null, CsvProgress = null };
                }
            }
        }
    }

    /// <summary>Managed selection binding only. The final backup validation, current-data fence
    /// and closed-writer lease remain authoritative in RestoreClosedAsync.</summary>
    public bool CanRestoreFrom(string directory)
    {
        lock (gate) return !stopped && !state.Busy && state.Error is null && state.Restore is { } preview && SamePath(preview.BackupDirectory, directory);
    }

    public void PreviewRestore(string directory)
    {
        ClearRestorePreview();
        Start(async (s, token) => s with { Restore = await LedgerDataManagement.PreviewRestoreAsync(Reader(s), directory, token).ConfigureAwait(false) }, isRestoreOperation: true);
    }

    public void Restore(string? expectedBackupDirectory = null) => Start(async (s, token) =>
    {
        if (s.Restore is null) return s;
        if (expectedBackupDirectory is not null && !SamePath(s.Restore.BackupDirectory, expectedBackupDirectory))
            throw new InvalidOperationException("Selected backup does not match the validated preview. Preview it again.");
        var result = await restoreClosed(Reader(s), s.Restore, token).ConfigureAwait(false);
        lock (gate) dataEpoch++;
        return s with { Restore = null, Result = $"{result.PreservedOriginal} · commit {result.RestoredCommit}", Artifact = new(DataArtifactKind.PreservedOriginal, result.PreservedOriginal, timeProvider.GetUtcNow(), s.Restore.Dataset) };
    }, isRestoreOperation: true, isRestoreApplication: true);

    private static bool SamePath(string a, string b)
    {
        try
        {
            return System.IO.Path.IsPathFullyQualified(a) && System.IO.Path.IsPathFullyQualified(b) &&
                string.Equals(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(a)),
                    System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException) { return false; }
    }

    private static LedgerReader Reader(LedgerBrowserState s) => s.Path is null
        ? throw new InvalidOperationException("Open a saved database first.") : new(s.Path, s.Character, s.Purpose);

    private async Task<LedgerBrowserState> LoadAsync(LedgerBrowserState s, CancellationToken token, bool resetDataActions = false)
    {
        if (s.UsesDefaultPeriod)
        {
            int months;
            lock (gate) months = defaultMonths;
            s = s with { Filter = s.Filter with { Range = HistoryRange.RecentMonths(timeProvider.GetLocalNow(), months) } };
        }
        else if (s.MoneyPeriod is { } period && MoneyPeriods.Follows(period))
        {
            int months; lock (gate) months = defaultMonths;
            var login = SessionStart(s);
            // The name of the period always says what is shown.
            if (period == MoneyPeriodPreset.ThisSession && login is null) s = s with { MoneyPeriod = period = MoneyPeriodPreset.Today };
            s = s with { Filter = s.Filter with { Range = MoneyPeriods.Range(period, timeProvider.GetUtcNow(), timeProvider.LocalTimeZone, months, login) } };
        }
        if (s.Path is null) return s;
        var reader = Reader(s);
        var started = timeProvider.GetTimestamp();
        s = s with { Filter = await WithNamedAssetsAsync(s, reader, token).ConfigureAwait(false) };
        var dashboard = await reader.DashboardAsync(s.Filter, token).ConfigureAwait(false);
        var loaded = await PrepareViewAsync(s, reader, dashboard, token, resetDataActions).ConfigureAwait(false);
        lock (gate) viewReadTime = timeProvider.GetElapsedTime(started);
        return loaded;
    }

    private async Task<LedgerBrowserState> PrepareViewAsync(LedgerBrowserState s, LedgerReader reader,
        DashboardSnapshot dashboard, CancellationToken token, bool resetDataActions = false, MoneyFlowSnapshot? reuse = null)
    {
        var page = await reader.HistoryAsync(s.Filter, fence: dashboard.Fence, dataset: dashboard.Dataset, revision: dashboard.Revision, cancellationToken: token).ConfigureAwait(false);
        ActivityPage? activities = null;
        ImmutableArray<AssetHoldingTotal> totals = [];
        CharacterCaptureScopeSnapshot? scope = null;
        string? viewError = null;
        MoneyFlowSnapshot? money = null;
        try
        {
            money = reuse ?? await reader.MoneyFlowAsync(s.Filter.Range, dashboard.Fence, dashboard.Dataset,
                dashboard.Revision, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { viewError = exception.Message; try { reportError?.Invoke(exception); } catch { } }
        try
        {
            totals = LedgerViews.Holdings(dashboard);
            if (includeCaptureScope && s.Purpose == LedgerPurpose.Character)
                scope = CharacterCaptureScope.Build(s.Character, dashboard, s.Filter.Domain);
        }
        catch (Exception exception)
        { viewError = exception.Message; try { reportError?.Invoke(exception); } catch { } }
        try
        {
            activities = await reader.ActivitiesAsync(s.Filter, fence: dashboard.Fence, dataset: dashboard.Dataset,
                revision: dashboard.Revision, cancellationToken: token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A bounded derived view must not make raw history/export/backup inaccessible.
            viewError = viewError is null ? exception.Message : viewError + " · " + exception.Message;
            try { reportError?.Invoke(exception); } catch { }
        }
        var retainers = RetainerBook.Empty;
        if (s.Purpose == LedgerPurpose.Character)
            try { retainers = RetainerBookFile.Read(reader.DatabasePath); }
            catch (Exception exception) { try { reportError?.Invoke(exception); } catch { } }
        var bozja = BozjaNotes.Empty;
        if (s.Purpose == LedgerPurpose.Character)
            try { bozja = BozjaNotesFile.Read(reader.DatabasePath); }
            catch (Exception exception) { try { reportError?.Invoke(exception); } catch { } }
        var backups = !resetDataActions && s.Backups is { } catalog && catalog.Character == s.Character && catalog.Purpose == s.Purpose && catalog.Dataset == dashboard.Dataset &&
            SamePath(catalog.DatabasePath, reader.DatabasePath) ? catalog : null;
        var artifact = !resetDataActions && s.Artifact?.Dataset == dashboard.Dataset ? s.Artifact : null;
        return s with { Retainers = retainers, Bozja = bozja, Dashboard = dashboard, Page = page, Rows = page.Items, Detail = null, NearbyCauseLogs = null, OriginalLookup = null, Restore = null, Result = null, BackupProgress = null, CsvProgress = null,
            Backups = backups, Artifact = artifact, HistoryReturn = null,
            ActivitiesPage = activities, Activities = activities?.Items ?? [], ActivityDetail = null, AssetTotals = totals, ViewError = viewError, CaptureScope = scope, MoneyFlow = money,
            RawHistoryOffset = 0, ActivityHistoryOffset = 0, Statistics = null, UserAnnotations = null, QuantityStatistics = null, UserLinks = null, LinkDraft = null, AnnotationComparison = null, HistoricalBalances = null, AssetChanges = null, MoneyPlaces = null, BalanceOriginal = null, WalletBalances = null, WalletOriginal = null, PeriodComparison = null, UnresolvedReview = null, SourceReview = null, ReviewOriginal = null, FlowTrend = null, Equipment = null, MoneyTrend = null };
    }

    private void Start(Func<LedgerBrowserState, CancellationToken, Task<LedgerBrowserState>> action, bool isRestoreOperation = false,
        bool isRestoreApplication = false, bool needsExistingSnapshot = true)
    {
        lock (gate)
        {
            if (stopped) return;
            cancellation?.Cancel();
            var source = new CancellationTokenSource();
            cancellation = source;
            var version = ++generation;
            var previewVersion = restoreVersion;
            restoreOperation = isRestoreOperation;
            restoreApplication = isRestoreApplication;
            var snapshot = state;
            var snapshotDataEpoch = stateDataEpoch;
            state = state with { Busy = true, Error = null, Result = null, BackupProgress = null, CsvProgress = null };
            var previous = operation;
            operation = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    source.Token.ThrowIfCancellationRequested();
                    long currentDataEpoch;
                    lock (gate) currentDataEpoch = dataEpoch;
                    // An earlier committed restore can finish after its UI generation was replaced.
                    // Rebase jobs that depend on the old source. Independent source/list jobs
                    // discard its prepared views instead, so an unavailable old DB cannot block recovery.
                    if (snapshotDataEpoch != currentDataEpoch)
                    {
                        snapshot = needsExistingSnapshot && snapshot.Path is not null
                            ? await LoadAsync(snapshot, source.Token).ConfigureAwait(false)
                            : WithoutPreparedViews(snapshot);
                        snapshotDataEpoch = currentDataEpoch;
                    }
                    var updated = await action(snapshot, source.Token).ConfigureAwait(false);
                    string? completionWarning = null;
                    lock (gate) currentDataEpoch = dataEpoch;
                    if (updated.Path is not null && snapshotDataEpoch != currentDataEpoch)
                    {
                        var result = updated.Result; var artifact = updated.Artifact;
                        try { updated = await LoadAsync(updated, CancellationToken.None).ConfigureAwait(false); }
                        catch (Exception exception) when (exception is not OutOfMemoryException)
                        {
                            updated = WithoutPreparedViews(updated);
                            completionWarning = "Restore completed; view refresh failed: " + exception.Message;
                            try { reportError?.Invoke(exception); } catch { }
                        }
                        updated = updated with { Result = result, Artifact = artifact };
                        snapshotDataEpoch = currentDataEpoch;
                    }
                    lock (gate) if (generation == version)
                    {
                        state = updated with { Busy = false, Error = completionWarning, Restore = restoreVersion == previewVersion ? updated.Restore : null };
                        stateDataEpoch = snapshotDataEpoch;
                    }
                    else if (stateDataEpoch != dataEpoch) state = WithoutPreparedViews(state);
                }
                catch (OperationCanceledException)
                { lock (gate) if (generation == version) state = (stateDataEpoch == dataEpoch ? state : WithoutPreparedViews(state)) with { Busy = false, BackupProgress = null, CsvProgress = null }; }
                catch (Exception exception)
                {
                    lock (gate) if (generation == version) state = (stateDataEpoch == dataEpoch ? state : WithoutPreparedViews(state)) with { Busy = false, Error = exception.Message, BackupProgress = null, CsvProgress = null };
                    // Logging must not fault the job chain or prevent cleanup/retry.
                    try { reportError?.Invoke(exception); } catch { }
                }
                finally
                {
                    lock (gate) if (ReferenceEquals(cancellation, source)) { cancellation = null; restoreOperation = false; restoreApplication = false; }
                    source.Dispose();
                }
            });
        }
    }

    public void Cancel()
    {
        lock (gate)
        {
            cancellation?.Cancel();
            // The backend honors cancellation before replacement. After commitment, keep the
            // owned operation visible until its outcome and refreshed data can be published.
            if (restoreOperation && state.Busy) return;
            ++generation; state = state with { Busy = false, BackupProgress = null, CsvProgress = null };
        }
    }

    private static LedgerBrowserState WithoutPreparedViews(LedgerBrowserState s) => s with
    {
        Dashboard = null, Page = null, Rows = [], Detail = null, NearbyCauseLogs = null, OriginalLookup = null, Restore = null, MoneyFlow = null, MoneyTrend = null, HistoryReturn = null,
        ActivitiesPage = null, Activities = [], ActivityDetail = null, AssetTotals = [],
        ViewError = null, LiveSession = null, CaptureScope = null, RawHistoryOffset = 0, ActivityHistoryOffset = 0, Statistics = null, UserAnnotations = null, CsvProgress = null, QuantityStatistics = null, UserLinks = null, LinkDraft = null, AnnotationComparison = null, HistoricalBalances = null, AssetChanges = null, MoneyPlaces = null, BalanceOriginal = null, WalletBalances = null, WalletOriginal = null, PeriodComparison = null, UnresolvedReview = null, SourceReview = null, ReviewOriginal = null, FlowTrend = null, Equipment = null,
    };

    public async Task StopAsync()
    {
        Task pending;
        lock (gate) { stopped = true; cancellation?.Cancel(); ++generation; pending = operation; }
        await pending.ConfigureAwait(false);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    { public void Report(T value) => report(value); }
}
