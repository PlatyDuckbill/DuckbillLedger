using System.Diagnostics;
using System.Runtime;
using Dalamud.Plugin.Services;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Says in the log which part of one update took long, and whether the time went to compiling or to freeing memory. The memory that this update took itself tells whether the plugin or someone else filled it. No character, item or amount is written.</summary>
internal sealed class SlowUpdate(IPluginLog log)
{
    private const double Limit = 30;
    private const int Maximum = 20;
    private readonly List<(string Part, long Ticks)> parts = new(12);
    private long started, last, methods, bytes;
    private TimeSpan compiled, paused;
    private int written;

    public void Begin()
    {
        parts.Clear(); methods = JitInfo.GetCompiledMethodCount(true); compiled = JitInfo.GetCompilationTime(true); paused = GC.GetTotalPauseDuration(); bytes = GC.GetAllocatedBytesForCurrentThread();
        started = last = Stopwatch.GetTimestamp();
    }

    public void Mark(string part) { var now = Stopwatch.GetTimestamp(); parts.Add((part, now - last)); last = now; }

    public void End()
    {
        var total = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (total < Limit || written >= Maximum) return;
        written++; Mark("rest");
        log.Information("DuckbillLedger: slow update {Total} ms; compiling {Compiling} ms ({Methods}); memory pause {Pause} ms, own {Own} KB; {Parts}", Math.Round(total), Math.Round((JitInfo.GetCompilationTime(true) - compiled).TotalMilliseconds),
            JitInfo.GetCompiledMethodCount(true) - methods, Math.Round((GC.GetTotalPauseDuration() - paused).TotalMilliseconds), (GC.GetAllocatedBytesForCurrentThread() - bytes) / 1024, string.Join(" ", parts.Select(part => $"{part.Part}={part.Ticks * 1000d / Stopwatch.Frequency:F0}")));
    }
}
