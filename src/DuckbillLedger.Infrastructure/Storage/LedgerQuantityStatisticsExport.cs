using System.Text;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public static partial class LedgerDataManagement
{
    public static async Task<long> ExportQuantityStatisticsCsvAsync(LedgerReader reader, HistoryFilter filter, QuantityStatisticsPage snapshot,
        string destination, IProgress<StatisticsExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var calendar = TimeZoneInfo.FromSerializedString(snapshot.CalendarRules);
        if (calendar.Id != snapshot.TimeZone) throw new ArgumentException("Quantity calendar does not match the snapshot.");
        destination = Path.GetFullPath(destination); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            var page = await reader.QuantityStatisticsAsync(filter, snapshot.Period, calendar, fence: snapshot.Fence,
                dataset: snapshot.Dataset, revision: snapshot.Revision, cancellationToken: cancellationToken).ConfigureAwait(false);
            long count = 0; var pages = 0;
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await using (var csv = new StreamWriter(stream, new UTF8Encoding(true)))
            {
                await csv.WriteLineAsync("dataset,revision,fence,period,time_zone,from_utc,to_exclusive_utc,from_local,to_exclusive_local,asset,name,currency,observed_net,compared_values,baseline_values,unapplied_values,observed_domains,gap_records,missing_labels").ConfigureAwait(false);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var row in page.Rows)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await csv.WriteLineAsync(string.Join(',', new[]
                        {
                            Text(page.Dataset.ToString("N")), Text(page.Revision.ToString("N")), Number(page.Fence), Text(page.Period.ToString()), Text(page.TimeZone),
                            Text(row.FromUtc.ToString("O")), Text(row.ToUtc.ToString("O")), Text(row.FromLocal.ToString("O")), Text(row.ToLocal.ToString("O")),
                            Text(LedgerKeys.Asset(row.Asset)), Text(row.Name), row.IsCurrency is { } currency ? currency ? "1" : "0" : "",
                            NullableNumber(row.ObservedNet), Number(row.ComparedValues), Number(row.BaselineValues), Number(row.UnappliedValues),
                            Number(row.Domains), Number(row.GapRecords), Number(row.MissingLabels),
                        })).ConfigureAwait(false);
                        count++;
                    }
                    progress?.Report(new(count, ++pages, page.WindowFromUtc, page.WindowToUtc));
                    cancellationToken.ThrowIfCancellationRequested();
                    if (page.Next is null && page.OlderWindowToUtc is null) break;
                    page = await reader.QuantityStatisticsAsync(filter, snapshot.Period, calendar, cursor: page.Next,
                        windowToUtc: page.Next is not null ? page.WindowToUtc : page.OlderWindowToUtc,
                        fence: snapshot.Fence, dataset: snapshot.Dataset, revision: snapshot.Revision, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                await csv.FlushAsync(cancellationToken).ConfigureAwait(false); stream.Flush(true);
            }
            await reader.ReadAsync(db =>
            {
                if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != snapshot.Dataset || LedgerReader.Revision(db) != snapshot.Revision)
                    throw new InvalidOperationException("Quantity source changed during export.");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, false); return count;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
