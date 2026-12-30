using System.Text;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public static partial class LedgerDataManagement
{
    public static async Task<long> ExportEquipmentCsvAsync(LedgerReader reader, EquipmentHistoryPage snapshot, string destination,
        IProgress<StatisticsExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        destination = Path.GetFullPath(destination); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            var page = await reader.EquipmentAsync(snapshot.Range, fence: snapshot.Fence, dataset: snapshot.Dataset,
                revision: snapshot.Revision, pageSize: 200, cancellationToken: cancellationToken, domain: snapshot.Selection).ConfigureAwait(false);
            long count = 0; var pages = 0;
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await using (var csv = new StreamWriter(stream, new UTF8Encoding(true)))
            {
                await csv.WriteLineAsync("dataset,revision,fence,commit,observed_utc,domain,epoch,baseline,available,applied,reason,slot,asset,materia_ids,materia_grades,stains,glamour_id,slot_kind").ConfigureAwait(false);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var row in page.Rows)
                    {
                        var prefix = new[] { Text(page.Dataset.ToString("N")), Text(page.Revision.ToString("N")), Number(page.Fence), Number(row.Commit),
                            Text(row.ObservedAt.ToString("O")), Text(row.Domain.ToString()), Number(row.Epoch), row.IsBaseline ? "1" : "0",
                            row.Available ? "1" : "0", row.Applied ? "1" : "0", Text(row.Reason) };
                        var slots = row.Original?.Slots ?? [];
                        foreach (var slot in slots)
                        {
                            cancellationToken.ThrowIfCancellationRequested(); var attributes = slot.Attributes;
                            await csv.WriteLineAsync(string.Join(',', prefix.Concat(new[] { Number(slot.Slot), Text(slot.Asset is { } a ? LedgerKeys.Asset(a) : ""),
                                Text(attributes is null || attributes.Materia.IsDefault ? "" : string.Join(';', attributes.Materia)), Text(attributes is null || attributes.Grades.IsDefault ? "" : string.Join(';', attributes.Grades)),
                                Text(attributes is null || attributes.Stains.IsDefault ? "" : string.Join(';', attributes.Stains)), attributes is null ? "" : Number(attributes.GlamourId),
                                Text(slot.IsNonEquipment ? "NonEquipment" : slot.Asset is null ? "Empty" : "Asset") }))).ConfigureAwait(false);
                            count++;
                        }
                        if (slots.IsEmpty) { await csv.WriteLineAsync(string.Join(',', prefix.Concat(new[] { "", "", "", "", "", "", Text("Unavailable") }))).ConfigureAwait(false); count++; }
                    }
                    progress?.Report(new(count, ++pages, snapshot.Range.FromUtc, snapshot.Range.ToUtc));
                    cancellationToken.ThrowIfCancellationRequested();
                    if (page.Next is null) break;
                    page = await reader.EquipmentAsync(snapshot.Range, page.Next, snapshot.Fence, snapshot.Dataset, snapshot.Revision, 200, cancellationToken, snapshot.Selection).ConfigureAwait(false);
                }
                await csv.FlushAsync(cancellationToken).ConfigureAwait(false); stream.Flush(true);
            }
            await reader.ReadAsync(db =>
            {
                if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != snapshot.Dataset || LedgerReader.Revision(db) != snapshot.Revision)
                    throw new InvalidOperationException("Equipment source changed during export.");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested(); File.Move(temporary, destination, false); return count;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
