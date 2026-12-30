using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    public Task<UserLinkDraft> PrepareLinkAsync(HistoryItem first, HistoryItem second, Guid dataset, Guid revision, long fence,
        CancellationToken cancellationToken = default) => ReadAsync(db =>
    {
        CheckLinkSource(db, dataset, revision);
        if (first.Commit == second.Commit || first.Commit > fence || second.Commit > fence ||
            !LedgerUserLinks.ValidEndpoint(db, first.Commit, first.Id.ToString()) || !LedgerUserLinks.ValidEndpoint(db, second.Commit, second.Id.ToString()))
            throw new InvalidOperationException("Select two original records in this saved query.");
        var a = ReadLinkEndpoint(db, Math.Min(first.Commit, second.Commit));
        var b = ReadLinkEndpoint(db, Math.Max(first.Commit, second.Commit));
        var history = LinkRows(db, "l.first_commit=$a AND l.second_commit=$b", [("$a", a.Commit), ("$b", b.Commit)], fence, null, 21, latestOnly: false);
        var more = history.Length > 20; if (more) history = history.RemoveAt(20);
        return new UserLinkDraft(dataset, revision, fence, a, b, history.IsEmpty ? null : history[0], history, more);
    }, cancellationToken);

    public Task<UserLinkPage> LinksAsync(HistoryFilter filter, UserLinkQuery query, long? beforeCommit = null,
        long? fence = null, Guid? dataset = null, Guid? revision = null, int pageSize = 200, CancellationToken cancellationToken = default)
    {
        ValidateFilter(filter); ArgumentNullException.ThrowIfNull(query);
        if (beforeCommit <= 0 || fence < 0 || query.RecordCommit <= 0 || pageSize is < 1 or > 200) throw new ArgumentException("Invalid user link query.");
        return ReadAsync(db =>
        {
            var (actualDataset, actualRevision) = CheckLinkSource(db, dataset, revision);
            var maximum = fence ?? LedgerWriter.MaximumCommit(db);
            var (where, values) = Where(filter, maximum, db);
            // Either endpoint must match the SAME original-record filter. Edit time is not event time.
            where = $"EXISTS(SELECT 1 FROM Observations o WHERE o.commit_id IN(l.first_commit,l.second_commit) AND {where})";
            if (!query.IncludeInactive) where += " AND l.active=1";
            if (query.RecordCommit is { } target) { where += " AND $target IN(l.first_commit,l.second_commit)"; values.Add(("$target", target)); }
            var result = LinkRows(db, where, values, maximum, beforeCommit, pageSize + 1);
            var more = result.Length > pageSize;
            if (more) result = result.RemoveAt(pageSize);
            return new UserLinkPage(actualDataset, actualRevision, maximum, query, result, more ? result[^1].Commit : null);
        }, cancellationToken);
    }

    private (Guid Dataset, Guid Revision) CheckLinkSource(SqliteConnection db, Guid? dataset, Guid? revision)
    {
        var actual = LedgerSchema.Validate(db, Character, Purpose); var version = Revision(db);
        if (dataset is not null && dataset != actual || revision is not null && revision != version)
            throw new InvalidOperationException("User link source changed; refresh the query.");
        return (actual, version);
    }
    private static HistoryItem ReadLinkEndpoint(SqliteConnection db, long commit)
    {
        using var query = SqliteRuntime.Command(db, $"SELECT {Columns} FROM Observations o WHERE o.commit_id=$c", ("$c", commit));
        using var row = query.ExecuteReader();
        if (!row.Read()) throw new InvalidDataException("User link endpoint is missing.");
        return Item(row);
    }
    private static ImmutableArray<UserRecordLink> LinkRows(SqliteConnection db, string where, List<(string, object?)> values,
        long fence, long? before, int limit, bool latestOnly = true)
    {
        if (SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='UserLinks'") == 0) return [];
        // Latest first, THEN active/filter/cursor. Unlink cannot resurrect an older active edit.
        values.Add(("$linkFence", fence)); values.Add(("$limit", limit));
        if (before is not null) { where += " AND l.commit_id<$before"; values.Add(("$before", before)); }
        var latest = latestOnly ? "AND l.commit_id=(SELECT max(latest.commit_id) FROM UserLinks latest WHERE latest.first_commit=l.first_commit AND latest.second_commit=l.second_commit AND latest.commit_id<=$linkFence)" : "";
        using var query = SqliteRuntime.Command(db, $"""
            SELECT l.commit_id,e.observed,l.first_commit,l.second_commit,l.kind,l.active,l.note
            FROM UserLinks l JOIN Observations e ON e.commit_id=l.commit_id
            WHERE l.commit_id<=$linkFence {latest}
                AND ({where}) ORDER BY l.commit_id DESC LIMIT $limit
            """, values.ToArray());
        // Close the result before reading endpoints on this connection.
        var saved = new List<(long Commit, long At, long First, long Second, UserLinkKind Kind, bool Active, string Note)>();
        using (var rows = query.ExecuteReader()) while (rows.Read())
        {
            var kind = (UserLinkKind)rows.GetInt32(4); var note = rows.GetString(6);
            if (!Enum.IsDefined(kind) || note.Length > LedgerUserLinks.MaximumNoteLength || note.Contains('\0'))
                throw new InvalidDataException("Invalid stored user link.");
            saved.Add((rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3), kind, rows.GetInt32(5) != 0, note));
        }
        return saved.Select(row => new UserRecordLink(row.Commit, At(row.At), ReadLinkEndpoint(db, row.First), ReadLinkEndpoint(db, row.Second),
            row.Kind, row.Active, row.Note)).ToImmutableArray();
    }
}
