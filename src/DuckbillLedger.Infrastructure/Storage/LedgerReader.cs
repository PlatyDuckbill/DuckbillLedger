using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

/// <summary>Short read-only transactions on at most two background jobs per reader. Pagination uses
/// a fixed dataset/commit fence and (observed UTC ticks, commit id), never OFFSET.</summary>
public sealed partial class LedgerReader(string path, CharacterKey character, LedgerPurpose purpose)
{
    private readonly SemaphoreSlim readers = new(2, 2);
    public string DatabasePath { get; } = Path.GetFullPath(path);
    public CharacterKey Character { get; } = character.IsValid ? character : throw new ArgumentException("Valid character required.");
    public LedgerPurpose Purpose { get; } = purpose;

    internal async Task<T> ReadAsync<T>(Func<SqliteConnection, T> read, CancellationToken cancellationToken, bool uri = false)
    {
        await readers.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var db = SqliteRuntime.Open(DatabasePath, true, uri: uri);
                using var registration = SqliteRuntime.ObserveCancellation(db, cancellationToken);
                // Interrupt can race just before a statement starts. The progress handler also
                // checks cancellation during long scans, so that race cannot leave a query running.
                try
                {
                    using var transaction = new SqliteUnitOfWork(db, true);
                    LedgerSchema.Validate(db, Character, Purpose);
                    var result = read(db);
                    cancellationToken.ThrowIfCancellationRequested();
                    transaction.Commit();
                    return result;
                }
                catch (SqliteException) when (cancellationToken.IsCancellationRequested)
                { throw new OperationCanceledException(cancellationToken); }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { readers.Release(); }
    }

    public Task<HistoryPage> HistoryAsync(HistoryFilter filter, int pageSize = 200, HistoryCursor? cursor = null,
        long? fence = null, Guid? dataset = null, Guid? revision = null, CancellationToken cancellationToken = default)
    {
        ValidateFilter(filter);
        if (pageSize is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(pageSize));
        return ReadAsync(db =>
        {
            var actualDataset = LedgerSchema.Validate(db, Character, Purpose);
            if (dataset is not null && dataset != actualDataset) throw new InvalidOperationException("Dataset changed; refresh the query.");
            if (revision is not null && revision != Revision(db)) throw new InvalidOperationException("Database was restored/replaced; refresh the query.");
            var maximum = HistoryFence(db, fence);
            return Page(db, actualDataset, filter, pageSize, cursor, maximum);
        }, cancellationToken);
    }

    private static long HistoryFence(SqliteConnection db, long? requested)
    {
        var available = LedgerWriter.MaximumCommit(db);
        if (requested < 0 || requested > available) throw new ArgumentException("History fence is outside the saved ledger.");
        return requested ?? available;
    }

