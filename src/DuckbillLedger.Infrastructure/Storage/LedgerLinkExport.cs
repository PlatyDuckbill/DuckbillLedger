using System.Text;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public static partial class LedgerDataManagement
{
    public static async Task<long> ExportLinksCsvAsync(LedgerReader reader, HistoryFilter filter, UserLinkPage snapshot,
        string destination, CancellationToken cancellationToken = default, IProgress<StatisticsExportProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        destination = Path.GetFullPath(destination); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            long count = 0; var pages = 0;
            var page = await reader.LinksAsync(filter, snapshot.Query, fence: snapshot.Fence, dataset: snapshot.Dataset,
                revision: snapshot.Revision, cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await using (var csv = new StreamWriter(stream, new UTF8Encoding(true)))
            {
                await csv.WriteLineAsync("dataset,revision,fence,first_commit,first_observation,first_observed_utc,second_commit,second_observation,second_observed_utc,user_relation,active,user_note,user_link_commit,user_edited_utc").ConfigureAwait(false);
                while (true)
                {
                    foreach (var row in page.Items)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await csv.WriteLineAsync(string.Join(',', new[] { Text(page.Dataset.ToString("N")), Text(page.Revision.ToString("N")), Number(page.Fence),
                            Number(row.First.Commit), Text(row.First.Id.ToString()), Text(row.First.ObservedAt.ToString("O")),
                            Number(row.Second.Commit), Text(row.Second.Id.ToString()), Text(row.Second.ObservedAt.ToString("O")),
                            Text(row.Kind.ToString()), Number(row.Active ? 1 : 0), Text(row.Note), Number(row.Commit), Text(row.SavedAt.ToString("O")) })).ConfigureAwait(false);
                        count++;
                    }
                    progress?.Report(new(count, ++pages, filter.Range.FromUtc, filter.Range.ToUtc));
                    if (page.NextBeforeCommit is null) break;
                    page = await reader.LinksAsync(filter, snapshot.Query, beforeCommit: page.NextBeforeCommit, fence: snapshot.Fence,
                        dataset: snapshot.Dataset, revision: snapshot.Revision, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                await csv.FlushAsync(cancellationToken).ConfigureAwait(false); stream.Flush(true);
            }
            await reader.ReadAsync(db =>
            {
                if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != snapshot.Dataset || LedgerReader.Revision(db) != snapshot.Revision)
                    throw new InvalidOperationException("Link source changed during export.");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested(); File.Move(temporary, destination, false); return count;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
