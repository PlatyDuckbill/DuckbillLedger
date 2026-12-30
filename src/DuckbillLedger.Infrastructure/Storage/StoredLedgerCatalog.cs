using System.Collections.Immutable;
using System.Globalization;
using DuckbillLedger.Core;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed record StoredLedgerCandidate(CharacterKey Character, string Path, bool Readable, long? LastCommit,
    DateTimeOffset? LastSavedAt, bool? CleanShutdown, string? Error);
public sealed record StoredLedgerCatalogSnapshot(string Root, bool RootExists, int Scanned, int Excluded, bool Truncated,
    ImmutableArray<StoredLedgerCandidate> Items);

/// <summary>Bounded read-only metadata discovery under the existing KR character-ledger root.
/// Not a full integrity/backup check. Opening a candidate still validates the normal reader path.</summary>
public static class StoredLedgerCatalog
{
    public const int MaximumDirectories = 256, MaximumItems = 100;

    public static Task<StoredLedgerCatalogSnapshot> ListAsync(string configRoot, CancellationToken token = default) => Task.Run(() =>
    {
        var paths = new LedgerPaths(configRoot);
        var root = Path.Combine(paths.RootDirectory, "kr");
        var exists = Directory.Exists(root);
        token.ThrowIfCancellationRequested();
        if (!exists && File.Exists(root)) throw new IOException("Character ledger root is a file.");
        var rows = new List<StoredLedgerCandidate>(); var scanned = 0; var excluded = 0; var truncated = false;
        if (exists)
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            token.ThrowIfCancellationRequested();
            if (scanned == MaximumDirectories) { truncated = true; break; }
            scanned++;
            var name = Path.GetFileName(directory);
            if (name.Length != 16 || !name.All(Uri.IsHexDigit) || !ulong.TryParse(name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) || id == 0)
            { excluded++; continue; }
            var character = new CharacterKey(GameRegion.Korea, id);
            var path = Path.Combine(directory, "ledger.db");
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                    File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                { excluded++; continue; }
                using var db = SqliteRuntime.Open(path, true, create: false);
                using var cancellation = SqliteRuntime.ObserveCancellation(db, token);
                using var transaction = new SqliteUnitOfWork(db, true);
                // Purpose is separate from the folder name: never offer a synthetic fixture
                // copied into a character directory as an actual character ledger.
                if (SqliteRuntime.Long(db, "PRAGMA application_id") != LedgerSchema.ApplicationId ||
                    SqliteRuntime.Long(db, "PRAGMA user_version") != LedgerSchema.Version)
                    throw new NotSupportedException("Unsupported character ledger schema.");
                var purpose = SqliteRuntime.Long(db, "SELECT coalesce((SELECT purpose FROM Metadata WHERE id=1),-1)");
                if (purpose == (int)LedgerPurpose.Offline) { excluded++; continue; }
                if (purpose != (int)LedgerPurpose.Character) throw new InvalidDataException("Unknown ledger purpose.");
                LedgerSchema.Validate(db, character, LedgerPurpose.Character);
                var commit = LedgerWriter.MaximumCommit(db);
                var saved = SqliteRuntime.Long(db, "SELECT coalesce((SELECT committed FROM Observations ORDER BY commit_id DESC LIMIT 1),0)");
                var clean = SqliteRuntime.Long(db, "SELECT coalesce((SELECT clean FROM Sessions ORDER BY rowid DESC LIMIT 1),0)");
                if (commit < 0 || saved < 0 || saved > DateTimeOffset.MaxValue.Ticks || clean is not (0 or 1))
                    throw new InvalidDataException("Invalid ledger status metadata.");
                token.ThrowIfCancellationRequested(); transaction.Commit();
                rows.Add(new(character, Path.GetFullPath(path), true, commit, saved == 0 ? null : LedgerReader.At(saved), clean == 1, null));
            }
            catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException or NotSupportedException or FormatException)
            {
                rows.Add(new(character, Path.GetFullPath(path), false, null, null, null,
                    exception.Message.Length <= 512 ? exception.Message : exception.Message[..512]));
            }
        }
        token.ThrowIfCancellationRequested();
        if (rows.Count > MaximumItems) truncated = true;
        return new StoredLedgerCatalogSnapshot(root, exists, scanned, excluded, truncated,
            rows.OrderByDescending(r => r.LastSavedAt).ThenBy(r => r.Character.ContentId).Take(MaximumItems).ToImmutableArray());
    }, token);
}
