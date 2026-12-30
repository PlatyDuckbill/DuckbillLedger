using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

public enum StatisticsMove { First, Previous, Next }

/// <summary>Keep the exact cursor used to read each page, including empty calendar
/// windows. A position holds no rows, browser state or database connection.</summary>
public sealed class StatisticsTrail<TCursor> where TCursor : class
{
    private readonly ImmutableStack<(DateTimeOffset End, TCursor? Cursor)> previous;

    private StatisticsTrail(TCursor? current, ImmutableStack<(DateTimeOffset End, TCursor? Cursor)> previous, int number)
        => (Cursor, this.previous, Number) = (current, previous, number);

    public static StatisticsTrail<TCursor> Empty { get; } =
        new(null, ImmutableStack<(DateTimeOffset, TCursor?)>.Empty, 1);

    public TCursor? Cursor { get; }
    public int Number { get; }
    public bool HasPrevious => !previous.IsEmpty;

    public (DateTimeOffset End, StatisticsTrail<TCursor> Trail)? Move(StatisticsMove move,
        DateTimeOffset latest, DateTimeOffset end, DateTimeOffset? older, TCursor? next)
    {
        switch (move)
        {
            case StatisticsMove.First:
                return (latest, Empty);
            case StatisticsMove.Previous when HasPrevious:
                var prior = previous.Peek();
                return (prior.End, new(prior.Cursor, previous.Pop(), Number - 1));
            case StatisticsMove.Next when next is not null || older.HasValue:
                // A continuation stays in this calendar window. The first page of
                // the next window has a null cursor, even if this one had many pages.
                return (next is null ? older!.Value : end,
                    new(next, previous.Push((end, Cursor)), checked(Number + 1)));
            default:
                return null;
        }
    }
}
