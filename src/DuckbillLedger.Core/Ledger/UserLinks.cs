using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

// A user's relationship is interpretation, never automatic receipt/quantity/cause proof.
public enum UserLinkKind { Related, Transfer, Conversion, Trade }
public sealed record UserLinkCommand(Guid Operation, Guid Dataset, Guid Revision, HistoryItem First, HistoryItem Second,
    long ExpectedPrevious, UserLinkKind Kind, bool Active, string Note, DateTimeOffset EditedAt);
public sealed record UserRecordLink(long Commit, DateTimeOffset SavedAt, HistoryItem First, HistoryItem Second,
    UserLinkKind Kind, bool Active, string Note);
public sealed record UserLinkReceipt(long Commit, bool Applied, string? Error);
public sealed record UserLinkQuery(bool IncludeInactive = false, long? RecordCommit = null);
public sealed record UserLinkPage(Guid Dataset, Guid Revision, long Fence, UserLinkQuery Query,
    ImmutableArray<UserRecordLink> Items, long? NextBeforeCommit);
public sealed record UserLinkDraft(Guid Dataset, Guid Revision, long Fence, HistoryItem First, HistoryItem Second,
    UserRecordLink? Previous, ImmutableArray<UserRecordLink> History, bool MoreHistory);
