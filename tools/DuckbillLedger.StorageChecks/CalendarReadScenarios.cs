using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CalendarReadScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9971);
    private static readonly LedgerDomain Wallet = new("character", Character.ContentId, 2000);
    private static readonly LedgerDomain Bag = new("character", Character.ContentId, 0);
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    private static readonly AssetKey Rare = new(AssetNamespace.Item, 42, true);
    private static readonly DateTimeOffset Start = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Source = "offline-calendar/1";
    private const int RareStep = 5000;
    private static DateTimeOffset At(int i) => Start.AddSeconds(90L * i);

    private static async Task<string> GenerateAsync(string root, int count, bool rejected = false)
    {
        if (count is < 100 or > 1000000) throw new ArgumentOutOfRangeException(nameof(count));
        var path = Path.Combine(root, "calendar-read", "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        for (var i = 0; i < count; i++)
        {
            var delta = new DomainUpdate(Wallet, 1, i == 0, !rejected, [new(Gil, "Gil", true, i == 0 ? null : i - 1, i)]);
            var flow = new FlowLeg(Wallet, Gil, "Gil", true, FlowKind.Acquisition, 1, Confidence.Confirmed, true,
                "Synthetic wallet", Cause: FlowCause.GilObtained);
            var rare = i % RareStep == 0;
            var updates = rare ? new[] { delta, new DomainUpdate(Bag, 1, i == 0, true,
                [new(Rare, "HQ", false, i == 0 ? null : i / RareStep - 1, i / RareStep)]) } : [delta];
            var flows = rare ? new[] { flow, new FlowLeg(Bag, Rare, "HQ", false, FlowKind.Acquisition,
                1, Confidence.Estimated, true, "Synthetic item", Cause: FlowCause.ItemObtained) } : [flow];
            if (writer.TryEnqueue(new(Character, new(session.Id, Source, i + 1), At(i), i + 1, "calendar/v1",
                    "synthetic", [.. updates], i == 0 ? [] : [.. flows])) != AdmissionResult.Accepted)
                throw new InvalidOperationException("Calendar sample overflowed.");
            if ((i + 1) % 1000 == 0) await writer.FlushAsync();
        }
        await writer.FlushAsync();
        if (writer.Status.Rejected != 0 || writer.Status.LastCommit != count) throw new InvalidDataException("Calendar sample incomplete.");
        return path;
    }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        const int count = RareStep + 3;
        var path = await GenerateAsync(root, count);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var all = new HistoryFilter(new(At(0), At(count)));
        var item = all with { ItemId = Gil.Id, ExactAsset = Gil };
        var wallet = item with { Domain = Wallet.ToString() };
        var bag = all with { Domain = Bag.ToString() };
        var rare = all with { ItemId = Rare.Id, ExactAsset = Rare };
        var zone = TimeZoneInfo.CreateCustomTimeZone("Calendar test", TimeSpan.FromHours(9), "Korea", "Korea");
        const StatisticsPeriod day = StatisticsPeriod.Day;
        using (var db = SqliteRuntime.Open(path, true))
        {
            foreach (var quantities in new[] { false, true })
            {
                var until = LedgerReader.FilterCandidateLimit + (quantities ? 0 : 1);
                var prefix = quantities ? "ix_quantity_" : "ix_flow_";
                check(LedgerReader.CalendarLegs(db, quantities, Gil.Id, null, until).Contains(prefix + "item"),
                    "4096-row selection lost its item seek.");
                check(LedgerReader.CalendarLegs(db, quantities, Gil.Id, Wallet.ToString(), until + 1).Contains("ix_observed"),
                    "4097-row selection was not bounded by time.");
                check(LedgerReader.CalendarLegs(db, quantities, null, Bag.ToString(), count).Contains(prefix + "domain"),
                    "Sparse location avoided its lookup index.");
                check(LedgerReader.CalendarLegs(db, quantities, Rare.Id, null, count).Contains(prefix + "item"),
                    "Sparse item avoided its lookup index.");
            }
            check(LedgerReader.CalendarGaps(db, count).Contains("ix_history_gap"), "Empty gaps scanned all records.");
            var (where, values) = LedgerReader.Where(all, count, db, calendarBounded: true);
            check(!where.Contains("o.observed") && where.Contains("$fence"), "Whole filter range eclipsed the calendar seek.");
            values.Add(("$buckets", JsonSerializer.Serialize(LedgerReader.StatisticsBuckets(all.Range.FromUtc, all.Range.ToUtc, day, zone))));
            using var cmd = SqliteRuntime.Command(db, $"EXPLAIN QUERY PLAN WITH {LedgerReader.CalendarBucketsSql} " +
                $"SELECT count(*) FROM {LedgerReader.CalendarLegs(db, false, null, null, count)} WHERE {where}", values.ToArray());
            using var rows = cmd.ExecuteReader();
            var plan = new List<string>();
            while (rows.Read()) plan.Add(rows.GetString(3));
            check(plan.Any(x => x.Contains("ix_observed") && x.Contains("observed>?") && x.Contains("observed<?")) &&
                plan.Count(x => x.Contains("json_each")) == 1 && plan.Any(x => x.Contains("MATERIALIZE buckets")),
                "Calendar no longer materialized once with an indexed half-open time seek.");
            await File.WriteAllLinesAsync(Path.Combine(root, "calendar-read", "calendar-plan.txt"), plan);
        }

        foreach (var fence in new long[] { 0, 1, 2, 4096, 4097, 4098, count })
        {
            var expected = Math.Max(0, fence - 1);
            var stats = await reader.StatisticsAsync(wallet, day, zone, fence: fence);
            var quantities = await reader.QuantityStatisticsAsync(wallet, day, zone, fence: fence);
            var trend = await reader.FlowTrendAsync(all, Gil, true, FlowCause.GilObtained, day, zone, fence: fence);
            var money = await reader.MoneyTrendAsync(all.Range, day, zone, fence: fence);
            check(stats.Rows.Sum(r => r.Confirmed.Acquired) == expected && stats.Fence == fence &&
                stats.Rows.All(r => r.Asset == Gil && r.IsCurrency && r.Cause == FlowCause.GilObtained),
                "Common leg crossed the fence or changed identity.");
            check(quantities.Rows.Sum(r => r.ObservedNet) == expected && quantities.Rows.Sum(r => r.ComparedValues) == expected &&
                quantities.Rows.Sum(r => r.BaselineValues) == Math.Min(1, fence), "Quantity filter lost its baseline or clipped deltas.");
            check(trend.Points.Sum(p => p.Values.Confirmed.Acquired) == expected && money.Points.Sum(p => p.Amounts.ConfirmedIncome) == expected &&
                money.Points.Sum(p => p.ObservedNet) == expected && money.Points.Sum(p => p.BaselineValues) == Math.Min(1, fence),
                "Graph and statistics disagree around the join-order threshold.");
            check(trend.Points.Select(p => (p.Values.FromUtc, p.Values.ToUtc, p.Values.Confirmed.Acquired)).SequenceEqual(
                money.Points.Select(p => (p.FromUtc, p.ToUtc, p.Amounts.ConfirmedIncome))), "Money and financial bucket boundaries differ.");
        }
        await CheckCalendarWindowsAsync(root, reader, all, rare, bag, zone, count, check);
    }

    private static async Task CheckCalendarWindowsAsync(string root, LedgerReader reader, HistoryFilter all,
        HistoryFilter rare, HistoryFilter bag, TimeZoneInfo zone, int count, Action<bool, string> check)
    {
        const StatisticsPeriod day = StatisticsPeriod.Day;
        async Task<string> Results()
        {
            var result = new List<object>();
            foreach (var period in Enum.GetValues<StatisticsPeriod>())
            {
                var stats = await reader.StatisticsAsync(rare, period, zone);
                var quantities = await reader.QuantityStatisticsAsync(rare, period, zone);
                var trend = await reader.FlowTrendAsync(all, Rare, false, FlowCause.ItemObtained, period, zone);
                var money = await reader.MoneyTrendAsync(all.Range, period, zone);
                check(stats.Rows.Single() is { IsCurrency: false, Estimated.Acquired: 1 } && stats.Rows.Single().Asset == Rare &&
                    trend.Points.Single(p => p.HasRecords).Values == stats.Rows.Single(), "HQ trend lost its full identity or grouped as currency.");
                check(quantities.Rows.Sum(r => r.ObservedNet) == 1 && quantities.Rows.Sum(r => r.BaselineValues) == 1 &&
                    quantities.Rows.All(r => r.Asset == Rare && r.MissingLabels == 0 && r.IsCurrency == false),
                    "Sparse quantity or immutable labels changed.");
                check(stats.Rows.SequenceEqual((await reader.StatisticsAsync(bag, period, zone)).Rows) &&
                    quantities.Rows.SequenceEqual((await reader.QuantityStatisticsAsync(bag, period, zone)).Rows),
                    "Indexed asset and domain read different data.");
                check(money.Points.Sum(p => p.Amounts.ConfirmedIncome) == count - 1 && money.Points.Sum(p => p.ObservedNet) == count - 1,
                    "Dense wallet calendar lost amounts.");
                result.Add(new { stats, quantities, trend, money });
            }
            var clipped = all with { Range = new(At(20), At(4033)) };
            var clippedFlows = await reader.StatisticsAsync(clipped, day, zone);
            var clippedQuantities = await reader.QuantityStatisticsAsync(clipped, day, zone);
            check(clippedFlows.Rows.Sum(r => r.Confirmed.Acquired) == 4013 && clippedQuantities.Rows.Sum(r => r.ObservedNet) == 4013,
                "Clipped request was no longer [from,to).");
            check(clippedFlows.Rows[0].ToUtc == At(4033) && clippedQuantities.Rows[^1].FromUtc == At(20),
                "Calendar rounded partial boundary days.");
            var extended = all with { Range = new(Start, Start.AddDays(132)) };
            var recent = await reader.StatisticsAsync(extended, day, TimeZoneInfo.Utc);
            var older = await reader.StatisticsAsync(extended, day, TimeZoneInfo.Utc, windowToUtc: recent.OlderWindowToUtc);
            var recentQ = await reader.QuantityStatisticsAsync(extended, day, TimeZoneInfo.Utc);
            var olderQ = await reader.QuantityStatisticsAsync(extended, day, TimeZoneInfo.Utc, windowToUtc: recentQ.OlderWindowToUtc);
            check(recent.OlderWindowToUtc == Start.AddDays(4) && recentQ.OlderWindowToUtc == recent.OlderWindowToUtc &&
                older.WindowToUtc == recent.WindowFromUtc && olderQ.WindowToUtc == recentQ.WindowFromUtc, "Incorrect 128-day clipping.");
            check(recent.Rows.Concat(older.Rows).Sum(r => r.Confirmed.Acquired) == count - 1 &&
                recentQ.Rows.Concat(olderQ.Rows).Where(r => r.Asset == Gil).Sum(r => r.ObservedNet) == count - 1,
                "Adjacent calendar windows lost or duplicated data.");
            var distant = extended with { Range = new(Start, Start.AddDays(300)) };
            check((await reader.StatisticsAsync(distant, day, zone)).Rows.IsEmpty &&
                (await reader.QuantityStatisticsAsync(distant, day, zone)).Rows.IsEmpty &&
                (await reader.MoneyTrendAsync(distant.Range, day, zone)).Points.All(p => !p.HasEvidence),
                "Distant empty calendar window read records from an older period.");
            result.Add(new { clippedFlows, clippedQuantities, recent, older, recentQ, olderQ });
            return JsonSerializer.Serialize(result);
        }
        var before = await Results();
        using (var db = SqliteRuntime.Open(reader.DatabasePath, false))
            foreach (var index in new[] { "ix_observed", "ix_quantity_domain", "ix_quantity_item", "ix_flow_domain", "ix_flow_item", "ix_history_gap" })
                SqliteRuntime.Execute(db, "DROP INDEX IF EXISTS " + index);
        check(await Results() == before, "Legacy read fallback changed serialized pages, points or cursors.");
        using (var db = SqliteRuntime.Open(reader.DatabasePath, true))
            check(SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE name IN ('ix_observed','ix_quantity_domain','ix_quantity_item','ix_flow_domain','ix_flow_item','ix_history_gap')") == 0,
                "Read path created indexes in a legacy ledger.");
        var gaps = await GenerateAsync(Path.Combine(root, "calendar-gaps"), count, rejected: true);
        var gapReader = new LedgerReader(gaps, Character, LedgerPurpose.Offline);
        using (var db = SqliteRuntime.Open(gaps, true))
            check(LedgerReader.CalendarGaps(db, LedgerReader.FilterCandidateLimit).Contains("ix_history_gap") &&
                LedgerReader.CalendarGaps(db, LedgerReader.FilterCandidateLimit + 1).Contains("ix_observed"),
                "Dense and sparse gaps did not switch access paths.");
        foreach (var fence in new[] { 1, 4096, 4097, count })
        {
            var trend = await gapReader.MoneyTrendAsync(all.Range, day, zone, fence: fence);
            var wallet = (await gapReader.MoneyFlowAsync(all.Range, fence: fence)).History();
            var quantities = await gapReader.QuantityStatisticsAsync(wallet, day, zone, fence: fence);
            check(trend.Points.Sum(p => p.GapRecords) == fence && trend.Points.Sum(p => p.UnappliedValues) == fence &&
                quantities.Rows.Sum(r => r.GapRecords) == fence && quantities.Rows.Sum(r => r.UnappliedValues) == fence,
                "Calendar gap count changed with index selection or crossed the fence.");
            check(quantities.Rows.All(r => r.ObservedNet is null) && trend.Points.All(p => p.ObservedNet is null &&
                p.Amounts.ConfirmedIncome == 0), "Rejected evidence became a known zero or confirmed income.");
        }
    }

    // Generate once, then read the same immutable artifact with each build. Never
    // accept a live database, arbitrary output path, or user ledger as an input.
    public static async Task BenchmarkAsync(string root, string sample, bool sparseOnly = false)
    {
        var generate = int.TryParse(sample, out var number);
        if (!generate && !System.Text.RegularExpressions.Regex.IsMatch(sample, @"^[0-9]{8}-[0-9]{6}-[a-f0-9]{6}$"))
            throw new ArgumentException("Use the folder ID printed by the synthetic calendar benchmark.");
        var path = generate
            ? await GenerateAsync(root, number)
            : Path.GetFullPath(Path.Combine(root, "..", sample, "calendar-read", "ledger.db"));
        var parent = Path.GetFullPath(Path.Combine(root, ".."));
        if (Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "../..")) != parent ||
            !File.Exists(path) || new FileInfo(path).LinkTarget is not null ||
            new DirectoryInfo(Path.GetDirectoryName(path)!).LinkTarget is not null || new FileInfo(path).Directory!.Parent!.LinkTarget is not null)
            throw new ArgumentException("Expected a generated calendar benchmark ID.");
        using var db = SqliteRuntime.Open(path, true);
        LedgerSchema.Validate(db, Character, LedgerPurpose.Offline);
        var count = checked((int)SqliteRuntime.Long(db, "SELECT count(*) FROM Observations WHERE source=$source", ("$source", Source)));
        if (count < 100 || count != LedgerWriter.MaximumCommit(db)) throw new InvalidDataException("Expected calendar sample.");
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var all = new HistoryFilter(new(Start, At(count)));
        var rare = all with { ItemId = Rare.Id, ExactAsset = Rare };
        var recent = all with { Range = new(At(count).AddDays(-7), At(count)) };
        var empty = all with { Range = new(Start, At(count).AddDays(180)) };
        var day = StatisticsPeriod.Day; var utc = TimeZoneInfo.Utc;
        var output = Path.Combine(root, "calendar-reads.json");
        var results = new List<object>();
        using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file));
        Console.WriteLine($"Source: {path}; observations: {count}; measurements: {output}");
        if (sparseOnly)
        {
            var timings = new List<double>();
            string? expected = null;
            for (var i = 0; i < 21; i++)
            {
                var timer = Stopwatch.StartNew();
                var page = await reader.StatisticsAsync(rare, day, utc);
                timings.Add(timer.Elapsed.TotalMilliseconds);
                var result = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(page)));
                expected ??= result;
                if (result != expected || !page.Rows.Any() || page.Rows.Any(row => row.Asset != Rare))
                    throw new InvalidDataException("Selected calendar results changed.");
            }
            var sorted = timings.Skip(1).Order().ToArray();
            var report = new { Synthetic = true, Count = count, Hash = hash, Name = "rare-asset", Result = expected,
                TimesMs = timings, WarmMedianMs = (sorted[9] + sorted[10]) / 2, WarmP95Ms = sorted[18] };
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Rare asset: median {report.WarmMedianMs:F3} ms, P95 {report.WarmP95Ms:F3} ms");
            return;
        }
        async Task Measure<T>(string name, Func<Task<T>> read)
        {
            var timer = Stopwatch.StartNew();
            var data = await read();
            var elapsed = timer.Elapsed.TotalMilliseconds;
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
            results.Add(new { Name = name, Milliseconds = elapsed, Result = digest });
            Console.WriteLine($"{name} {elapsed:F2} ms {digest[..12]}");
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { Synthetic = true, Count = count, Hash = hash, Results = results },
                new JsonSerializerOptions { WriteIndented = true }));
        }
        await Measure("monthly", () => reader.StatisticsAsync(all, StatisticsPeriod.Month, utc));
        await Measure("seven-days", () => reader.StatisticsAsync(recent, day, utc));
        await Measure("rare-asset", () => reader.StatisticsAsync(rare, day, utc));
        await Measure("rare-trend", () => reader.FlowTrendAsync(all, Rare, false, FlowCause.ItemObtained, day, utc));
        await Measure("empty-window", () => reader.StatisticsAsync(empty, day, utc));
        await Measure("daily", () => reader.StatisticsAsync(all, day, utc));
        await Measure("daily-trend", () => reader.FlowTrendAsync(all, Gil, true, FlowCause.GilObtained, day, utc));
        await Measure("quantity-rare", () => reader.QuantityStatisticsAsync(rare, day, utc));
        await Measure("quantity-week", () => reader.QuantityStatisticsAsync(recent, day, utc));
        await Measure("quantity-daily", () => reader.QuantityStatisticsAsync(all, day, utc));
        await Measure("money-daily", () => reader.MoneyTrendAsync(all.Range, day, utc));
    }
}
