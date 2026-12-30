namespace DuckbillLedger.Core;

/// <summary>UTC half-open range. Filtering never changes retention or current holdings.</summary>
public readonly record struct HistoryRange
{
    public const int DefaultMonths = 3;
    public const int LongRangeNoticeMonths = 6;
    public const int MaxDefaultMonths = 120;

    public DateTimeOffset FromUtc { get; }
    public DateTimeOffset ToUtc { get; }
    public bool IsValid => FromUtc < ToUtc;

    public HistoryRange(DateTimeOffset from, DateTimeOffset to)
    {
        if (from >= to) throw new ArgumentException("Range end must be later than its start.", nameof(to));
        FromUtc = from.ToUniversalTime();
        ToUtc = to.ToUniversalTime();
    }

    /// <summary>Subtract calendar months in the caller's display offset, then normalize to UTC.</summary>
    public static HistoryRange RecentMonths(DateTimeOffset now, int months = DefaultMonths)
    {
        if (months is < 1 or > MaxDefaultMonths) throw new ArgumentOutOfRangeException(nameof(months));
        return new(now.AddMonths(-months), now);
    }
}
