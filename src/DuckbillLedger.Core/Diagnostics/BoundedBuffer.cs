namespace DuckbillLedger.Core.Diagnostics;

/// <summary>Caller owns synchronization. Keeps duplicates and only the most recent bounded samples.</summary>
public sealed class BoundedBuffer<T> where T : struct
{
    private readonly T[] entries;
    private int next;
    public int Count { get; private set; }
    public long Overwritten { get; private set; }

    public BoundedBuffer(int capacity)
    {
        if (capacity is < 1 or > 65_536) throw new ArgumentOutOfRangeException(nameof(capacity));
        entries = new T[capacity];
    }

    public void Add(T value)
    {
        entries[next] = value;
        next = (next + 1) % entries.Length;
        if (Count < entries.Length) Count++;
        else Overwritten++;
    }

    public T[] Copy()
    {
        var result = new T[Count];
        var start = Count == entries.Length ? next : 0;
        for (var i = 0; i < Count; i++) result[i] = entries[(start + i) % entries.Length];
        return result;
    }

    public void Clear()
    {
        Array.Clear(entries);
        next = Count = 0;
        Overwritten = 0;
    }
}
