using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed record BackupManifest(int Format, int Schema, Guid Dataset, string CharacterId, int Region,
    LedgerPurpose Purpose, long LastCommit, long Observations, string Sha256, DateTimeOffset CreatedAt, string? PreferencesJson);
public sealed record BackupResult(string Directory, BackupManifest Manifest);
public sealed record BackupProgress(int CopiedPages, int TotalPages);
public sealed record RestorePreview(string BackupDirectory, Guid Dataset, Guid CurrentRevision, long BackupCommit, long CurrentCommit,
    long RemovedObservations, DateTimeOffset? RemovedFrom, DateTimeOffset? RemovedTo, string BackupSha256);
public sealed record RestoreResult(string PreservedOriginal, long RestoredCommit);

public static partial class LedgerDataManagement
{
    public static Task<long> ExportCsvAsync(LedgerReader reader, HistoryFilter filter, string destination,
        CancellationToken cancellationToken = default) => ExportOriginalsAsync(reader, filter, null, destination, null, cancellationToken);

    /// <summary>Export the complete query from its first page, using the displayed ledger revision and fence.</summary>
    public static Task<long> ExportCsvAsync(LedgerReader reader, HistoryFilter filter, HistoryPage snapshot, string destination,
        IProgress<StatisticsExportProgress>? progress = null, CancellationToken cancellationToken = default) =>
        ExportOriginalsAsync(reader, filter, snapshot ?? throw new ArgumentNullException(nameof(snapshot)), destination, progress, cancellationToken);

