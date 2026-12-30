namespace DuckbillLedger.Core.Diagnostics;

/// <summary>Caller synchronizes updates. Rolling windows and whole-run maxima have distinct lifetimes.</summary>
public sealed class ProbeMeasurements
{
    public BoundedBuffer<double> Frames { get; } = new(2048);
    public BoundedBuffer<double> Callbacks { get; } = new(2048);
    public BoundedBuffer<double> Tick { get; } = new(2048);
    public BoundedBuffer<double> OwnFrame { get; } = new(2048);
    public double PendingOwnMilliseconds;
    public long TotalFrames;
    public double RunMaxOwnFrame;
    public long CallbackCount;
    public long CallbackAllocatedBytes;

    public ProbeMetrics Copy() => new(new(Frames.Copy()), new(Callbacks.Copy()), new(Tick.Copy()), new(OwnFrame.Copy()),
        CallbackCount, CallbackAllocatedBytes, TotalFrames, RunMaxOwnFrame);

    public void FlushFrame()
    {
        OwnFrame.Add(PendingOwnMilliseconds);
        TotalFrames++;
        RunMaxOwnFrame = Math.Max(RunMaxOwnFrame, PendingOwnMilliseconds);
        PendingOwnMilliseconds = 0;
    }

    public void Clear()
    {
        Frames.Clear(); Callbacks.Clear(); Tick.Clear(); OwnFrame.Clear();
        PendingOwnMilliseconds = RunMaxOwnFrame = 0;
        TotalFrames = CallbackCount = CallbackAllocatedBytes = 0;
    }
}
