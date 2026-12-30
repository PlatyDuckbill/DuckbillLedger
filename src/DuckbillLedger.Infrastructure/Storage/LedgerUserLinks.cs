using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

/// <summary>Append-only links. Does not merge automatic activities or change financial evidence.</summary>
public static class LedgerUserLinks
{
    internal const string Contract = "user-link/v1", SourcePrefix = Contract + "/";
    public const int MaximumNoteLength = 512;
    private sealed record Payload(Guid Dataset, Guid Revision, long First, string FirstId, long Second, string SecondId,
        long ExpectedPrevious, UserLinkKind Kind, bool Active, string Note);

    private static void Validate(UserLinkCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Operation == Guid.Empty || command.Dataset == Guid.Empty || command.Revision == Guid.Empty ||
            command.First is null || command.Second is null || command.First.Commit <= 0 || command.Second.Commit <= 0 ||
            command.First.Commit == command.Second.Commit || !command.First.Id.IsValid || !command.Second.Id.IsValid ||
            command.ExpectedPrevious < 0 || !Enum.IsDefined(command.Kind) || command.Note is null ||
            command.Note.Length > MaximumNoteLength || command.Note.Contains('\0')) throw new ArgumentException("Invalid user link.");
    }
    internal static bool IsLink(string source) => source.StartsWith(SourcePrefix, StringComparison.Ordinal);
    internal static CaptureEnvelope Capture(LedgerSession session, UserLinkCommand command)
    {
        Validate(command);
        var (first, second) = command.First.Commit < command.Second.Commit ? (command.First, command.Second) : (command.Second, command.First);
        var payload = new Payload(command.Dataset, command.Revision, first.Commit, first.Id.ToString(), second.Commit, second.Id.ToString(),
            command.ExpectedPrevious, command.Kind, command.Active, command.Note);
        return new(session.Character, new(session.Id, SourcePrefix + command.Operation.ToString("N"), 1),
            command.EditedAt, 0, Contract, JsonSerializer.Serialize(payload), [], []);
    }

    public static async Task<UserLinkReceipt> SaveAsync(LedgerReader reader, UserLinkCommand command,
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
            if (admission != AdmissionResult.Accepted) throw new IOException("Link was not accepted: " + admission);
            await activeWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return await reader.ReadAsync(db => Receipt(db, capture.Id.Source), CancellationToken.None).ConfigureAwait(false);
        }
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(reader.DatabasePath)) throw new FileNotFoundException("The saved ledger no longer exists.");
            using var lease = LedgerWorkspace.AcquireLease(reader.DatabasePath);
            using var db = SqliteRuntime.Open(reader.DatabasePath, false, create: false);
            if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != command.Dataset || LedgerReader.Revision(db) != command.Revision)
                throw new InvalidOperationException("Ledger changed; refresh before linking.");
            SqliteRuntime.Execute(db, "PRAGMA synchronous=FULL;");
            if (SqliteRuntime.Long(db, "PRAGMA synchronous") != 2) throw new IOException("Full durability unavailable.");
            var capture = Capture(new(command.First.Id.Session, reader.Character), command);
            using (SqliteRuntime.ObserveCancellation(db, token))
            {
                token.ThrowIfCancellationRequested();
                LedgerWriter.Write(db, new(command.First.Id.Session, reader.Character), [new(capture, 0, capture.EstimatedBytes)], [],
                    new() { AfterObservation = _ => token.ThrowIfCancellationRequested() });
            }
            return Receipt(db, capture.Id.Source);
        }, token).ConfigureAwait(false);
    }

    internal static void Apply(SqliteConnection db, CaptureEnvelope capture, long commit)
    {
        Payload? payload = null;
        try { payload = JsonSerializer.Deserialize<Payload>(capture.Evidence); } catch (JsonException) { }
        var valid = capture.ContractVersion == Contract && capture.Updates.IsEmpty && capture.Flows.IsEmpty &&
            capture.Id.Source.Length == SourcePrefix.Length + 32 && Guid.TryParseExact(capture.Id.Source[SourcePrefix.Length..], "N", out _) &&
            payload is { First: > 0, ExpectedPrevious: >= 0, Note: not null } && payload.Second > payload.First &&
            payload.Note.Length <= MaximumNoteLength && !payload.Note.Contains('\0') && Enum.IsDefined(payload.Kind) &&
            payload.Dataset.ToString("N") == SqliteRuntime.String(db, "SELECT dataset FROM Metadata WHERE id=1") && payload.Revision == LedgerReader.Revision(db) &&
            ValidEndpoint(db, payload.First, payload.FirstId) && ValidEndpoint(db, payload.Second, payload.SecondId);
        if (valid)
        {
            SqliteRuntime.Execute(db, """
                CREATE TABLE IF NOT EXISTS UserLinks(
                    commit_id INTEGER PRIMARY KEY REFERENCES Observations(commit_id),
                    first_commit INTEGER NOT NULL REFERENCES Observations(commit_id),
                    second_commit INTEGER NOT NULL REFERENCES Observations(commit_id),
                    kind INTEGER NOT NULL CHECK(kind BETWEEN 0 AND 3), active INTEGER NOT NULL CHECK(active IN(0,1)),
                    note TEXT NOT NULL CHECK(length(note)<=512), CHECK(first_commit<second_commit)) STRICT;
                CREATE INDEX IF NOT EXISTS ix_user_link_pair ON UserLinks(first_commit,second_commit,commit_id DESC);
                CREATE INDEX IF NOT EXISTS ix_user_link_second ON UserLinks(second_commit,commit_id DESC);
                """);
            valid = SqliteRuntime.Long(db, "SELECT coalesce(max(commit_id),0) FROM UserLinks WHERE first_commit=$a AND second_commit=$b",
                ("$a", payload!.First), ("$b", payload.Second)) == payload.ExpectedPrevious;
        }
        if (!valid)
        {
            SqliteRuntime.Execute(db, "INSERT INTO Decisions VALUES($c,0,'','user link rejected: stale edit or mismatched endpoints/dataset/revision')", ("$c", commit));
            return;
        }
        SqliteRuntime.Execute(db, "INSERT INTO UserLinks VALUES($c,$a,$b,$k,$active,$note)", ("$c", commit),
            ("$a", payload!.First), ("$b", payload.Second), ("$k", (int)payload.Kind), ("$active", payload.Active ? 1 : 0), ("$note", payload.Note));
    }

    internal static bool ValidEndpoint(SqliteConnection db, long commit, string id) => SqliteRuntime.Long(db,
        "SELECT count(*) FROM Observations WHERE commit_id=$c AND stable_id=$id AND payload IS NOT NULL AND kind NOT IN('Annotation','UserLink','Gap')",
        ("$c", commit), ("$id", id)) == 1;

    internal static bool Replayed(SqliteConnection db, CaptureEnvelope capture)
    {
        SqliteRuntime.Execute(db, "CREATE UNIQUE INDEX IF NOT EXISTS ix_user_link_operation ON Observations(source) WHERE source GLOB 'user-link/v1/*'");
        var json = SqliteRuntime.String(db, "SELECT payload FROM Observations WHERE source GLOB 'user-link/v1/*' AND source=$s LIMIT 1", ("$s", capture.Id.Source));
        if (json is null) return false;
        var previous = JsonSerializer.Deserialize<CaptureEnvelope>(json, SqliteRuntime.Json);
        if (previous is null || previous.Character != capture.Character || previous.Evidence != capture.Evidence ||
            previous.ObservedAt != capture.ObservedAt || previous.ContractVersion != capture.ContractVersion || !capture.Updates.IsEmpty || !capture.Flows.IsEmpty)
            throw new InvalidDataException("User link operation was reused with different content.");
        return true;
    }
    private static UserLinkReceipt Receipt(SqliteConnection db, string source)
    {
        var commit = SqliteRuntime.Long(db, "SELECT commit_id FROM Observations WHERE source GLOB 'user-link/v1/*' AND source=$s LIMIT 1", ("$s", source));
        if (SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='UserLinks'") != 0 &&
            SqliteRuntime.Long(db, "SELECT count(*) FROM UserLinks WHERE commit_id=$c", ("$c", commit)) == 1) return new(commit, true, null);
        return new(commit, false, "The link was rejected; refresh both records before trying again.");
    }
}
