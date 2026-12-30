using System.Text;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public static partial class LedgerDataManagement
{
    public static async Task<long> ExportAnnotationsCsvAsync(LedgerReader reader, HistoryFilter filter, UserAnnotationPage snapshot,
        string destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        destination = Path.GetFullPath(destination); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            long count = 0;
            var page = await reader.AnnotationsAsync(filter, snapshot.Query, fence: snapshot.Fence, dataset: snapshot.Dataset,
                revision: snapshot.Revision, cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await using (var csv = new StreamWriter(stream, new UTF8Encoding(true)))
            {
                await csv.WriteLineAsync("dataset,record_commit,observation,observed_utc,user_classification,user_note,user_edited_utc,user_annotation_commit").ConfigureAwait(false);
                while (true)
                {
                    foreach (var row in page.Items)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await csv.WriteLineAsync(string.Join(',', new[] { Text(page.Dataset.ToString("N")), Number(row.Record.Commit), Text(row.Record.Id.ToString()),
                            Text(row.Record.ObservedAt.ToString("O")), Text(row.Annotation.Classification.ToString()), Text(row.Annotation.Note),
                            Text(row.Annotation.SavedAt.ToString("O")), Number(row.Annotation.Commit) })).ConfigureAwait(false);
                        count++;
                    }
                    if (page.NextBeforeCommit is null) break;
                    page = await reader.AnnotationsAsync(filter, snapshot.Query, beforeCommit: page.NextBeforeCommit, fence: snapshot.Fence,
                        dataset: snapshot.Dataset, revision: snapshot.Revision, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                await csv.FlushAsync(cancellationToken).ConfigureAwait(false); stream.Flush(true);
            }
            // Validate the original source again before publishing even a one-page export.
            await reader.ReadAsync(db =>
            {
                if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != snapshot.Dataset || LedgerReader.Revision(db) != snapshot.Revision)
                    throw new InvalidOperationException("Annotation source changed during export.");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, false); return count;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
