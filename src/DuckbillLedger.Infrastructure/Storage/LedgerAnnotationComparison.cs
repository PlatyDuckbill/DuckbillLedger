using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    /// <summary>Record counts only: latest user interpretation versus ORIGINAL automatic confidence.
    /// Quality flags overlap; never sums heterogeneous quantities or promotes financial evidence.</summary>
    public Task<UserClassificationComparison> AnnotationComparisonAsync(HistoryFilter filter, UserAnnotationQuery query,
        long? fence = null, Guid? dataset = null, Guid? revision = null, CancellationToken cancellationToken = default)
    {
        ValidateFilter(filter); ValidateAnnotationQuery(query);
        if (fence < 0) throw new ArgumentException("Invalid comparison fence.");
        return ReadAsync(db =>
        {
            var actualDataset = LedgerSchema.Validate(db, Character, Purpose); var actualRevision = Revision(db);
            if (dataset is not null && dataset != actualDataset || revision is not null && revision != actualRevision)
                throw new InvalidOperationException("Classification comparison source changed; refresh.");
            var maximum = fence ?? LedgerWriter.MaximumCommit(db);
            if (SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='UserAnnotations'") == 0)
                return new UserClassificationComparison(actualDataset, actualRevision, maximum, query, []);
            var (where, values) = AnnotationWhere(filter, query, maximum, db);
            using var command = SqliteRuntime.Command(db, $"""
                SELECT a.classification,o.confidence,count(*),sum(a.note<>''),sum(o.has_gap),
                    sum(EXISTS(SELECT 1 FROM QuantityChanges q WHERE q.commit_id=o.commit_id AND q.applied=1 AND q.before_qty IS NOT NULL)),
                    sum(EXISTS(SELECT 1 FROM QuantityChanges q WHERE q.commit_id=o.commit_id AND q.applied=1 AND q.before_qty IS NULL)),
                    sum(EXISTS(SELECT 1 FROM QuantityChanges q WHERE q.commit_id=o.commit_id AND q.applied=0))
                FROM UserAnnotations a JOIN Observations o ON o.commit_id=a.target_commit WHERE {where}
                GROUP BY a.classification,o.confidence ORDER BY a.classification,o.confidence DESC
                """, values.ToArray());
            using var rows = command.ExecuteReader(); var result = ImmutableArray.CreateBuilder<UserClassificationComparisonRow>();
            while (rows.Read())
            {
                var classification = (UserClassification)rows.GetInt32(0); var confidence = (Confidence)rows.GetInt32(1);
                if (!Enum.IsDefined(classification) || !Enum.IsDefined(confidence)) throw new InvalidDataException("Invalid stored comparison category.");
                result.Add(new(classification, confidence, rows.GetInt64(2), rows.GetInt64(3), rows.GetInt64(4), rows.GetInt64(5), rows.GetInt64(6), rows.GetInt64(7)));
            }
            return new UserClassificationComparison(actualDataset, actualRevision, maximum, query, result.ToImmutable());
        }, cancellationToken);
    }
}
