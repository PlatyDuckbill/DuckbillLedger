namespace DuckbillLedger.Core.Capture;

/// <summary>When a recording that stopped by itself may begin again. The waits grow, so that a lasting problem costs almost nothing, and shrink again after a quiet time.
/// It only tells the time. What was saved stays, and a new beginning reads every place anew, so nothing that changed in between becomes income or expense.</summary>
public sealed class RecordingRetry(long ticksPerSecond)
{
    private static readonly int[] Waits = [10, 30, 60, 300, 900];
    private const int Quiet = 600;
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private long failed, until, began;

    public int Failures { get; private set; }
    /// <summary>A failure is waiting for its next attempt.</summary>
    public bool Pending { get; private set; }

    /// <summary>The player starts or stops the recording. Earlier failures say nothing about that.</summary>
    public void Reset() { Failures = 0; Pending = false; failed = until = began = 0; }

    public void Failed(long ticks)
    {
        if (Failures > 0 && began > failed && ticks - began >= Quiet * frequency) Failures = 0;
        failed = ticks; until = ticks + Waits[Math.Min(Failures, Waits.Length - 1)] * frequency; Failures++; Pending = true;
    }

    /// <summary>True when nothing is waiting, or once the wait is over.</summary>
    public bool MayRun(long ticks)
    {
        if (!Pending) return true;
        if (ticks < until) return false;
        Pending = false; began = ticks; return true;
    }
}
