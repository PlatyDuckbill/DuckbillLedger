using System.Text;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public static partial class LedgerDataManagement
{
    public static async Task<long> ExportAnnotationComparisonCsvAsync(LedgerReader reader, HistoryFilter filter,
        UserClassificationComparison snapshot, string destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var prepared = await reader.AnnotationComparisonAsync(filter, snapshot.Query, snapshot.Fence, snapshot.Dataset, snapshot.Revision, cancellationToken).ConfigureAwait(false);
        destination = Path.GetFullPath(destination); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await using (var csv = new StreamWriter(stream, new UTF8Encoding(true)))
            {
                await csv.WriteLineAsync("dataset,revision,fence,from_utc,to_exclusive_utc,classification_filter,note_filter,include_cleared,user_classification,original_confidence,records,with_note,with_gap,with_applied_comparison,with_applied_baseline_value,with_unapplied_quantity,item_filter,location_filter,confidence_filter,gaps_only").ConfigureAwait(false);
                foreach (var row in prepared.Rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await csv.WriteLineAsync(string.Join(',', new[] { Text(prepared.Dataset.ToString("N")), Text(prepared.Revision.ToString("N")), Number(prepared.Fence),
                        Text(filter.Range.FromUtc.ToString("O")), Text(filter.Range.ToUtc.ToString("O")), Text(prepared.Query.Classification?.ToString() ?? "all"),
                        Text(prepared.Query.Contains), Number(prepared.Query.IncludeCleared ? 1 : 0), Text(row.Classification.ToString()), Text(row.OriginalConfidence.ToString()),
                        Number(row.Records), Number(row.WithNote), Number(row.WithGap), Number(row.WithAppliedComparison), Number(row.WithAppliedBaselineValue), Number(row.WithUnappliedQuantity),
                        Text(filter.ItemId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""), Text(filter.Domain ?? ""), Text(filter.Confidence?.ToString() ?? "all"), Number(filter.GapsOnly ? 1 : 0) })).ConfigureAwait(false);
                }
                await csv.FlushAsync(cancellationToken).ConfigureAwait(false); stream.Flush(true);
            }
            await reader.ReadAsync(db =>
            {
                if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != prepared.Dataset || LedgerReader.Revision(db) != prepared.Revision)
                    throw new InvalidOperationException("Classification comparison source changed during export.");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested(); File.Move(temporary, destination, false); return prepared.Rows.Sum(row => row.Records);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
