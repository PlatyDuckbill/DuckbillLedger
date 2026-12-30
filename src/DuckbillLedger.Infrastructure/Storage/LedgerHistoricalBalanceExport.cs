using System.Text;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public static partial class LedgerDataManagement
{
    public static async Task<long> ExportHistoricalBalancesCsvAsync(LedgerReader reader, HistoricalBalancePage snapshot,
        string destination, IProgress<StatisticsExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var calendar = TimeZoneInfo.FromSerializedString(snapshot.CalendarRules);
        if (calendar.Id != snapshot.TimeZone) throw new ArgumentException("Historical calendar does not match the snapshot.");
        destination = Path.GetFullPath(destination); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            var page = await reader.ReadBalanceWindowAsync(snapshot, calendar, null, cancellationToken).ConfigureAwait(false);
            long count = 0; var pages = 0;
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await using (var csv = new StreamWriter(stream, new UTF8Encoding(true)))
            {
                await csv.WriteLineAsync("dataset,revision,fence,asset,domain,period,time_zone,as_of_exclusive_utc,as_of_exclusive_local,quantity,status,observed_at,commit,name,currency,baseline").ConfigureAwait(false);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Newest first. The seed shared by two windows belongs to the older window.
                    foreach (var row in page.Points.Reverse())
                    {
                        if (page.OlderWindowToUtc is not null && row.AsOfUtc == page.WindowFromUtc) continue;
                        cancellationToken.ThrowIfCancellationRequested();
                        await csv.WriteLineAsync(string.Join(',', new[]
                        {
                            Text(page.Dataset.ToString("N")), Text(page.Revision.ToString("N")), Number(page.Fence),
                            Text(LedgerKeys.Asset(page.Asset)), Text(page.Domain.ToString()), Text(page.Period.ToString()), Text(page.TimeZone),
                            Text(row.AsOfUtc.ToString("O")), Text(row.AsOfLocal.ToString("O")), NullableNumber(row.Quantity), Text(row.Status.ToString()),
                            Text(row.ObservedAt?.ToString("O") ?? ""), NullableNumber(row.Commit), Text(row.Name),
                            row.IsCurrency is { } currency ? currency ? "1" : "0" : "", row.IsBaseline ? "1" : "0",
                        })).ConfigureAwait(false);
                        count++;
                    }
                    progress?.Report(new(count, ++pages, page.WindowFromUtc, page.WindowToUtc));
                    cancellationToken.ThrowIfCancellationRequested();
                    if (page.OlderWindowToUtc is null) break;
                    page = await reader.ReadBalanceWindowAsync(snapshot, calendar, page.OlderWindowToUtc, cancellationToken).ConfigureAwait(false);
                }
                await csv.FlushAsync(cancellationToken).ConfigureAwait(false); stream.Flush(true);
            }
            await reader.ReadAsync(db =>
            {
                if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != snapshot.Dataset || LedgerReader.Revision(db) != snapshot.Revision)
                    throw new InvalidOperationException("Historical balance source changed during export.");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested(); File.Move(temporary, destination, false); return count;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