    internal static HistoryPage Page(SqliteConnection db, Guid dataset, HistoryFilter filter, int pageSize,
        HistoryCursor? cursor, long fence)
    {
        var (where, parameters) = Where(filter, fence, db);
        ApplyFilterCandidates(db, filter, fence, includeParents: false, ref where, parameters);
        if (cursor is not null)
        {
            where += " AND (o.observed<$lastAt OR (o.observed=$lastAt AND o.commit_id<$lastCommit))";
            parameters.Add(("$lastAt", cursor.ObservedTicks)); parameters.Add(("$lastCommit", cursor.Commit));
        }
        parameters.Add(("$limit", pageSize + 1));
        using var command = SqliteRuntime.Command(db, $"SELECT {Columns} FROM Observations o WHERE {where} ORDER BY o.observed DESC,o.commit_id DESC LIMIT $limit", parameters.ToArray());
        var rows = ImmutableArray.CreateBuilder<HistoryItem>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) rows.Add(Item(reader));
        var hasMore = rows.Count > pageSize;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        if (rows.Count > 0 && UnresolvedPageAmounts(db, filter, fence, rows.Select(r=>r.Commit)) is { } amounts)
            for (var i = 0; i < rows.Count; i++)
                if (amounts.TryGetValue(rows[i].Commit, out var value)) rows[i] = rows[i] with { UnresolvedAmount = value };
        if (rows.Count > 0 && SelectedMoneyByCommit(db,filter,fence,rows.Select(r=>r.Commit)) is { } selected)
            for (var i = 0; i < rows.Count; i++)
                if (selected.TryGetValue(rows[i].Commit,out var money)) rows[i] = rows[i] with { SelectedMoney = money };
        var last = rows.Count == 0 ? null : rows[^1];
        return new(dataset, Revision(db), fence, rows.ToImmutable(), hasMore && last is not null ? new(last.ObservedAt.UtcTicks, last.Commit) : null);
    }

    public Task<ObservationDetail> DetailAsync(long commit, CancellationToken cancellationToken = default,
        Guid? dataset = null, Guid? revision = null, long fence = long.MaxValue) => ReadAsync(db =>
    {
        if (dataset is not null && LedgerSchema.Validate(db, Character, Purpose) != dataset || revision is not null && Revision(db) != revision)
            throw new InvalidOperationException("Database changed since the row was loaded; refresh before opening details.");
        return DisplayOriginal(db, Detail(db, commit, fence), fence, cancellationToken);
    }, cancellationToken);

    internal static ObservationDetail Detail(SqliteConnection db, long commit, long fence = long.MaxValue)
    {
        if (commit > fence) throw new InvalidOperationException("Record is outside the saved query.");
        HistoryItem item;
        string? payload;
        string identity;
        long monotonic;
        using (var command = SqliteRuntime.Command(db, $"SELECT {Columns},o.payload,o.stable_id,o.monotonic FROM Observations o WHERE o.commit_id=$c", ("$c", commit)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new KeyNotFoundException("Observation not found.");
            item = Item(reader); payload = reader.IsDBNull(12) ? null : reader.GetString(12);
            identity = reader.GetString(13);
            monotonic = reader.GetInt64(14);
        }
        var decisions = new Dictionary<long,(string Domain,string Reason)>();
        var texts = ImmutableArray.CreateBuilder<string>();
        using (var command = SqliteRuntime.Command(db, "SELECT ordinal,domain,message FROM Decisions WHERE commit_id=$c ORDER BY ordinal", ("$c", commit)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var domain = reader.GetString(1);
                var message = reader.GetString(2);
                texts.Add(domain + ": " + message);
                decisions.Add(reader.GetInt64(0), (domain,message));
            }
        }
        var detail = new ObservationDetail(item, null, texts.ToImmutable(), [], LedgerAnnotations.History(db, commit, fence));
        var result = WithOriginalEvidence(db, detail, payload, decisions);
        return result.Original is { } capture && item.Id.ToString() == identity &&
            capture.MonotonicTicks == monotonic && capture.Evidence == item.Evidence
            ? result with { OriginalIdentityMatches = true } : result;
    }

    public Task<DashboardSnapshot> DashboardAsync(HistoryFilter filter, CancellationToken cancellationToken = default)
        => DashboardCoreAsync(filter, null, null, null, cancellationToken);

    public Task<DashboardSnapshot> DashboardAtAsync(HistoryFilter filter, long fence, Guid dataset, Guid revision,
        CancellationToken cancellationToken = default) => DashboardCoreAsync(filter, fence, dataset, revision, cancellationToken);

    private Task<DashboardSnapshot> DashboardCoreAsync(HistoryFilter filter, long? requestedFence, Guid? expectedDataset,
        Guid? expectedRevision, CancellationToken cancellationToken)
    {
        ValidateFilter(filter);
        if (requestedFence < 0) throw new ArgumentException("Invalid dashboard fence.");
        return ReadAsync(db =>
        {
            var dataset = LedgerSchema.Validate(db, Character, Purpose);
            var revision = Revision(db); var maximum = LedgerWriter.MaximumCommit(db);
            if (expectedDataset is not null && dataset != expectedDataset || expectedRevision is not null && revision != expectedRevision || requestedFence > maximum)
                throw new InvalidOperationException("Dashboard snapshot changed; refresh the query.");
            var fence = requestedFence ?? maximum;
            var recent = Page(db, dataset, filter, 10, null, fence).Items;
            var holdings = ImmutableArray.CreateBuilder<Holding>();
            var coverage = ImmutableArray.CreateBuilder<CoverageItem>();
            var values = new List<(string, object?)> { ("$holdingFence", fence) };
            var holdingsWhere = "h.last_commit<=$holdingFence AND d.last_commit<=$holdingFence";
            if (filter.ItemId is not null) { holdingsWhere += " AND h.item_id=$item"; values.Add(("$item", (long)filter.ItemId)); }
            if (SelectedAsset(filter) is { } holdingAsset) { holdingsWhere += " AND h.asset=$filterAsset"; values.Add(("$filterAsset", LedgerKeys.Asset(holdingAsset))); }
            if (filter.Domain is not null) { holdingsWhere += " AND h.domain=$domain"; values.Add(("$domain", filter.Domain)); }
            if (WalletFilter(filter)) holdingsWhere += " AND h.currency=1";
            if (filter.AssetCurrency is { } selectedUnit) { holdingsWhere += " AND h.currency=$assetCurrency"; values.Add(("$assetCurrency", selectedUnit ? 1 : 0)); }
            if (filter.StatisticsFlow is { } unit) { holdingsWhere += " AND h.currency=$statUnit"; values.Add(("$statUnit", unit.IsCurrency ? 1 : 0)); }
            using (var command = SqliteRuntime.Command(db, $"""
                SELECT h.domain,h.asset,h.name,h.currency,h.quantity,h.observed,h.last_commit,d.coverage
                FROM Holdings h JOIN Domains d ON d.domain=h.domain WHERE {holdingsWhere} ORDER BY h.domain,h.asset LIMIT 16385
                """, values.ToArray()))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) holdings.Add(new(LedgerKeys.ParseDomain(reader.GetString(0)), LedgerKeys.ParseAsset(reader.GetString(1)),
                    reader.GetString(2), reader.GetInt32(3) != 0, reader.GetInt64(4), At(reader.GetInt64(5)), reader.GetInt64(6), (DomainCoverage)reader.GetInt32(7)));
            if (holdings.Count > 16384) throw new InvalidDataException("Holding display limit exceeded; use an item or location filter.");
            using (var command = SqliteRuntime.Command(db, """
                SELECT domain,CASE WHEN last_commit>$coverageFence THEN 2 ELSE coverage END,
                    CASE WHEN last_commit>$coverageFence THEN 'current state newer than selected snapshot; refresh' ELSE reason END,
                    min(last_commit,$coverageFence)
                FROM Domains WHERE $d IS NULL OR domain=$d ORDER BY domain LIMIT 129
                """, ("$d", filter.Domain), ("$coverageFence", fence)))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) coverage.Add(new(LedgerKeys.ParseDomain(reader.GetString(0)), (DomainCoverage)reader.GetInt32(1), reader.GetString(2), reader.GetInt64(3)));
            if (coverage.Count > 128) throw new InvalidDataException("Domain display limit exceeded.");
            var (where, parameters) = Where(filter, fence, db);
            var flowWhere = where;
            if (filter.ItemId is not null) flowWhere += " AND f.item_id=$item";
            if (SelectedAsset(filter) is not null) flowWhere += " AND f.asset=$filterAsset";
            if (filter.Domain is not null) flowWhere += $" AND f.domain {WithSales}";
            if (filter.Cause is not null) flowWhere += " AND coalesce(json_extract(o.payload,'$.Flows['||f.ordinal||'].Cause'),0)" + CauseMatch(filter);
            if (filter.UnresolvedMoneyOnly) flowWhere += $" AND {MoneyUnresolvedSelection(db)}";
            flowWhere += WalletFlowSelection(filter, "f") + StatisticsLeg(filter, "f", "o") + AssetUnitLeg(filter, "f");
            var totals = ImmutableArray.CreateBuilder<FlowTotal>();
            using (var command = SqliteRuntime.Command(db, $"""
                SELECT f.asset,max(f.name),f.currency,
                sum(CASE WHEN f.kind=0 THEN f.quantity ELSE 0 END),
                sum(CASE WHEN f.kind=1 THEN f.quantity ELSE 0 END),
                sum(CASE WHEN f.kind=3 AND f.outflow=0 THEN f.quantity ELSE 0 END),
                sum(CASE WHEN f.kind=3 AND f.outflow=1 THEN f.quantity ELSE 0 END)
                FROM Flows f JOIN Observations o ON o.commit_id=f.commit_id
                WHERE {flowWhere} AND f.verified=1 AND f.confidence=2 AND f.kind IN(0,1,3)
                GROUP BY f.asset,f.currency ORDER BY f.currency DESC,f.asset LIMIT 16385
                """, parameters.ToArray()))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) totals.Add(new(LedgerKeys.ParseAsset(reader.GetString(0)), reader.GetString(1), reader.GetInt32(2) != 0,
                    reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6)));
            if (totals.Count > 16384) throw new InvalidDataException("Totals display limit exceeded; narrow the filter.");
            // A linked interpretation supplements the original observation. Keep the original raw
            // flow in history, but do not count its UNKNOWN leg again as a separate unresolved change.
            var unconfirmed = SqliteRuntime.Long(db, $"""
                SELECT count(*) FROM Flows f JOIN Observations o ON o.commit_id=f.commit_id
                WHERE {flowWhere} AND (f.verified=0 OR f.confidence<>2) AND {MoneyUnreplacedFlow(db, "$causeFence")}
                """, parameters.Append(("$causeFence", (object?)fence)).ToArray());
            var unverified = SqliteRuntime.Long(db, $"SELECT count(*) FROM QuantityChanges q JOIN Observations o ON o.commit_id=q.commit_id WHERE {where} AND q.applied=0" +
                (filter.ItemId is not null ? " AND q.item_id=$item" : "") + (SelectedAsset(filter) is not null ? " AND q.asset=$filterAsset" : "") +
                (filter.Domain is not null ? " AND q.domain=$domain" : "") +
                (WalletFilter(filter) ? $" AND {OriginalQuantityUnit}=1" :
                    filter.AssetCurrency is not null ? $" AND {OriginalQuantityUnit}=$assetCurrency" : ""), parameters.ToArray());
            var savedTicks = SqliteRuntime.Long(db, "SELECT coalesce((SELECT committed FROM Observations WHERE commit_id<=$fence ORDER BY commit_id DESC LIMIT 1),0)", ("$fence", fence));
            var clean = SqliteRuntime.Long(db, "SELECT coalesce((SELECT clean FROM Sessions ORDER BY rowid DESC LIMIT 1),0)") != 0;
            return new DashboardSnapshot(dataset, revision, fence, recent, holdings.ToImmutable(), totals.ToImmutable(), coverage.ToImmutable(), unconfirmed, unverified,
                SqliteRuntime.Version, savedTicks == 0 ? null : At(savedTicks), clean);
        }, cancellationToken);
    }

    internal static void ValidateFilter(HistoryFilter filter)
    {
        if (!filter.Range.IsValid || filter.ItemId == 0 || filter.Domain is not null && !LedgerKeys.ParseDomain(filter.Domain).IsValid ||
            filter.ExactAsset is { } asset && (!asset.IsValid || filter.ItemId != asset.Id) ||
            filter.Confidence is not null && !Enum.IsDefined(filter.Confidence.Value) ||
            filter.Cause is not null && !Enum.IsDefined(filter.Cause.Value) ||
            filter.Group is { } group && (!MoneySourceGroups.All.Contains(group) || filter.Cause != MoneySourceGroups.Causes(group)[0] || filter.StatisticsFlow is not null) ||
            (filter.StatisticsFlow is not null || filter.QuantityRecordsOnly) && filter.ExactAsset is null ||
            filter.AssetCurrency is { } currency && (filter.ExactAsset is null || WalletFilter(filter) ||
                filter.StatisticsFlow is { } statistic && statistic.IsCurrency != currency) ||
            filter.StatisticsFlow is { } row && (!Enum.IsDefined(row.RecordedCause) ||
                filter.Cause is { } cause && row.RecordedCause != cause || WalletFilter(filter) && !row.IsCurrency) ||
            filter.MoneyScope is { } scope && (!Enum.IsDefined(scope) || filter.ExactAsset is null || filter.UnresolvedMoneyOnly ||
                (scope is MoneyHistoryScope.SourceWithEstimates or MoneyHistoryScope.ConfirmedSource) != filter.Cause.HasValue) ||
            filter.UnresolvedMoneyOnly && filter.Cause is not null || filter.Named is { IsValid: false } ||
            WalletFilter(filter) && (filter.ItemId != 1 || filter.ExactAsset is { } moneyAsset && moneyAsset != new AssetKey(AssetNamespace.Item, 1) || filter.Domain is null ||
                LedgerKeys.ParseDomain(filter.Domain) is not { Kind: "character", Container: 2000 }))
            throw new ArgumentException("Invalid history filter.");
    }

    internal static (string Where, List<(string, object?)> Parameters) Where(HistoryFilter filter, long fence, SqliteConnection db,
        bool calendarBounded = false)
    {
        var (where, parameters) = ObservationBounds(filter, fence, calendarBounded);
        ApplyLegFilter(filter, ref where, parameters);
        ApplyStatisticsSelection(db, filter, ref where, parameters);
        ApplyCauseFilter(db, filter, ref where, parameters);
        ApplyUnresolvedMoneyFilter(db, filter, ref where, parameters);
        ApplyNames(filter, ref where, parameters);
        return (where, parameters);
    }

    private static (string Where, List<(string, object?)> Parameters) ObservationBounds(HistoryFilter filter,
        long fence, bool calendarBounded)
    {
        var parameters = new List<(string, object?)> { ("$from", filter.Range.FromUtc.UtcTicks), ("$to", filter.Range.ToUtc.UtcTicks), ("$fence", fence) };
        // Calendar joins already clip every interval to the requested range. A
        // second pair of inequalities lets SQLite seek the entire range once
        // *per bucket*. Keep from/to parameters for linked-evidence subqueries.
        var where = calendarBounded ? "o.commit_id <= $fence" :
            "o.observed >= $from AND o.observed < $to AND o.commit_id <= $fence";
        if (filter.Confidence is not null) { where += " AND o.confidence=$confidence"; parameters.Add(("$confidence", (int)filter.Confidence)); }
        if (filter.GapsOnly) where += " AND o.has_gap=1";
        return (where, parameters);
    }

    internal static void ApplyUnresolvedMoneyFilter(SqliteConnection db, HistoryFilter filter, ref string where, List<(string, object?)> parameters)
    {
        if (!filter.UnresolvedMoneyOnly) return;
        parameters.Add(("$unresolvedMoneyDomain", filter.Domain));
        parameters.Add(("$unresolvedMoneyAsset", LedgerKeys.Asset(new(AssetNamespace.Item, 1))));
        where += $"""
             AND EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=o.commit_id
                AND f.domain=$unresolvedMoneyDomain AND f.asset=$unresolvedMoneyAsset AND {MoneyUnresolvedSelection(db)})
            """;
    }

    // A group matches any of its members. The members are fixed numbers of this program, never user text.
    private static bool OneDirection(HistoryFilter filter) => filter.MoneyScope is MoneyHistoryScope.Income or MoneyHistoryScope.Expense;
    private static string CauseMatch(HistoryFilter filter) => filter.Group is { } group
        ? " IN(" + string.Join(',', MoneySourceGroups.Causes(group).Select(cause => ((int)cause).ToString(System.Globalization.CultureInfo.InvariantCulture))) + ")" : "=$cause";

    // Raw quantity parents and their accepted interpretations can match an automatic
    // cause. Manual links/annotations and temporal proximity never supply a cause.
    internal static void ApplyCauseFilter(SqliteConnection db, HistoryFilter filter, ref string where, List<(string, object?)> parameters)
    {
        if (filter.Cause is null && !OneDirection(filter)) return;
        parameters.Add(("$cause", (int?)filter.Cause));
        parameters.Add(("$causeItem", filter.ItemId is { } id ? (long)id : null));
        parameters.Add(("$causeDomain", filter.Domain));
        parameters.Add(("$causeAsset", filter.ExactAsset is { } asset ? LedgerKeys.Asset(asset) : null));
        var selection = "cf.verified=1" + (filter.Cause is null ? "" : " AND coalesce(json_extract(ce.payload,'$.Flows['||cf.ordinal||'].Cause'),0)" + CauseMatch(filter)) + """

                AND ($causeItem IS NULL OR cf.item_id=$causeItem) AND ($causeDomain IS NULL OR cf.domain IN($causeDomain,'personal'||substr($causeDomain,10)))
                AND ($causeAsset IS NULL OR cf.asset=$causeAsset)
            """ + WalletFlowSelection(filter, "cf") + AssetUnitLeg(filter, "cf");
        var index = HasActivityIndexes(db, false) ? "INDEXED BY ix_cause_parent" : "";
        // Split direct and derived branches. An OR inside one flow scan otherwise visits
        // every historical item leg for every candidate observation. Both branches now seek
        // by commit/parent; legacy read-only databases retain the unindexed fallback.
        where += $"""
             AND (EXISTS(SELECT 1 FROM Flows cf JOIN Observations ce ON ce.commit_id=cf.commit_id
                WHERE cf.commit_id=o.commit_id AND {selection})
             OR EXISTS(SELECT 1 FROM Observations ce {index}
                WHERE ce.source='character-causes/v1' AND ce.commit_id<=$fence
                    AND json_extract(ce.payload,'$.Flows[0].QuantityObservation')=+o.stable_id
                    AND EXISTS(SELECT 1 FROM Flows cf WHERE cf.commit_id=ce.commit_id AND {selection})))
            """;
    }

    internal const string Columns = "o.commit_id,o.session,o.source,o.sequence,o.observed,o.kind,o.evidence,o.confidence,o.quantity_count,o.flow_count,o.has_gap,o.occurred";
    internal static Guid Revision(SqliteConnection db) => Guid.Parse(SqliteRuntime.String(db, "SELECT revision FROM Metadata WHERE id=1"));
    internal static DateTimeOffset At(long ticks) => new(ticks, TimeSpan.Zero);
    private static HistoryItem Item(SqliteDataReader r) => new(r.GetInt64(0), new(Guid.Parse(r.GetString(1)), r.GetString(2), r.GetInt64(3)),
        At(r.GetInt64(4)), r.GetString(5), r.GetString(6), (Confidence)r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10) != 0);
}