    private static async Task<long> ExportOriginalsAsync(LedgerReader reader, HistoryFilter filter, HistoryPage? snapshot,
        string destination, IProgress<StatisticsExportProgress>? progress, CancellationToken cancellationToken)
    {
        LedgerReader.ValidateFilter(filter);
        destination = Path.GetFullPath(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            long rows = 0; var pages = 0;
            var page = await reader.HistoryAsync(filter, fence: snapshot?.Fence, dataset: snapshot?.Dataset,
                revision: snapshot?.Revision, cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await using (var csv = new StreamWriter(stream, new UTF8Encoding(true)))
            {
                await csv.WriteLineAsync("dataset,commit,observation,observed_utc,observed_local,occurred_utc,record_kind,leg_kind,domain,asset,name,currency,before,after,quantity,quantity_verified,cause_confidence,gap,evidence,user_classification,user_note,user_annotation_commit,user_edited_utc").ConfigureAwait(false);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var details = await reader.ReadAsync(db =>
                    {
                        if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != page.Dataset)
                            throw new InvalidOperationException("Dataset changed during export.");
                        if (LedgerReader.Revision(db) != page.Revision) throw new InvalidOperationException("Database restored during export; retry.");
                        return page.Items.Select(i => LedgerReader.Detail(db, i.Commit, page.Fence)).ToArray();
                    }, cancellationToken).ConfigureAwait(false);
                    foreach (var detail in details)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (detail.UnreadableOriginal)
                            throw new InvalidDataException($"Original #{detail.Item.Commit} cannot be exported completely.");
                        var e = detail.Original;
                        var annotation = detail.Annotations?.Latest;
                        var annotationFields = new[] { Text(annotation?.Classification.ToString() ?? ""), Text(annotation?.Note ?? ""),
                            NullableNumber(annotation?.Commit), Text(annotation?.SavedAt.ToString("O") ?? "") };
                        var prefix = new[] { Text(page.Dataset.ToString("N")), Number(detail.Item.Commit), Text(detail.Item.Id.ToString()),
                            Text(detail.Item.ObservedAt.ToString("O")), Text(detail.Item.ObservedAt.ToLocalTime().ToString("O")),
                            Text(e?.OccurredAt?.ToString("O") ?? ""), Text(detail.Item.Kind) };
                        var count = 0;
                        if (e is not null)
                        {
                            for (var i = 0; i < e.Updates.Length; i++)
                            {
                                var update = e.Updates[i];
                                var proof = detail.UpdateEvidence[i];
                                var kind = proof.IsBaseline switch { true => "baseline", false => "balance", null => "" };
                                for (var j = 0; j < update.Values.Length; j++)
                                {
                                    var value = update.Values[j];
                                    var evidence = proof.Values[j];
                                    await csv.WriteLineAsync(string.Join(',', prefix.Concat(new[] { Text(kind),
                                        Text(update.Domain.ToString()), Text(LedgerKeys.Asset(value.Asset)), Text(value.Name), EvidenceFlag(evidence.IsCurrency),
                                        NullableNumber(value.Before), Number(value.After), "", EvidenceFlag(evidence.Applied), "", detail.Item.HasGap ? "1" : "0", Text(e.Evidence) }).Concat(annotationFields))).ConfigureAwait(false);
                                    count++; rows++;
                                }
                            }
                            for (var i = 0; i < e.Flows.Length; i++)
                            {
                                var flow = e.Flows[i];
                                var proof = detail.FlowEvidence[i];
                                var direction = flow.Kind is FlowKind.Transfer or FlowKind.Conversion
                                    ? proof.IsOutflow switch { true => ":out", false => ":in", null => "" } : "";
                                await csv.WriteLineAsync(string.Join(',', prefix.Concat(new[] { Text(flow.Kind + direction), Text(flow.Domain.ToString()),
                                    Text(LedgerKeys.Asset(flow.Asset)), Text(flow.Name), EvidenceFlag(proof.IsCurrency), "", "", Number(flow.Quantity),
                                    EvidenceFlag(proof.Verified), Text(flow.Confidence.ToString()), detail.Item.HasGap ? "1" : "0", Text(flow.Evidence) }).Concat(annotationFields))).ConfigureAwait(false);
                                count++; rows++;
                            }
                        }
                        if (count == 0)
                        {
                            await csv.WriteLineAsync(string.Join(',', prefix.Concat(new[] { "", "", "", "", "", "", "", "", "0", "", detail.Item.HasGap ? "1" : "0", Text(detail.Item.Evidence) }).Concat(annotationFields))).ConfigureAwait(false);
                            rows++;
                        }
                    }
                    progress?.Report(new(rows, ++pages, filter.Range.FromUtc, filter.Range.ToUtc));
                    cancellationToken.ThrowIfCancellationRequested();
                    if (page.Next is null) break;
                    page = await reader.HistoryAsync(filter, cursor: page.Next, fence: page.Fence, dataset: page.Dataset, revision: page.Revision, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                await csv.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(true);
            }
            await reader.ReadAsync(db =>
            {
                if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != page.Dataset ||
                    LedgerReader.Revision(db) != page.Revision || LedgerWriter.MaximumCommit(db) < page.Fence)
                    throw new InvalidOperationException("Original history source changed during export.");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, false);
            return rows;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string EvidenceFlag(bool? flag) => flag switch { true => "1", false => "0", null => "" };
    private static string Number(long number) => number.ToString(CultureInfo.InvariantCulture);
    private static string NullableNumber(long? number) => number is null ? "" : Number(number.Value);
    internal static string Text(string value)
    {
        var first = 0;
        while (first < value.Length && (char.IsWhiteSpace(value[first]) || char.IsControl(value[first]) || value[first] == '\ufeff')) first++;
        if (first < value.Length && value[first] is '=' or '+' or '-' or '@' || value.Length > 0 && char.IsControl(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public static Task<BackupResult> BackupAsync(LedgerReader reader, string destinationDirectory,
        IProgress<BackupProgress>? progress = null, string? preferencesJson = null, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            if (preferencesJson?.Length > 8192) throw new ArgumentException("Backup preference snapshot exceeds limit.", nameof(preferencesJson));
            var destination = Path.GetFullPath(destinationDirectory);
            if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("Backup destination already exists.");
            var temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(temporary);
            try
            {
                var database = Path.Combine(temporary, "ledger.db");
                using (var source = SqliteRuntime.Open(reader.DatabasePath, true))
                using (var target = SqliteRuntime.Open(database, false))
                {
                    using var registration = SqliteRuntime.ObserveCancellation(target, cancellationToken);
                    LedgerSchema.Validate(source, reader.Character, reader.Purpose);
                    using var backup = raw.sqlite3_backup_init(target.Handle, "main", source.Handle, "main");
                    if (backup is null) throw new IOException("Could not start SQLite online backup.");
                    var timer = Stopwatch.StartNew();
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var result = raw.sqlite3_backup_step(backup, 128);
                        progress?.Report(new(raw.sqlite3_backup_pagecount(backup) - raw.sqlite3_backup_remaining(backup), raw.sqlite3_backup_pagecount(backup)));
                        if (result == raw.SQLITE_DONE) break;
                        if (result != raw.SQLITE_OK && result != raw.SQLITE_BUSY && result != raw.SQLITE_LOCKED)
                            throw new IOException($"SQLite backup step failed: {result}.");
                        if (timer.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Backup paused by continuous writes/locks; retry later.");
                        await Task.Delay(result == raw.SQLITE_OK ? 2 : 20, cancellationToken).ConfigureAwait(false);
                    }
                }
                Guid dataset;
                long commit, count;
                using (var target = SqliteRuntime.Open(database, false))
                {
                    using var registration = SqliteRuntime.ObserveCancellation(target, cancellationToken);
                    if (SqliteRuntime.String(target, "PRAGMA journal_mode=DELETE") != "delete")
                        throw new IOException("Backup could not be made a standalone database.");
                    SqliteRuntime.Execute(target, "PRAGMA synchronous=FULL;");
                    dataset = LedgerSchema.Validate(target, reader.Character, reader.Purpose);
                    Integrity(target);
                    commit = LedgerWriter.MaximumCommit(target);
                    count = SqliteRuntime.Long(target, "SELECT count(*) FROM Observations");
                }
                var manifest = new BackupManifest(1, LedgerSchema.Version, dataset, LedgerSchema.CharacterId(reader.Character),
                    (int)reader.Character.Region, reader.Purpose, commit, count, Hash(database, cancellationToken), DateTimeOffset.UtcNow, preferencesJson);
                await File.WriteAllTextAsync(Path.Combine(temporary, "manifest.json"), JsonSerializer.Serialize(manifest, SqliteRuntime.Json), cancellationToken).ConfigureAwait(false);
                using (var file = new FileStream(Path.Combine(temporary, "manifest.json"), FileMode.Open, FileAccess.Write)) file.Flush(true);
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(temporary, destination);
                return new BackupResult(destination, manifest);
            }
            catch (SqliteException) when (cancellationToken.IsCancellationRequested)
            { throw new OperationCanceledException(cancellationToken); }
            finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
        }, cancellationToken);

    public static Task<BackupManifest> ValidateBackupAsync(string directory, CharacterKey character, LedgerPurpose purpose,
        CancellationToken cancellationToken = default) => Task.Run(() => ValidateBackup(directory, character, purpose, cancellationToken), cancellationToken);

    private static BackupManifest ValidateBackup(string directory, CharacterKey character, LedgerPurpose purpose, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var manifest = BackupManifestFile.Read(directory, token);
        if (manifest.Format != 1 || manifest.Schema != LedgerSchema.Version || manifest.CharacterId != LedgerSchema.CharacterId(character) ||
            manifest.Region != (int)character.Region || manifest.Purpose != purpose) throw new InvalidDataException("Backup format, character or purpose mismatch.");
        var path = Path.Combine(directory, "ledger.db");
        if (File.Exists(path + "-wal") || File.Exists(path + "-shm") || File.Exists(path + "-journal"))
            throw new InvalidDataException("Backup must be a standalone closed database without sidecars.");
        if (!string.Equals(Hash(path, token), manifest.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Backup hash mismatch.");
        token.ThrowIfCancellationRequested();
        using var db = SqliteRuntime.Open(path, true);
        using var registration = SqliteRuntime.ObserveCancellation(db, token);
        try
        {
            if (LedgerSchema.Validate(db, character, purpose) != manifest.Dataset || LedgerWriter.MaximumCommit(db) != manifest.LastCommit ||
                SqliteRuntime.Long(db, "SELECT count(*) FROM Observations") != manifest.Observations) throw new InvalidDataException("Backup manifest does not describe its database.");
            Integrity(db);
            token.ThrowIfCancellationRequested();
        }
        catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        return manifest;
    }

    public static Task<RestorePreview> PreviewRestoreAsync(LedgerReader current, string directory, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var manifest = ValidateBackup(directory, current.Character, current.Purpose, cancellationToken);
            return await current.ReadAsync(db =>
            {
                var dataset = LedgerSchema.Validate(db, current.Character, current.Purpose);
                if (dataset != manifest.Dataset) throw new InvalidDataException("Different dataset; automatic merging/replacement is not supported.");
                var backupUri = new Uri(Path.GetFullPath(Path.Combine(directory, "ledger.db"))).AbsoluteUri + "?mode=ro";
                SqliteRuntime.Execute(db, "ATTACH DATABASE $backup AS restore_preview", ("$backup", backupUri));
                var sameRevision = SqliteRuntime.String(db, "SELECT revision FROM restore_preview.Metadata WHERE id=1") == LedgerReader.Revision(db).ToString("N");
                // A restore can reuse old commit numbers on a different history branch. Compare
                // stable original identities/hashes when the query revision changed.
                var missing = sameRevision ? "o.commit_id>$f" :
                    "NOT EXISTS(SELECT 1 FROM restore_preview.Observations b WHERE b.stable_id=o.stable_id AND b.hash=o.hash)";
                using var command = SqliteRuntime.Command(db, $"SELECT count(*),min(o.observed),max(o.observed) FROM Observations o WHERE {missing}",
                    sameRevision ? [("$f", manifest.LastCommit)] : []);
                using var r = command.ExecuteReader(); r.Read();
                return new RestorePreview(Path.GetFullPath(directory), dataset, LedgerReader.Revision(db), manifest.LastCommit, LedgerWriter.MaximumCommit(db),
                    r.GetInt64(0), r.IsDBNull(1) ? null : LedgerReader.At(r.GetInt64(1)), r.IsDBNull(2) ? null : LedgerReader.At(r.GetInt64(2)), manifest.Sha256);
            }, cancellationToken, uri: true).ConfigureAwait(false);
        }, cancellationToken);

    public static Task<RestoreResult> RestoreClosedAsync(LedgerReader current, RestorePreview preview,
        CancellationToken cancellationToken = default) => RestoreForChecksAsync(current, preview, null, cancellationToken);

    internal static Task<RestoreResult> RestoreForChecksAsync(LedgerReader current, RestorePreview preview, Action? afterReplacement,
        CancellationToken cancellationToken = default) => Task.Run(() =>
        {
            using var lease = LedgerWorkspace.AcquireLease(current.DatabasePath);
            var manifest = ValidateBackup(preview.BackupDirectory, current.Character, current.Purpose, cancellationToken);
            if (manifest.Dataset != preview.Dataset || manifest.LastCommit != preview.BackupCommit ||
                !string.Equals(manifest.Sha256, preview.BackupSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backup changed since preview.");
            using (var db = SqliteRuntime.Open(current.DatabasePath, false, create: false))
            {
                if (LedgerSchema.Validate(db, current.Character, current.Purpose) != preview.Dataset || LedgerWriter.MaximumCommit(db) != preview.CurrentCommit || LedgerReader.Revision(db) != preview.CurrentRevision)
                    throw new InvalidOperationException("Current data changed; preview again before replacing.");
                // SQLite, rather than manual WAL/SHM deletion, consolidates the closed original.
                using var checkpoint = SqliteRuntime.Command(db, "PRAGMA wal_checkpoint(TRUNCATE)");
                using (var result = checkpoint.ExecuteReader()) if (result.Read() && result.GetInt32(0) != 0) throw new IOException("Readers still hold the WAL; close queries and retry.");
                if (SqliteRuntime.String(db, "PRAGMA journal_mode=DELETE") != "delete") throw new IOException("Database is still in use.");
                Integrity(db);
            }
            var prepared = current.DatabasePath + ".restore-" + Guid.NewGuid().ToString("N");
            var preserved = current.DatabasePath + ".preserved-" + Guid.NewGuid().ToString("N");
            var replaced = false;
            try
            {
                File.Copy(Path.Combine(preview.BackupDirectory, "ledger.db"), prepared, false);
                if (!string.Equals(Hash(prepared, cancellationToken), manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Prepared restore copy failed verification.");
                using (var preparedDb = SqliteRuntime.Open(prepared, false))
                {
                    SqliteRuntime.Execute(preparedDb, "UPDATE Metadata SET revision=$r WHERE id=1", ("$r", Guid.NewGuid().ToString("N")));
                    Integrity(preparedDb);
                }
                cancellationToken.ThrowIfCancellationRequested();
                File.Replace(prepared, current.DatabasePath, preserved);
                replaced = true;
                afterReplacement?.Invoke();
                using (var restored = SqliteRuntime.Open(current.DatabasePath, true))
                { LedgerSchema.Validate(restored, current.Character, current.Purpose); Integrity(restored); }
                return new RestoreResult(preserved, manifest.LastCommit);
            }
            catch
            {
                if (replaced) File.Replace(preserved, current.DatabasePath, prepared);
                throw;
            }
            finally { if (File.Exists(prepared)) File.Delete(prepared); }
        }, cancellationToken);

    private static string Hash(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        int count;
        while ((count = stream.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static void Integrity(SqliteConnection db)
    {
        if (SqliteRuntime.String(db, "PRAGMA integrity_check") != "ok") throw new InvalidDataException("SQLite integrity check failed.");
        using var command = SqliteRuntime.Command(db, "PRAGMA foreign_key_check");
        using var reader = command.ExecuteReader();
        if (reader.Read()) throw new InvalidDataException("SQLite foreign key check failed.");
    }
}
