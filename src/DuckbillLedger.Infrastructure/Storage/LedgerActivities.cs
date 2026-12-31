using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    // Only persisted, fully verified, explicit parent links form a display group. No time/amount inference.
    private const string ActivityLinks = """
        SELECT d.commit_id derived_commit,p.commit_id parent_commit,l.commit_id log_commit,d.confidence
        FROM Observations d
        JOIN Observations p ON p.stable_id=json_extract(d.payload,'$.Flows[0].QuantityObservation')
        JOIN Observations l ON l.stable_id IN(json_extract(d.payload,'$.Flows[0].CauseObservation'),
            json_extract(d.payload,'$.Flows[1].CauseObservation'),json_extract(d.payload,'$.Flows[2].CauseObservation'),
            json_extract(d.payload,'$.Flows[3].CauseObservation'))
        WHERE d.source='character-causes/v1' AND p.source IN('character-current-view/v1','character-keyitems-view/v1','character-armoury-view/v1','character-currency-view/v1')
        AND l.source='character-cause/log/v1' AND p.session=d.session AND l.session=d.session
        AND d.commit_id<=$fence AND p.commit_id<d.commit_id AND l.commit_id<d.commit_id
        AND d.has_gap=0 AND d.flow_count>0
        AND EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=d.commit_id)
        AND NOT EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=d.commit_id AND f.verified<>1)
        """;
    private const string ActivityRoot = """
        CASE o.source
        WHEN 'character-causes/v1' THEN NOT EXISTS(SELECT 1 FROM links x WHERE x.derived_commit=o.commit_id)
        WHEN 'character-cause/log/v1' THEN NOT EXISTS(SELECT 1 FROM links x WHERE x.log_commit=o.commit_id)
        ELSE 1 END
        """;
    private const string ActivityConfidence = "coalesce((SELECT min(x.confidence) FROM links x WHERE x.parent_commit=o.commit_id),o.confidence)";

    private static string LinksCte(SqliteConnection db)
    {
        // Materialize once: SQLite otherwise repeats the verified-link joins for each candidate
        // row, including logs that will be hidden. Temporary indexes serve all page predicates.
        // This is read-only and also works on older DBs without the optional expression indexes.
        return $"WITH links AS MATERIALIZED ({ActivityLinks})";
    }

    // Writer initialization adds optional expression indexes. Read-only legacy databases retain
    // the materialized fallback; never create indexes or alter a database just to browse it.
    private static bool HasActivityIndexes(SqliteConnection db, bool requireLog) => SqliteRuntime.Long(db,
        requireLog ? "SELECT count(*) FROM sqlite_master WHERE type='index' AND name IN('ix_cause_parent','ix_cause_log','ix_cause_log1','ix_cause_log2','ix_cause_log3')"
            : "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='ix_cause_parent'") == (requireLog ? 5 : 1);

    internal static (string Cte, string Root, string Confidence, string RelatedFlows) ActivityQuery(SqliteConnection db)
    {
        if (!HasActivityIndexes(db, true)) return (LinksCte(db), ActivityRoot, ActivityConfidence, "SELECT * FROM links x WHERE x.parent_commit=o.commit_id");
        // Unary + preserves the stable-ID value while removing column affinity. The indexed
        // JSON expression has no affinity; without this SQLite scans even the forced index.
        var parent = $"{IndexedLinks("ix_cause_parent")} AND json_extract(d.payload,'$.Flows[0].QuantityObservation')=+o.stable_id";
        var log = $"{IndexedLinks("ix_cause_log")} AND json_extract(d.payload,'$.Flows[0].CauseObservation')=+o.stable_id";
        var log1 = $"{IndexedLinks("ix_cause_log1")} AND json_extract(d.payload,'$.Flows[1].CauseObservation')=+o.stable_id";
        var log2 = $"{IndexedLinks("ix_cause_log2")} AND json_extract(d.payload,'$.Flows[2].CauseObservation')=+o.stable_id";
        var log3 = $"{IndexedLinks("ix_cause_log3")} AND json_extract(d.payload,'$.Flows[3].CauseObservation')=+o.stable_id";
        var derived = $"{ActivityLinks} AND d.commit_id=o.commit_id";
        return ("", $"CASE o.source WHEN 'character-causes/v1' THEN NOT EXISTS({derived}) WHEN 'character-cause/log/v1' THEN NOT EXISTS({log}) AND NOT EXISTS({log1}) AND NOT EXISTS({log2}) AND NOT EXISTS({log3}) ELSE 1 END",
            $"coalesce((SELECT min(confidence) FROM ({parent})),o.confidence)", parent);
    }

    // For correlated lookups SQLite can prefer the commit fence over the selective expression
    // index, repeating an entire history scan per displayed row. Names are internal constants
    // and this path is selected only after checking the optional indexes in the read snapshot.
    private static string IndexedLinks(string index) => ActivityLinks.Replace("FROM Observations d", $"FROM Observations d INDEXED BY {index}", StringComparison.Ordinal);

    internal static string ActivityMembersSql(SqliteConnection db)
    {
        var links = HasActivityIndexes(db, false)
            ? $"WITH links AS MATERIALIZED ({IndexedLinks("ix_cause_parent")} AND json_extract(d.payload,'$.Flows[0].QuantityObservation') IN(SELECT +stable_id FROM Observations WHERE commit_id IN(SELECT value FROM json_each($roots))))"
            : LinksCte(db);
        return $"{links} SELECT parent_commit,derived_commit,log_commit FROM links WHERE parent_commit IN(SELECT value FROM json_each($roots)) ORDER BY derived_commit LIMIT 4097";
    }

    public Task<ActivityPage> ActivitiesAsync(HistoryFilter filter, int pageSize = 200, HistoryCursor? cursor = null,
        long? fence = null, Guid? dataset = null, Guid? revision = null, CancellationToken cancellationToken = default)
    {
        ValidateFilter(filter);
        if (pageSize is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(pageSize));
        if (filter.Largest && cursor is not null) throw new ArgumentException("The largest amounts have one page.");
        return ReadAsync(db =>
        {
            var actual = ValidateActivitySnapshot(db, dataset, revision);
            var maximum = HistoryFence(db, fence);
            var query = ActivityQuery(db);
            var values = new List<(string, object?)> { ("$from", filter.Range.FromUtc.UtcTicks), ("$to", filter.Range.ToUtc.UtcTicks), ("$fence", maximum), ("$limit", pageSize + 1) };
            var where = $"o.observed>=$from AND o.observed<$to AND o.commit_id<=$fence AND ({query.Root})";
            ApplyFilterCandidates(db, filter, maximum, includeParents: true, ref where, values);
            if (filter.Confidence is { } confidence) { where += $" AND {query.Confidence}=$confidence"; values.Add(("$confidence", (int)confidence)); }
            if (filter.GapsOnly) where += " AND o.has_gap=1";
            ApplyCauseFilter(db, filter, ref where, values);
            ApplyUnresolvedMoneyFilter(db, filter, ref where, values);
            ApplyLegFilter(filter, ref where, values, query.RelatedFlows);
            ApplyStatisticsSelection(db, filter, ref where, values);
            ApplyNames(filter, ref where, values);
            if (cursor is not null)
            { where += " AND (o.observed<$lastAt OR (o.observed=$lastAt AND o.commit_id<$lastCommit))"; values.Add(("$lastAt", cursor.ObservedTicks)); values.Add(("$lastCommit", cursor.Commit)); }
            var order = filter.Largest ? LargestFirst(db, filter, query.RelatedFlows, values) + "," : "";
            var roots = new List<HistoryItem>();
            using (var cmd = SqliteRuntime.Command(db, $"{query.Cte} SELECT {Columns} FROM Observations o WHERE {where} ORDER BY {order}o.observed DESC,o.commit_id DESC LIMIT $limit", values.ToArray()))
            using (var rows = cmd.ExecuteReader()) while (rows.Read()) roots.Add(Item(rows));
            var more = roots.Count > pageSize;
            if (more) roots.RemoveAt(roots.Count - 1);
            var summaries = ActivitySummaries(db, roots, maximum, filter);
            var last = roots.LastOrDefault();
            return new ActivityPage(actual, Revision(db), maximum, summaries,
                more && last is not null && !filter.Largest ? new(last.ObservedAt.UtcTicks, last.Commit) : null);
        }, cancellationToken);
    }

    // The amount that the row shows: the selected sources, the unexplained part, or the whole change of the wallet.
    private static string LargestFirst(SqliteConnection db, HistoryFilter filter, string relatedFlows, List<(string Name, object? Value)> values)
    {
        void Add(string name, object? value) { if (!values.Any(item => item.Name == name)) values.Add((name, value)); }
        var gil = LedgerKeys.Asset(new(AssetNamespace.Item, 1));
        if (filter.MoneyScope is not (null or MoneyHistoryScope.WalletEvidence))
        {
            Add("$domain", filter.Domain); Add("$filterAsset", gil); Add("$cause", (int?)filter.Cause);
            return $"""
                (SELECT sum(f.quantity) FROM Flows f JOIN Observations leg ON leg.commit_id=f.commit_id
                    WHERE f.commit_id IN(SELECT o.commit_id UNION ALL SELECT x.derived_commit FROM ({relatedFlows}) x)
                        AND {SelectedMoneyLeg(filter).Replace("o.payload", "leg.payload", StringComparison.Ordinal)}) DESC
                """;
        }
        if (filter.UnresolvedMoneyOnly)
            return $"(SELECT sum(f.quantity) FROM Flows f WHERE f.commit_id=o.commit_id AND f.domain=$unresolvedMoneyDomain AND f.asset=$unresolvedMoneyAsset AND {MoneyUnresolvedSelection(db)}) DESC";
        Add("$gil", gil);
        return "(SELECT abs(sum(q.after_qty-q.before_qty)) FROM QuantityChanges q WHERE q.commit_id=o.commit_id AND q.item_id=1 AND q.asset=$gil AND q.applied=1) DESC";
    }

    public Task<ActivityDetail> ActivityDetailAsync(long rootCommit, long fence, Guid dataset, Guid revision,
        CancellationToken cancellationToken = default) => ReadAsync(db =>
    {
        ValidateActivitySnapshot(db, dataset, revision);
        var members = ActivityMembers(db, [rootCommit], fence);
        var query = ActivityQuery(db);
        using var check = SqliteRuntime.Command(db, $"{query.Cte} SELECT count(*) FROM Observations o WHERE o.commit_id=$root AND o.commit_id<=$fence AND ({query.Root})", ("$root", rootCommit), ("$fence", fence));
        if (Convert.ToInt64(check.ExecuteScalar()) != 1) throw new InvalidOperationException("Activity is no longer a root in this snapshot; refresh the view.");
        var records = members[rootCommit].Select(commit => Detail(db, commit, fence)).ToImmutableArray();
        return new ActivityDetail(rootCommit, fence, DisplayGroup(records));
    }, cancellationToken);

    private Guid ValidateActivitySnapshot(SqliteConnection db, Guid? dataset, Guid? revision)
    {
        var actual = LedgerSchema.Validate(db, Character, Purpose);
        if (dataset is not null && dataset != actual || revision is not null && revision != Revision(db))
            throw new InvalidOperationException("Database changed; refresh the activity view.");
        return actual;
    }

    private static Dictionary<long, List<long>> ActivityMembers(SqliteConnection db, IReadOnlyList<long> roots, long fence)
    {
        var members = roots.ToDictionary(r => r, r => new List<long> { r });
        using var cmd = SqliteRuntime.Command(db, ActivityMembersSql(db), ("$roots", JsonSerializer.Serialize(roots)), ("$fence", fence));
        using var rows = cmd.ExecuteReader();
        var count = 0;
        while (rows.Read())
        {
            if (++count > 4096) throw new InvalidDataException("Activity evidence limit exceeded; use the raw history view.");
            var list = members[rows.GetInt64(0)];
            foreach (var commit in new[] { rows.GetInt64(1), rows.GetInt64(2) }) if (!list.Contains(commit)) list.Add(commit);
            if (list.Count > 128) throw new InvalidDataException("Activity evidence limit exceeded; use the raw history view.");
        }
        return members;
    }

    private static ImmutableArray<LedgerActivity> ActivitySummaries(SqliteConnection db, IReadOnlyList<HistoryItem> roots, long fence, HistoryFilter filter)
    {
        if (roots.Count == 0) return [];
        var members = ActivityMembers(db, roots.Select(r => r.Commit).ToArray(), fence);
        var rootJson = JsonSerializer.Serialize(roots.Select(r => r.Commit));
        var unresolved = UnresolvedPageAmounts(db, filter, fence, roots.Select(r=>r.Commit));
        var amounts = roots.ToDictionary(r => r.Commit, _ => new Dictionary<AssetKey, List<ActivityAmount>>());
        var observations = roots.ToDictionary(r => r.Commit, _ => QuantityObservationKind.None);
        // Aggregate quantities on the query worker; never deserialize large observation payloads in Draw.
        using (var cmd = SqliteRuntime.Command(db, $"""
            WITH parents AS MATERIALIZED (
                SELECT commit_id,payload,kind FROM Observations WHERE commit_id IN(SELECT value FROM json_each($roots))
            ), {OriginalQuantityLabelsCte}, observation_types AS (
                SELECT p.commit_id,CASE
                    WHEN count(u.commit_id)=0 THEN CASE WHEN p.kind='Baseline' THEN {(int)QuantityObservationKind.Unknown} ELSE {(int)QuantityObservationKind.None} END
                    WHEN sum(CASE WHEN json_type(u.content,'$.IsBaseline') IN('true','false') THEN 0 ELSE 1 END)>0 THEN {(int)QuantityObservationKind.Unknown}
                    WHEN min(json_extract(u.content,'$.IsBaseline'))=1 THEN {(int)QuantityObservationKind.Baseline}
                    WHEN max(json_extract(u.content,'$.IsBaseline'))=0 THEN {(int)QuantityObservationKind.Change}
                    ELSE {(int)QuantityObservationKind.Mixed} END observation_kind
                FROM parents p LEFT JOIN updates u ON u.commit_id=p.commit_id GROUP BY p.commit_id
            )
            SELECT q.commit_id,q.asset,coalesce(max(nullif(l.name,'')),''),
            l.currency,
            CASE WHEN min(q.applied)=1 AND count(q.before_qty)=count(*) THEN sum(q.after_qty-q.before_qty) END,
            CASE WHEN min(q.applied)=1 AND count(q.before_qty)=0 THEN sum(q.after_qty) END,min(q.applied),
            min(CASE WHEN l.name IS NOT NULL AND l.name<>'' AND l.currency IS NOT NULL THEN 1 ELSE 0 END)=1
                AND count(DISTINCT l.currency)=1 AND count(DISTINCT l.name)=1,NULL observation_kind
            FROM QuantityChanges q LEFT JOIN labels l ON l.commit_id=q.commit_id AND l.ordinal=q.ordinal
            WHERE q.commit_id IN(SELECT value FROM json_each($roots)) GROUP BY q.commit_id,q.asset,l.currency
            UNION ALL SELECT commit_id,NULL,NULL,NULL,NULL,NULL,NULL,NULL,observation_kind FROM observation_types
            """, ("$roots", rootJson)))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
            {
                if (!rows.IsDBNull(8)) { observations[rows.GetInt64(0)] = (QuantityObservationKind)rows.GetInt32(8); continue; }
                var asset = LedgerKeys.ParseAsset(rows.GetString(1));
                var name = rows.GetString(2);
                var byAsset = amounts[rows.GetInt64(0)];
                if (!byAsset.TryGetValue(asset, out var units)) byAsset[asset] = units = new(1);
                units.Add(new(asset, name.Length == 0 ? "Item " + asset.Id.ToString(CultureInfo.InvariantCulture) : name,
                    rows.IsDBNull(3) ? null : rows.GetInt32(3) != 0, rows.IsDBNull(4) ? null : rows.GetInt64(4), rows.IsDBNull(5) ? null : rows.GetInt64(5), rows.GetInt32(6) != 0, rows.GetInt32(7) != 0));
            }
        var moved = MovedOnly(db, rootJson, fence);
        var allCommits = members.Values.SelectMany(v => v).Distinct().ToArray();
        var flows = new Dictionary<long, List<(AssetKey Asset, string Name, bool Currency, FlowKind Kind, long Quantity, Confidence Confidence, bool Verified, bool Outflow, FlowCause Cause)>>();
        var contributions = SelectedMoneyByCommit(db,filter,fence,allCommits);
        using (var cmd = SqliteRuntime.Command(db, """
            SELECT f.commit_id,f.asset,f.name,f.currency,f.kind,f.quantity,f.confidence,f.verified,f.outflow,
            coalesce(json_extract(o.payload,'$.Flows['||f.ordinal||'].Cause'),0)
            FROM Flows f JOIN Observations o ON o.commit_id=f.commit_id
            WHERE f.commit_id IN(SELECT value FROM json_each($members)) ORDER BY f.commit_id,f.ordinal
            """, ("$members", JsonSerializer.Serialize(allCommits))))
        using (var rows = cmd.ExecuteReader())
        {
            var count = 0;
            while (rows.Read())
            {
                if (++count > 204800) throw new InvalidDataException("Activity amount limit exceeded; narrow the period or use raw history.");
                var commit = rows.GetInt64(0);
                if (!flows.TryGetValue(commit, out var list)) flows.Add(commit, list = []);
                list.Add((LedgerKeys.ParseAsset(rows.GetString(1)), rows.GetString(2), rows.GetInt32(3) != 0, (FlowKind)rows.GetInt32(4),
                    rows.GetInt64(5), (Confidence)rows.GetInt32(6), rows.GetInt32(7) != 0, rows.GetInt32(8) != 0, (FlowCause)rows.GetInt32(9)));
            }
        }
        var arrivals = BoughtArrivals(db, roots.Where(root => members[root.Commit].Count == 1 && !root.HasGap)
            .Select(root => (root.Commit, Changes: amounts[root.Commit].Values.SelectMany(units => units).Where(unit => unit.Change != 0).ToArray()))
            .Where(root => root.Changes is [{ Applied: true, Change: > 0, Asset: { Id: > 1, Namespace: AssetNamespace.Item } }]).ToDictionary(root => root.Commit, root => root.Changes[0]), fence);
        var trades = SidedEvents(db, roots.Where(root => !root.HasGap).Select(root => root.Commit), fence);
        var stored = StorageMoves(db, roots, roots.Where(root => members[root.Commit].Count == 1 && !root.HasGap)
            .Select(root => (root.Commit, Changes: amounts[root.Commit].Values.SelectMany(units => units).Where(unit => unit.Change != 0).ToArray()))
            .Where(root => root.Changes.Length > 0 && root.Changes.All(unit => unit is { Applied: true, Change: 1 or -1, Asset: { Namespace: AssetNamespace.Item, Id: > 19 } }) && root.Changes.DistinctBy(unit => unit.Asset.Id).Count() == root.Changes.Length)
            .ToDictionary(root => root.Commit, root => root.Changes.Select(unit => (unit.Asset.Id, unit.Change!.Value)).ToArray()), fence);
        var places = SavedPlaces(db, rootJson);
        return roots.Select(root =>
        {
            var related = members[root.Commit];
            var derived = related.Where(c => c != root.Commit && flows.ContainsKey(c)).ToArray();
            var selected = derived.Length > 0 ? flows[derived.Max()] : flows.GetValueOrDefault(root.Commit) ?? [];
            var verified = selected.Where(f => f.Verified).ToArray();
            var allDerived = derived.SelectMany(c => flows[c]).Where(f => f.Verified).ToArray();
            var classifications = allDerived.Length > 0 ? allDerived : verified;
            var causeSet = classifications.Select(f => f.Cause).Distinct().ToArray();
            var kindSet = classifications.Select(f => f.Kind).Distinct().ToArray();
            var quantity = amounts[root.Commit];
            foreach (var group in selected.GroupBy(f => f.Asset))
            {
                // Quantity presentation belongs to the original quantity record. A later cause
                // may explain it, but cannot replace missing/contradictory original labels.
                if (quantity.ContainsKey(group.Key)) continue;
                var byUnit = new List<ActivityAmount>(1);
                foreach (var legs in group.GroupBy(f => f.Currency))
                {
                    var f = legs.First();
                    var applied = legs.All(v => v.Verified);
                    byUnit.Add(new(f.Asset, f.Name, f.Currency,
                        applied ? legs.Aggregate(0L, (sum, v) => checked(sum + (v.Outflow || v.Kind == FlowKind.Expenditure ? -v.Quantity : v.Quantity))) : null,
                        null, applied, legs.All(v => v.Name == f.Name) && f.Name.Length > 0, FromQuantity: false));
                }
                quantity.Add(group.Key, byUnit);
            }
            var mixed = derived.Length > 1 || derived.Length > 0 && quantity.Any(a =>
                a.Value.Any(v => !v.Applied || !verified.Any(f => f.Asset == a.Key && f.Currency == v.IsCurrency)));
            MoneySourceRow? source = null;
            if (contributions is not null)
            {
                var entries = related.Where(contributions.ContainsKey).Select(commit => contributions[commit]).ToArray();
                if (entries.Length > 0)
                    source = new(entries[0].Cause, entries.Sum(e => e.ConfirmedIncome), entries.Sum(e => e.ConfirmedExpense),
                        entries.Sum(e => e.EstimatedIncome), entries.Sum(e => e.EstimatedExpense)) { Group = entries[0].Group };
            }
            return new LedgerActivity(root.Commit, root.ObservedAt, root.Id.Source == CauseLogContracts.LogSource ? "Evidence" : root.Kind,
                allDerived.Length > 0 ? allDerived.Min(f => f.Confidence) : root.Confidence,
                root.HasGap || selected.Any(f => !f.Verified), causeSet.Length == 1 ? causeSet[0] : FlowCause.Unspecified,
                kindSet.Length == 1 ? kindSet[0] : null, related.Count, mixed,
                quantity.Values.SelectMany(DisplayUnits).OrderByDescending(a => a.IsCurrency).ThenBy(a => LedgerKeys.Asset(a.Asset), StringComparer.Ordinal).ToImmutableArray())
                { ObservationKind = observations[root.Commit], Causes = causeSet.Where(cause => cause != FlowCause.Unspecified && Enum.IsDefined(cause)).Order().ToImmutableArray(),
                    ItemCauses = causeSet.Length > 0 ? allDerived.Where(f => f.Asset.Id > 1 && f.Cause != FlowCause.Unspecified && Enum.IsDefined(f.Cause)).GroupBy(f => f.Asset).Where(g => g.Select(f => f.Cause).Distinct().Count() == 1).ToImmutableDictionary(g => g.Key, g => g.First().Cause) : ImmutableDictionary<AssetKey, FlowCause>.Empty,
                    MovedOnly = related.Count == 1 && moved.Contains(root.Commit), BoughtArrival = arrivals.Contains(root.Commit),
                    Traded = trades.TryGetValue(root.Commit, out var trade) ? trade.Others : [], TradedElsewhere = trades.TryGetValue(root.Commit, out trade) && trade.Elsewhere, TradedAs = trades.TryGetValue(root.Commit, out trade) ? trade.Cause : FlowCause.Unspecified,
                    Storage = stored.TryGetValue(root.Commit, out var storage) ? storage : null, Place = places.TryGetValue(root.Commit, out var place) ? place : null,
                    Bought = causeSet is [FlowCause.MarketPurchase] && allDerived is [{ Asset.Id: 1 }] ? BoughtItem(db, related) : null, SelectedMoney = source, UnresolvedAmount = unresolved is not null && unresolved.TryGetValue(root.Commit, out var value) ? value : null };
        }).ToImmutableArray();
    }

    // Bags, worn equipment and the armoury are saved apart, but copied in one read with one time.
    // Only an exact zero over that read is a move. Nearby times are never combined.
    private static HashSet<long> MovedOnly(SqliteConnection db, string roots, long fence)
    {
        const string Places = "('character-current-view/v1','character-armoury-view/v1')";
        using var cmd = SqliteRuntime.Command(db, $"""
            WITH picked AS MATERIALIZED (
                SELECT commit_id,session,observed,monotonic FROM Observations
                WHERE commit_id IN(SELECT value FROM json_each($roots)) AND source IN{Places} AND has_gap=0
            ), reads AS MATERIALIZED (SELECT DISTINCT session,observed,monotonic FROM picked),
            net AS MATERIALIZED (
                SELECT r.session,r.observed,r.monotonic,q.asset,
                    min(q.applied)=1 AND count(q.before_qty)=count(*) AND sum(q.after_qty-q.before_qty)=0 AS even
                FROM reads r CROSS JOIN Observations o ON o.observed=r.observed AND o.session=r.session AND o.monotonic=r.monotonic
                    AND o.source IN{Places} AND o.commit_id<=$fence
                CROSS JOIN QuantityChanges q ON q.commit_id=o.commit_id
                GROUP BY r.session,r.observed,r.monotonic,q.asset
            )
            SELECT p.commit_id FROM picked p JOIN QuantityChanges q ON q.commit_id=p.commit_id
            JOIN net n ON n.session=p.session AND n.observed=p.observed AND n.monotonic=p.monotonic AND n.asset=q.asset
            GROUP BY p.commit_id HAVING min(n.even)=1
            """, ("$roots", roots), ("$fence", fence));
        using var rows = cmd.ExecuteReader(); var result = new HashSet<long>();
        while (rows.Read()) result.Add(rows.GetInt64(0));
        return result;
    }

    private static IEnumerable<ActivityAmount> DisplayUnits(List<ActivityAmount> values)
    {
        if (values.Count == 1) return values;
        // Preserve the established neutral representation when every measured
        // change is zero, or when no amount was verified. Opposing non-zero
        // quantities in different units never cancel or become one number.
        if (values.All(a => !a.Applied) || values.All(a => a.Change == 0))
            return [values[0] with { IsCurrency = null, LabelsComplete = false, MultipleUnits = true }];
        return values.Select(a => a with { MultipleUnits = true });
    }
}
