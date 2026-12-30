using System.Globalization;
using System.Text;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public static partial class LedgerDataManagement
{
    private const string MoneyCsvHeader =
        "report,scope,period,side,source,include_estimates,from_local,to_exclusive_local," +
        "income,expense,classified_net,confirmed_income,confirmed_expense,estimated_income,estimated_expense," +
        "income_share,expense_share,income_change,expense_change,net_change," +
        "observed_net,difference,unresolved_in,unresolved_out,compared_values,baselines,unapplied,unit_unknown,gaps," +
        "classified_legs,record_status,change_status,comparison_basis," +
        "latest_saved_balance,balance_coverage,balance_observed_at_utc," +
        "from_utc,to_exclusive_utc,time_zone,range_from_utc,range_to_exclusive_utc,dataset,revision,fence";

    private static Task<bool> ValidateMoneyCsvAsync(LedgerReader reader, MoneyFlowSnapshot current, CancellationToken token)
        => reader.ReadAsync(db =>
        {
            if (current.Wallet != new LedgerDomain("character",reader.Character.ContentId,2000) ||
                current.Dataset != LedgerSchema.Validate(db,reader.Character,reader.Purpose) ||
                current.Revision != LedgerReader.Revision(db) || current.Fence < 0 ||
                current.Fence > LedgerWriter.MaximumCommit(db) || !current.Range.IsValid)
                throw new InvalidOperationException("Saved money source changed. Refresh before exporting.");
            return true;
        }, token);

    /// <summary>Write the exact applied report. Summaries and comparisons already have all
    /// their rows. Charts re-read bounded windows starting at the latest one in the same fence.</summary>
    internal static async Task<long> ExportMoneyCsvAsync(LedgerReader reader, MoneyCsvSnapshot snapshot,
        string destination, IProgress<StatisticsExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var current = snapshot.Current;
        var trend = snapshot.Trend;
        var pair = snapshot.Comparison;
        var calendar = trend is null ? snapshot.Zone : TimeZoneInfo.FromSerializedString(trend.CalendarRules);
        if (trend is not null && (calendar.Id != trend.TimeZone || !trend.Matches(current) ||
                trend.Period != snapshot.Request.Period || trend.SelectedSource is not null) ||
            pair is not null && !ReferenceEquals(pair.Current,current) ||
            (trend is not null) != (snapshot.Request.Kind == MoneyCsvKind.Trend) ||
            (pair is not null) != (snapshot.Request.Kind == MoneyCsvKind.Comparison) ||
            !Enum.IsDefined(snapshot.Request.Kind) ||
            snapshot.Request.Source is { } cause && (trend is null || !current.Sources.Any(row => row.Cause == cause)))
            throw new ArgumentException("Inconsistent money report selection.");

        await ValidateMoneyCsvAsync(reader,current,cancellationToken).ConfigureAwait(false);
        destination = Path.GetFullPath(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            long count;
            await using (var stream = new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
            await using (var csv = new StreamWriter(stream,new UTF8Encoding(true)))
            {
                var output = new MoneyCsvWriter(csv,snapshot,calendar,cancellationToken);
                await csv.WriteLineAsync(MoneyCsvHeader).ConfigureAwait(false);
                if (trend is not null)
                    await output.WriteTrendAsync(reader,trend,progress).ConfigureAwait(false);
                else
                    await output.WriteSummaryAsync(progress).ConfigureAwait(false);
                count = output.Count;
                await csv.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(true);
            }
            await ValidateMoneyCsvAsync(reader,current,cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary,destination,false);
            return count;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private sealed class MoneyCsvWriter(StreamWriter csv, MoneyCsvSnapshot snapshot, TimeZoneInfo calendar, CancellationToken token)
    {
        private bool Estimates => snapshot.Request.IncludeEstimates;
        internal long Count { get; private set; }

        private bool Included(MoneySourceRow row) => row.Income(Estimates) != 0 || row.Expense(Estimates) != 0;

        internal async Task WriteSummaryAsync(IProgress<StatisticsExportProgress>? progress)
        {
            var current = snapshot.Current;
            var pair = snapshot.Comparison;
            var causes = (pair is null ? current.Sources.AsEnumerable() : current.Sources.Concat(pair.Previous.Sources))
                .Where(Included).Select(r => r.Cause).Distinct().Order().ToArray();
            var pages = 0;
            async Task WritePeriodAsync(MoneyFlowSnapshot side, string name)
            {
                await WriteAsync(side,name,null,null,null).ConfigureAwait(false);
                foreach (var cause in causes)
                    await WriteAsync(side,name,cause,null,null).ConfigureAwait(false);
                progress?.Report(new(Count,++pages,side.Range.FromUtc,side.Range.ToUtc));
                token.ThrowIfCancellationRequested();
            }
            if (pair is not null) await WritePeriodAsync(pair.Previous,"Previous").ConfigureAwait(false);
            await WritePeriodAsync(current,"Selected").ConfigureAwait(false);
        }

        internal async Task WriteTrendAsync(LedgerReader reader, MoneyTrendSnapshot trend,
            IProgress<StatisticsExportProgress>? progress)
        {
            var end = trend.Range.ToUtc;
            var pages = 0;
            var totals = new Dictionary<FlowCause,MoneySourceRow>();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var page = await reader.MoneyTrendAsync(trend.Range,trend.Period,calendar,end,trend.Fence,
                    trend.Dataset,trend.Revision,token).ConfigureAwait(false);
                if (!page.Matches(snapshot.Current) || page.Points.IsDefaultOrEmpty || page.WindowToUtc != end ||
                    page.WindowFromUtc >= end || page.WindowFromUtc < trend.Range.FromUtc)
                    throw new InvalidDataException("Invalid saved money chart boundary.");
                var sources = page.Sources.ToLookup(row => row.FromUtc);
                foreach (var point in page.Points.Reverse())
                {
                    token.ThrowIfCancellationRequested();
                    if (point.ToUtc != end || point.FromUtc >= end)
                        throw new InvalidDataException("Saved money chart intervals are not contiguous.");
                    end = point.FromUtc;
                    var rows = sources[point.FromUtc].ToArray();
                    var side = new MoneyFlowSnapshot(page.Dataset,page.Revision,page.Fence,
                        new(point.FromUtc,point.ToUtc),page.Wallet,null,null,null,
                        [..rows.Select(r => new MoneySourceRow(r.Cause,r.Amounts.ConfirmedIncome,r.Amounts.ConfirmedExpense,
                            r.Amounts.EstimatedIncome,r.Amounts.EstimatedExpense))],
                        point.ObservedNet,point.UnresolvedIn,point.UnresolvedOut,point.BaselineValues,
                        point.UnappliedValues,point.GapRecords,point.UnprovenQuantityValues);
                    foreach (var source in side.Sources)
                    {
                        totals.TryGetValue(source.Cause,out var prior);
                        checked
                        {
                            totals[source.Cause] = new(source.Cause,
                                source.ConfirmedIncome + (prior?.ConfirmedIncome ?? 0),
                                source.ConfirmedExpense + (prior?.ConfirmedExpense ?? 0),
                                source.EstimatedIncome + (prior?.EstimatedIncome ?? 0),
                                source.EstimatedExpense + (prior?.EstimatedExpense ?? 0));
                        }
                    }
                    if (snapshot.Request.Source is { } selected)
                    {
                        var legs = rows.SingleOrDefault(r => r.Cause == selected)?.LegCount(Estimates) ?? 0;
                        await WriteAsync(side,"Interval",selected,null,legs).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteAsync(side,"Interval",null,point.ComparedValues,rows.Sum(r => r.LegCount(Estimates)))
                            .ConfigureAwait(false);
                        foreach (var row in rows)
                            if (row.LegCount(Estimates) > 0)
                                await WriteAsync(side,"Interval",row.Cause,null,row.LegCount(Estimates)).ConfigureAwait(false);
                    }
                }
                progress?.Report(new(Count,++pages,page.WindowFromUtc,page.WindowToUtc));
                token.ThrowIfCancellationRequested();
                if (end != page.WindowFromUtc || page.OlderWindowToUtc != (end == trend.Range.FromUtc ? (DateTimeOffset?)null : end))
                    throw new InvalidDataException("Saved money chart windows are not contiguous.");
                if (page.OlderWindowToUtc is null) break;
            }
            if (!totals.Values.OrderBy(r => r.Cause).SequenceEqual(snapshot.Current.Sources.OrderBy(r => r.Cause)))
                throw new InvalidDataException("Interval amounts no longer match the saved source summary.");
        }

        private static string AtUtc(DateTimeOffset value) => Text(value.ToUniversalTime().ToString("O",CultureInfo.InvariantCulture));
        private string Local(DateTimeOffset value) => Text(TimeZoneInfo.ConvertTime(value,calendar).ToString("O",CultureInfo.InvariantCulture));
        private static string DecimalValue(decimal number) => number.ToString(CultureInfo.InvariantCulture);
        private static string Share(long amount, long total) => total > 0 ? DecimalValue((decimal)amount / total) : "";

        private MoneyTrendAmounts ReadAmounts(MoneyFlowSnapshot side, FlowCause? cause)
        {
            if (cause is null)
                return new(side.Income(false),side.Expense(false),
                    Estimates ? side.Sources.Sum(r => r.EstimatedIncome) : 0,
                    Estimates ? side.Sources.Sum(r => r.EstimatedExpense) : 0);
            var row = side.Sources.SingleOrDefault(r => r.Cause == cause);
            return row is null ? new(0,0,0,0) : new(row.ConfirmedIncome,row.ConfirmedExpense,
                Estimates ? row.EstimatedIncome : 0,Estimates ? row.EstimatedExpense : 0);
        }

        private async Task WriteAsync(MoneyFlowSnapshot side, string sideName, FlowCause? cause,
            long? comparedValues, long? classifiedLegs)
        {
            token.ThrowIfCancellationRequested();
            var request = snapshot.Request;
            var pair = snapshot.Comparison;
            var current = snapshot.Current;
            var isWallet = cause is null;
            var active = MoneyComparison.HasActivity(side);
            var values = ReadAmounts(side,cause);
            var income = values.Income(Estimates);
            var expense = values.Expense(Estimates);
            var net = values.Net(Estimates);
            // A source-only chart explicitly measures eligible saved legs per bucket. It
            // cannot establish that the wallet was observed, nor that its balance was zero.
            var showAmounts = active || request.Source is not null;
            var showShare = !isWallet && showAmounts && request.Source is null;
            var status = isWallet ? MoneyComparison.Incomplete(side) ? "Incomplete" :
                active ? "Recorded" : side.BaselineValues != 0 ? "BaselineOnly" : "NoActivity"
                : !showAmounts ? "NoActivity" : income != 0 || expense != 0 ? "Recorded" : "NoClassifiedAmount";
            var compareStatus = pair is null ? "" : pair.CanCalculateChange ? "Comparable" :
                MoneyComparison.Incomplete(pair.Previous) || MoneyComparison.Incomplete(pair.Current) ? "Incomplete" : "NoActivity";
            var prior = pair is { CanCalculateChange: true } && ReferenceEquals(side,current)
                ? ReadAmounts(pair.Previous,cause) : null;
            var latest = isWallet && request.Kind == MoneyCsvKind.Sources;
            var lastKnown = latest && current.BalanceCoverage == DomainCoverage.LastKnown;
            string Amount(long value) => showAmounts ? Number(value) : "";
            string Evidence(long value) => isWallet ? Number(value) : "";

            await csv.WriteLineAsync(string.Join(',',new[]
            {
                Text(request.Kind.ToString()),Text(isWallet ? "Wallet" : "Source"),Text(request.Period?.ToString() ?? ""),
                Text(sideName),Text(cause?.ToString() ?? ""),Estimates ? "1" : "0",Local(side.Range.FromUtc),Local(side.Range.ToUtc),
                Amount(income),Amount(expense),Amount(net),Amount(values.ConfirmedIncome),Amount(values.ConfirmedExpense),
                Estimates ? Amount(values.EstimatedIncome) : "",Estimates ? Amount(values.EstimatedExpense) : "",
                showShare ? Share(income,side.Income(Estimates)) : "",showShare ? Share(expense,side.Expense(Estimates)) : "",
                prior is null ? "" : DecimalValue((decimal)income-prior.Income(Estimates)),
                prior is null ? "" : DecimalValue((decimal)expense-prior.Expense(Estimates)),
                prior is null ? "" : DecimalValue((decimal)net-prior.Net(Estimates)),
                isWallet ? NullableNumber(side.ObservedNet) : "",
                isWallet && side.ObservedNet is { } observed ? DecimalValue((decimal)observed-net) : "",
                isWallet && active ? Number(side.UnresolvedIn) : "",isWallet && active ? Number(side.UnresolvedOut) : "",
                NullableNumber(comparedValues),Evidence(side.BaselineValues),Evidence(side.UnappliedValues),
                Evidence(side.UnprovenQuantityValues),Evidence(side.GapRecords),NullableNumber(classifiedLegs),
                Text(status),Text(compareStatus),Text(pair?.Periods.Basis.ToString() ?? ""),
                lastKnown ? NullableNumber(current.LastBalance) : "",Text(latest ? current.BalanceCoverage?.ToString() ?? "" : ""),
                lastKnown && current.BalanceAt is { } at ? AtUtc(at) : "",
                AtUtc(side.Range.FromUtc),AtUtc(side.Range.ToUtc),Text(calendar.Id),
                AtUtc(current.Range.FromUtc),AtUtc(current.Range.ToUtc),Text(current.Dataset.ToString("N")),
                Text(current.Revision.ToString("N")),Number(current.Fence)
            })).ConfigureAwait(false);
            Count++;
        }
    }
}
