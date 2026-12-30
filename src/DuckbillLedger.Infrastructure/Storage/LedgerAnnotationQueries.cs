using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    /// <summary>Latest user interpretation at the fixed fence, filtered by original record time.
    /// Literal case-sensitive substring matching; metadata filters never alter financial evidence.</summary>
    public Task<UserAnnotationPage> AnnotationsAsync(HistoryFilter filter, UserAnnotationQuery query, long? beforeCommit = null,
        long? fence = null, Guid? dataset = null, Guid? revision = null, int pageSize = 200, CancellationToken cancellationToken = default)
    {
        ValidateFilter(filter); ValidateAnnotationQuery(query);
        if (beforeCommit <= 0 || fence < 0 || pageSize is < 1 or > 200) throw new ArgumentException("Invalid user annotation query.");
        return ReadAsync(db =>
        {
            var actualDataset = LedgerSchema.Validate(db, Character, Purpose); var actualRevision = Revision(db);
            if (dataset is not null && dataset != actualDataset || revision is not null && revision != actualRevision)
                throw new InvalidOperationException("Annotation source changed; refresh the query.");
            var maximum = fence ?? LedgerWriter.MaximumCommit(db);
            if (SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='UserAnnotations'") == 0)
                return new UserAnnotationPage(actualDataset, actualRevision, maximum, query, [], null);
            var (where, values) = AnnotationWhere(filter, query, maximum, db);
            if (beforeCommit is not null) { where += " AND a.commit_id<$before"; values.Add(("$before", beforeCommit)); }
            values.Add(("$limit", pageSize + 1));
            using var command = SqliteRuntime.Command(db, $"""
                SELECT {Columns},a.commit_id,edit.observed,a.classification,a.note
                FROM UserAnnotations a JOIN Observations o ON o.commit_id=a.target_commit
                JOIN Observations edit ON edit.commit_id=a.commit_id
                WHERE {where} ORDER BY a.commit_id DESC LIMIT $limit
                """, values.ToArray());
            using var rows = command.ExecuteReader(); var result = ImmutableArray.CreateBuilder<AnnotatedRecord>();
            while (rows.Read())
            {
                var classification = (UserClassification)rows.GetInt32(14); var note = rows.GetString(15);
                if (!Enum.IsDefined(classification) || note.Length > LedgerAnnotations.MaximumNoteLength || note.Contains('\0'))
                    throw new InvalidDataException("Invalid stored user interpretation.");
                result.Add(new(Item(rows), new(rows.GetInt64(12), At(rows.GetInt64(13)), classification, note)));
            }
            var more = result.Count > pageSize; if (more) result.RemoveAt(pageSize);
            return new UserAnnotationPage(actualDataset, actualRevision, maximum, query, result.ToImmutable(), more ? result[^1].Annotation.Commit : null);
        }, cancellationToken);
    }

    private static void ValidateAnnotationQuery(UserAnnotationQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Classification is { } category && !Enum.IsDefined(category) || query.Contains is null ||
            query.Contains.Length > 256 || query.Contains.Contains('\0')) throw new ArgumentException("Invalid user annotation query.");
    }
    private static (string Where, List<(string, object?)> Values) AnnotationWhere(HistoryFilter filter, UserAnnotationQuery query, long fence, Microsoft.Data.Sqlite.SqliteConnection db)
    {
        var (where, values) = Where(filter, fence, db);
        // Latest first; an older category/note must not reappear after a change or clearing.
        where += " " + """
            AND a.commit_id<=$fence AND a.commit_id=(SELECT max(latest.commit_id) FROM UserAnnotations latest
                WHERE latest.target_commit=a.target_commit AND latest.commit_id<=$fence)
            """;
        if (query.Classification is { } selected) { where += " AND a.classification=$category"; values.Add(("$category", (int)selected)); }
        if (query.Contains.Length > 0) { where += " AND instr(a.note,$contains)>0"; values.Add(("$contains", query.Contains)); }
        if (!query.IncludeCleared) where += " AND (a.classification<>0 OR a.note<>'')";
        return (where, values);
    }
}
