using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

// User interpretation is separate from automatic evidence and never grants quantity/cause proof.
public enum UserClassification { None, Acquisition, Expenditure, Transfer, Conversion, Other }
public sealed record UserAnnotationCommand(Guid Operation, Guid Dataset, Guid Revision, HistoryItem Target,
    long ExpectedPrevious, UserClassification Classification, string Note, DateTimeOffset EditedAt);
public sealed record UserAnnotation(long Commit, DateTimeOffset SavedAt, UserClassification Classification, string Note);
public sealed record UserAnnotationHistory(ImmutableArray<UserAnnotation> Items, bool More)
{
    public UserAnnotation? Latest => Items.IsDefaultOrEmpty ? null : Items[0];
}
public sealed record UserAnnotationReceipt(long Commit, bool Applied, string? Error);
public sealed record UserAnnotationQuery(UserClassification? Classification = null, string Contains = "", bool IncludeCleared = false);
public sealed record AnnotatedRecord(HistoryItem Record, UserAnnotation Annotation);
public sealed record UserAnnotationPage(Guid Dataset, Guid Revision, long Fence, UserAnnotationQuery Query,
    ImmutableArray<AnnotatedRecord> Items, long? NextBeforeCommit);
public sealed record UserClassificationComparisonRow(UserClassification Classification, Confidence OriginalConfidence,
    long Records, long WithNote, long WithGap, long WithAppliedComparison, long WithAppliedBaselineValue, long WithUnappliedQuantity);
public sealed record UserClassificationComparison(Guid Dataset, Guid Revision, long Fence, UserAnnotationQuery Query,
    ImmutableArray<UserClassificationComparisonRow> Rows);
