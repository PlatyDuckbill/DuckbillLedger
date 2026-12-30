using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneySelectiveReadScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 0xffffffffffffffe1);
    private static readonly LedgerDomain Wallet = new("character", Character.ContentId, 2000);
    private static readonly HistoryRange Range = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"), DateTimeOffset.Parse("2026-01-03T00:00:00Z"));

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "money-selective-originals"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        // Move wallet through first/middle/last updates and values; empty domains consume ordinals.
        for (var i = 0; i < 12; i++)
        {
            var e = Envelope(session, i, 13);
            check(writer.TryEnqueue(e) == AdmissionResult.Accepted, "Mixed original fixture was rejected.");
        }
        await writer.FlushAsync();
        var before = OriginalHash(path);
        var money = await reader.MoneyFlowAsync(Range);
        var trend = await reader.MoneyTrendAsync(Range, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(money.ObservedNet == 11 && money.BaselineValues == 1 && money.UnprovenQuantityValues == 0,
            "Selective money unit mapping lost mixed-update or empty-domain ordinals.");
        check(trend.Points.Sum(p => p.ObservedNet) == 11 && trend.Points.Sum(p => p.ComparedValues) == 11 &&
            trend.Points.Sum(p => p.BaselineValues) == 1, "Selective trend mapping diverged from money summary.");
        using (var db = SqliteRuntime.Open(path, true))
        {
            var old = LabelRows(db, false); var selected = LabelRows(db, true);
            check(old.SequenceEqual(selected), "Selective unit labels differ from original all-value unit labels.");
            check(CountLabels(db, true) == 12 && CountLabels(db, false) == 12 * 54,
                "Money projection still materializes unrelated bag/wallet asset labels.");
        }
        var one = new HistoryRange(Range.FromUtc.AddHours(1).AddTicks(8), Range.FromUtc.AddHours(1).AddTicks(9));
        check((await reader.MoneyFlowAsync(one)).ObservedNet == 1, "Selective originals escaped the requested time interval.");
        var frozen = await reader.MoneyFlowAsync(Range, money.Fence - 2);
        check(frozen.ObservedNet == 9 && frozen.BaselineValues == 1, "Selective original read escaped commit fence.");
        check(OriginalHash(path) == before, "Selective projection altered original payload/hash.");
        // Include a Q row with no matching original value: never borrow the preceding update's flag.
        using (var db = SqliteRuntime.Open(path, false))
            SqliteRuntime.Execute(db, "UPDATE QuantityChanges SET ordinal=9999 WHERE commit_id=(SELECT max(commit_id) FROM QuantityChanges) AND domain=$d AND item_id=1", ("$d", Wallet.ToString()));
        var orphan = await reader.MoneyFlowAsync(Range);
        var orphanTrend = await reader.MoneyTrendAsync(Range, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(orphan.ObservedNet == 10 && orphan.UnprovenQuantityValues == 1, "Unmatched ordinal acquired a proven currency flag.");
        check(orphanTrend.Points.Sum(p => p.ObservedNet) == 10 && orphanTrend.Points.Sum(p => p.UnprovenQuantityValues) == 1,
            "Trend lost unknown original ordinal evidence.");
        using (var db = SqliteRuntime.Open(path, true))
            check(LabelRows(db, false).SequenceEqual(LabelRows(db, true)), "Selective/original unit labels diverged for missing ordinal.");
    }

    public static async Task BenchmarkAsync(string root, int count)
    {
        if (count is < 10 or > 2000) throw new ArgumentOutOfRangeException(nameof(count));
        var folder = Path.Combine(root, "money-selective-benchmark"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            for (var i = 0; i < count; i++)
            {
                if (writer.TryEnqueue(Envelope(session, i, 140)) != AdmissionResult.Accepted)
                    throw new InvalidOperationException("Benchmark fixture rejected.");
                if (i % 20 == 19) await writer.FlushAsync();
            }
            await writer.FlushAsync();
        }
        await ReadBenchmarkAsync(path, Path.Combine(folder, "timing.json"));
    }

    public static async Task ReadBenchmarkAsync(string path, string output)
    {
        var artifacts = Path.GetFullPath("artifacts") + Path.DirectorySeparatorChar;
        path = Path.GetFullPath(path); output = Path.GetFullPath(output);
        if (!path.StartsWith(artifacts, StringComparison.OrdinalIgnoreCase) || !output.StartsWith(artifacts, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Benchmark accepts workspace artifact paths only.");
        using var db = SqliteRuntime.Open(path, true);
        LedgerSchema.Validate(db, Character, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var timings = new List<double[]>();
        for (var round = 0; round < 7; round++)
        {
            var timer = Stopwatch.StartNew(); var money = await reader.MoneyFlowAsync(Range); var summary = timer.Elapsed.TotalMilliseconds;
            timer.Restart(); var trend = await reader.MoneyTrendAsync(Range, StatisticsPeriod.Day, TimeZoneInfo.Utc); var chart = timer.Elapsed.TotalMilliseconds;
            var n = SqliteRuntime.Long(db, "SELECT count(*) FROM Observations WHERE source='offline-selective'");
            if (money.ObservedNet != n - 1 || trend.Points.Sum(p => p.ObservedNet) != n - 1) throw new InvalidDataException("Benchmark result mismatch.");
            timings.Add([summary, chart]);
        }
        var result = new { Synthetic = true, Database = path, OriginalHash = OriginalHash(path), Iterations = timings,
            WarmMedianSummaryMs = timings.Skip(1).Select(t => t[0]).Order().ElementAt(3),
            WarmMedianTrendMs = timings.Skip(1).Select(t => t[1]).Order().ElementAt(3),
            TotalOriginalLabels = CountLabels(db, false), MoneyOriginalLabels = CountLabels(db, true),
            Scope = "Same immutable synthetic mixed-update DB, one cold-ish plus six warm reads; host/cache not controlled; no game/frame/lifetime claim." };
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(result));
    }

    private static CaptureEnvelope Envelope(LedgerSession session, int sequence, int bagValues)
    {
        var updates = ImmutableArray.CreateBuilder<DomainUpdate>();
        for (var bag = 0; bag < 4; bag++)
        {
            updates.Add(new(new("character", Character.ContentId, bag), 1, sequence == 0, true,
                Enumerable.Range(0, bagValues).Select(i => new BalanceValue(new(AssetNamespace.Item, (uint)(100 + i)),
                    "Synthetic unrelated asset", false, sequence == 0 ? null : 1, 1)).ToImmutableArray()));
        }
        updates.Insert(sequence % 5, new(new("character", Character.ContentId, 100), 1, true, true, []));
        // Other asset in wallet has the opposite flag, proving lookup is by value ordinal.
        BalanceValue gil = new(new(AssetNamespace.Item, 1), "Synthetic gil", true, sequence == 0 ? null : 1000 + sequence - 1, 1000 + sequence);
        BalanceValue unrelated = new(new(AssetNamespace.Item, 2), "Synthetic noncurrency", false, sequence == 0 ? null : 42, 42);
        updates.Insert(sequence % 6, new(Wallet, 1, sequence == 0, true, sequence % 2 == 0 ? [gil, unrelated] : [unrelated, gil]));
        return new(Character, new(session.Id, "offline-selective", sequence + 1), Range.FromUtc.AddHours(1).AddTicks(sequence + 1),
            sequence + 1, "offline", "Synthetic mixed bag/wallet original unit lookup", updates.ToImmutable(), []);
    }

    private const string Prefix = """
        WITH qbase AS MATERIALIZED (
            SELECT q.* FROM QuantityChanges q WHERE q.domain=$d AND q.item_id=1
        ), parents AS MATERIALIZED (
            SELECT o.commit_id,o.payload FROM Observations o JOIN (SELECT DISTINCT commit_id FROM qbase) p ON p.commit_id=o.commit_id
        ),
        """;
    private static string Cte(bool selective) => selective ? $"""
        labels AS MATERIALIZED (
            SELECT q.commit_id,q.ordinal,{LedgerReader.OriginalQuantityUnit} currency
            FROM qbase q JOIN parents o ON o.commit_id=q.commit_id)
        """ : LedgerReader.OriginalQuantityLabelsCte;
    private static long CountLabels(Microsoft.Data.Sqlite.SqliteConnection db, bool selective) =>
        SqliteRuntime.Long(db, Prefix + Cte(selective) + " SELECT count(*) FROM labels", ("$d", Wallet.ToString()));
    private static string[] LabelRows(Microsoft.Data.Sqlite.SqliteConnection db, bool selective)
    {
        using var cmd = SqliteRuntime.Command(db, Prefix + Cte(selective) + " SELECT q.commit_id,q.ordinal,l.currency FROM qbase q LEFT JOIN labels l ON l.commit_id=q.commit_id AND l.ordinal=q.ordinal ORDER BY q.commit_id,q.ordinal", ("$d", Wallet.ToString()));
        using var rows = cmd.ExecuteReader(); var result = new List<string>();
        while (rows.Read()) result.Add($"{rows.GetInt64(0)}:{rows.GetInt64(1)}:{(rows.IsDBNull(2) ? "null" : rows.GetInt64(2).ToString())}");
        return result.ToArray();
    }
    private static string OriginalHash(string path)
    {
        using var db = SqliteRuntime.Open(path, true);
        var original = SqliteRuntime.String(db, "SELECT group_concat(hash,'|') FROM (SELECT hash FROM Observations ORDER BY commit_id)");
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(original)));
    }
}
