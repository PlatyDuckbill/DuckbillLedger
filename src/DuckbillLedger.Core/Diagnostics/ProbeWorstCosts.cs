namespace DuckbillLedger.Core.Diagnostics;

/// <summary>Keeps the largest costs for the entire run, even after a rolling timing window expires.</summary>
public sealed class ProbeWorstCosts
{
    private readonly ProbeCost[] costs;
    private int count;

    public ProbeWorstCosts(int capacity = 8)
    {
        if (capacity is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(capacity));
        costs = new ProbeCost[capacity];
    }

    public void Consider(ProbeCost cost)
    {
        if (!double.IsFinite(cost.Milliseconds) || cost.Milliseconds < 0) return;
        if (count < costs.Length) { costs[count++] = cost; return; }
        var minimum = 0;
        for (var i = 1; i < count; i++)
            if (costs[i].Milliseconds < costs[minimum].Milliseconds) minimum = i;
        if (cost.Milliseconds > costs[minimum].Milliseconds) costs[minimum] = cost;
    }

    public ProbeCost[] Copy() => costs.AsSpan(0, count).ToArray();
    public void Clear() { Array.Clear(costs); count = 0; }
}
