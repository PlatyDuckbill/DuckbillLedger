using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

/// <summary>Append-only user interpretation. Uses the active queue or the same exclusive lease
/// on a closed file; never changes original quantities, flows, coverage or session cleanliness.</summary>
public static class LedgerAnnotations
{
    internal const string Contract = "user-annotation/v1", SourcePrefix = Contract + "/";
    public const int MaximumNoteLength = 512, HistoryLimit = 20;
    private sealed record Payload(Guid Dataset, Guid Revision, long TargetCommit, string TargetId,
        long ExpectedPrevious, UserClassification Classification, string Note);

    private static void Validate(UserAnnotationCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Operation == Guid.Empty || command.Dataset == Guid.Empty || command.Revision == Guid.Empty ||
            command.Target is null || command.Target.Commit <= 0 || !command.Target.Id.IsValid ||
            command.ExpectedPrevious < 0 || !Enum.IsDefined(command.Classification) || command.Note is null ||
            command.Note.Length > MaximumNoteLength || command.Note.Contains('\0'))
            throw new ArgumentException("Invalid user annotation.");
    }

    internal static bool IsAnnotation(string source) => source.StartsWith(SourcePrefix, StringComparison.Ordinal);
    internal static CaptureEnvelope Capture(LedgerSession session, UserAnnotationCommand command)
    {
        Validate(command);
        var payload = new Payload(command.Dataset, command.Revision, command.Target.Commit, command.Target.Id.ToString(),
            command.ExpectedPrevious, command.Classification, command.Note);
        return new(session.Character, new(session.Id, SourcePrefix + command.Operation.ToString("N"), 1),
            command.EditedAt, 0, Contract, JsonSerializer.Serialize(payload), [], []);
    }

    public static async Task<UserAnnotationReceipt> SaveAsync(LedgerReader reader, UserAnnotationCommand command,
        LedgerWorkspace? activeWriter = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(reader); Validate(command); token.ThrowIfCancellationRequested();
        if (activeWriter is not null)
        {
            if (activeWriter.Session.Character != reader.Character || activeWriter.Purpose != reader.Purpose ||
                !string.Equals(activeWriter.DatabasePath, reader.DatabasePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The recording writer belongs to another ledger.");
            var capture = Capture(activeWriter.Session, command);
            token.ThrowIfCancellationRequested();
            var admission = activeWriter.TryEnqueue(capture);
            if (admission != AdmissionResult.Accepted) throw new IOException("Annotation was not accepted: " + admission);
            // Once accepted, closing the UI must not discard the user write or abandon its result.
            await activeWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return await reader.ReadAsync(db => Receipt(db, capture.Id), CancellationToken.None).ConfigureAwait(false);
        }
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(reader.DatabasePath)) throw new FileNotFoundException("The saved ledger no longer exists.");
            using var lease = LedgerWorkspace.AcquireLease(reader.DatabasePath);
            using var db = SqliteRuntime.Open(reader.DatabasePath, false, create: false);
            // No inventory session is started, recovered, ended or marked clean by metadata editing.
            if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != command.Dataset || LedgerReader.Revision(db) != command.Revision)
                throw new InvalidOperationException("Ledger changed; refresh before editing.");
            SqliteRuntime.Execute(db, "PRAGMA synchronous=FULL;");
            if (SqliteRuntime.Long(db, "PRAGMA synchronous") != 2) throw new IOException("Full durability unavailable.");
            var capture = Capture(new(command.Target.Id.Session, reader.Character), command);
            using (SqliteRuntime.ObserveCancellation(db, token))
            {
                token.ThrowIfCancellationRequested();
                LedgerWriter.Write(db, new(command.Target.Id.Session, reader.Character), [new(capture, 0, capture.EstimatedBytes)], [],
                    new() { AfterObservation = _ => token.ThrowIfCancellationRequested() });
            }
            return Receipt(db, capture.Id);
        }, token).ConfigureAwait(false);
    }

    internal static void Apply(SqliteConnection db, CaptureEnvelope capture, long commit)
    {
        const string rejected = "user annotation rejected: stale edit or mismatched target/dataset/revision";
        Payload? payload = null;
        try { payload = JsonSerializer.Deserialize<Payload>(capture.Evidence); } catch (JsonException) { }
        var valid = capture.ContractVersion == Contract && capture.Updates.IsEmpty && capture.Flows.IsEmpty &&
            capture.Id.Source.Length == SourcePrefix.Length + 32 && Guid.TryParseExact(capture.Id.Source[SourcePrefix.Length..], "N", out _) &&
            payload is { TargetCommit: > 0, ExpectedPrevious: >= 0, Note: not null } && payload.Note.Length <= MaximumNoteLength &&
            !payload.Note.Contains('\0') && Enum.IsDefined(payload.Classification) && payload.Dataset.ToString("N") == SqliteRuntime.String(db, "SELECT dataset FROM Metadata WHERE id=1") &&
            payload.Revision == LedgerReader.Revision(db) &&
            SqliteRuntime.Long(db, "SELECT count(*) FROM Observations WHERE commit_id=$c AND stable_id=$id AND kind NOT IN('Annotation','UserLink')",
                ("$c", payload.TargetCommit), ("$id", payload.TargetId)) == 1;
        if (valid)
        {
            SqliteRuntime.Execute(db, """
                CREATE TABLE IF NOT EXISTS UserAnnotations(
                    commit_id INTEGER PRIMARY KEY REFERENCES Observations(commit_id),
                    target_commit INTEGER NOT NULL REFERENCES Observations(commit_id),
                    classification INTEGER NOT NULL CHECK(classification BETWEEN 0 AND 5),
                    note TEXT NOT NULL CHECK(length(note)<=512)) STRICT;
                CREATE INDEX IF NOT EXISTS ix_user_annotation_target ON UserAnnotations(target_commit,commit_id DESC);
                """);
            valid = SqliteRuntime.Long(db, "SELECT coalesce(max(commit_id),0) FROM UserAnnotations WHERE target_commit=$target", ("$target", payload!.TargetCommit)) == payload.ExpectedPrevious;
        }
        if (!valid)
        {
            SqliteRuntime.Execute(db, "INSERT INTO Decisions VALUES($c,0,'',$reason)", ("$c", commit), ("$reason", rejected));
            return;
        }
        SqliteRuntime.Execute(db, "INSERT INTO UserAnnotations VALUES($c,$target,$category,$note)",
            ("$c", commit), ("$target", payload!.TargetCommit), ("$category", (int)payload.Classification), ("$note", payload.Note));
    }

    internal static bool Replayed(SqliteConnection db, CaptureEnvelope capture)
    {
        SqliteRuntime.Execute(db, "CREATE UNIQUE INDEX IF NOT EXISTS ix_user_annotation_operation ON Observations(source) WHERE source GLOB 'user-annotation/v1/*'");
        using var query = SqliteRuntime.Command(db, "SELECT payload FROM Observations WHERE source GLOB 'user-annotation/v1/*' AND source=$source LIMIT 1", ("$source", capture.Id.Source));
        var json = query.ExecuteScalar() as string;
        if (json is null) return false;
        var previous = JsonSerializer.Deserialize<CaptureEnvelope>(json, SqliteRuntime.Json);
        if (previous is null || previous.Character != capture.Character || previous.Evidence != capture.Evidence ||
            previous.ObservedAt != capture.ObservedAt || previous.ContractVersion != capture.ContractVersion ||
            !capture.Updates.IsEmpty || !capture.Flows.IsEmpty)
            throw new InvalidDataException("User annotation operation was reused with different content.");
        return true;
    }

    internal static UserAnnotationHistory History(SqliteConnection db, long target, long fence)
    {
        if (SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='UserAnnotations'") == 0) return new([], false);
        using var command = SqliteRuntime.Command(db, """
            SELECT a.commit_id,o.observed,a.classification,a.note FROM UserAnnotations a
            JOIN Observations o ON o.commit_id=a.commit_id
            WHERE a.target_commit=$target AND a.commit_id<=$fence ORDER BY a.commit_id DESC LIMIT 21
            """, ("$target", target), ("$fence", fence));
        using var rows = command.ExecuteReader(); var result = ImmutableArray.CreateBuilder<UserAnnotation>();
        while (rows.Read())
        {
            var category = (UserClassification)rows.GetInt32(2); var note = rows.GetString(3);
            if (!Enum.IsDefined(category) || note.Length > MaximumNoteLength || note.Contains('\0')) throw new InvalidDataException("Invalid user annotation.");
            result.Add(new(rows.GetInt64(0), new DateTimeOffset(rows.GetInt64(1), TimeSpan.Zero), category, note));
        }
        var more = result.Count > HistoryLimit; if (more) result.RemoveAt(HistoryLimit);
        return new(result.ToImmutable(), more);
    }

    private static UserAnnotationReceipt Receipt(SqliteConnection db, ObservationId id)
    {
        var commit = SqliteRuntime.Long(db, "SELECT commit_id FROM Observations WHERE source GLOB 'user-annotation/v1/*' AND source=$source LIMIT 1", ("$source", id.Source));
        if (SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='UserAnnotations'") != 0 &&
            SqliteRuntime.Long(db, "SELECT count(*) FROM UserAnnotations WHERE commit_id=$c", ("$c", commit)) == 1) return new(commit, true, null);
        return new(commit, false, "The edit was rejected; refresh the record before trying again.");
    }
}
