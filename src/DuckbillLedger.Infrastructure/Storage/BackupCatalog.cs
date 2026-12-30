using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core;

namespace DuckbillLedger.Infrastructure.Storage;

public enum BackupCandidateState { Candidate, DifferentDataset, UnsupportedFormat, Invalid }
public enum DataArtifactKind { Csv, Backup, PreservedOriginal }
public sealed record DataArtifact(DataArtifactKind Kind, string Path, DateTimeOffset CompletedAt, Guid? Dataset = null);
public sealed record BackupCandidate(string Directory, BackupCandidateState State, DateTimeOffset? CreatedAt,
    long? LastCommit, long? Observations, string? Error);
public sealed record BackupCatalogSnapshot(string Root, string DatabasePath, CharacterKey Character, LedgerPurpose Purpose,
    Guid Dataset, ImmutableArray<BackupCandidate> Items, int Scanned, int Excluded, int Skipped, bool Truncated, bool RootExists);

/// <summary>Bounded, one-level, metadata-only discovery. A candidate has NOT passed database/hash
/// validation. PreviewRestore/RestoreClosed remain the authority before any replacement.</summary>
public static class BackupCatalog
{
    public const int MaximumDirectories = 500;
    public const int MaximumItems = 100;

    public static Task<BackupCatalogSnapshot> ListAsync(string root, LedgerReader source, Guid dataset,
        CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        if (dataset == Guid.Empty || !Enum.IsDefined(source.Purpose)) throw new ArgumentException("Valid source dataset and purpose required.");
        var directory = Path.GetFullPath(root);
        cancellationToken.ThrowIfCancellationRequested();
        var exists = Directory.Exists(directory);
        if (!exists && File.Exists(directory)) throw new IOException("Backup root is a file, not a directory.");
        var rows = new List<BackupCandidate>();
        var scanned = 0; var excluded = 0; var skipped = 0; var truncated = false;
        if (exists)
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (scanned >= MaximumDirectories) { truncated = true; break; }
            scanned++;
            try
            {
                // Do not follow child links or expose the writer's unfinished staging folders.
                if (Path.GetFileName(child).Contains(".partial-", StringComparison.Ordinal) ||
                    (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                var manifest = BackupManifestFile.Read(child, cancellationToken);
                if (manifest.CharacterId != LedgerSchema.CharacterId(source.Character) || manifest.Region != (int)source.Character.Region ||
                    manifest.Purpose != source.Purpose) { excluded++; continue; }
                BackupCandidateState state;
                string? error = null;
                if (manifest.Format != 1 || manifest.Schema != LedgerSchema.Version) state = BackupCandidateState.UnsupportedFormat;
                else if (manifest.Dataset == Guid.Empty || manifest.LastCommit < 0 || manifest.Observations < 0 ||
                    manifest.Sha256 is null || manifest.Sha256.Length != 64 || !manifest.Sha256.All(Uri.IsHexDigit))
                { state = BackupCandidateState.Invalid; error = "Invalid manifest identity, counters or digest encoding."; }
                else if (!File.Exists(Path.Combine(child, "ledger.db")))
                { state = BackupCandidateState.Invalid; error = "Backup database file is missing."; }
                else if (HasSidecars(child))
                { state = BackupCandidateState.Invalid; error = "Backup is not standalone: SQLite sidecars are present."; }
                else state = manifest.Dataset == dataset ? BackupCandidateState.Candidate : BackupCandidateState.DifferentDataset;
                rows.Add(new(Path.GetFullPath(child), state, manifest.CreatedAt == default ? null : manifest.CreatedAt,
                    manifest.LastCommit, manifest.Observations, error));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                rows.Add(new(Path.GetFullPath(child), BackupCandidateState.Invalid, null, null, null,
                    exception.Message.Length <= 512 ? exception.Message : exception.Message[..512]));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (rows.Count > MaximumItems) truncated = true;
        return new BackupCatalogSnapshot(directory, source.DatabasePath, source.Character, source.Purpose, dataset,
            rows.OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Directory, StringComparer.Ordinal).Take(MaximumItems).ToImmutableArray(),
            scanned, excluded, skipped, truncated, exists);
    }, cancellationToken);

    private static bool HasSidecars(string directory) => new[] { "ledger.db-wal", "ledger.db-shm", "ledger.db-journal" }
        .Any(name => File.Exists(Path.Combine(directory, name)));
}

internal static class BackupManifestFile
{
    public const int MaximumBytes = 65536;
    public static BackupManifest Read(string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = new FileStream(Path.Combine(directory, "manifest.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > MaximumBytes) throw new InvalidDataException("Backup manifest exceeds limit.");
        using var copy = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (copy.Length + read > MaximumBytes) throw new InvalidDataException("Backup manifest exceeds limit.");
            copy.Write(buffer, 0, read);
        }
        copy.Position = 0;
        using var text = new StreamReader(copy, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var manifest = JsonSerializer.Deserialize<BackupManifest>(text.ReadToEnd(), SqliteRuntime.Json)
            ?? throw new InvalidDataException("Missing manifest.");
        token.ThrowIfCancellationRequested();
        return manifest;
    }
}
