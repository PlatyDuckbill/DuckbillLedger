using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Infrastructure.Storage;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>The runtime compiles a method when it is first called. For the first read that was most of a tenth of a second inside one game frame.
/// This compiles the same methods before, on a thread of its own. It calls no game function, reads nothing of the game and keeps nothing.</summary>
internal sealed class CaptureWarmUp(IPluginLog log) : IDisposable
{
    // Recording never waits longer than this. The first read is then only slower.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);
    private readonly CancellationTokenSource stop = new();
    private Thread? thread;
    private long started;
    private volatile bool done;

    /// <summary>True when the first read may begin.</summary>
    public bool Ready => done || started != 0 && Stopwatch.GetElapsedTime(started) > Limit;

    public void Start()
    {
        if (thread is not null) return;
        started = Stopwatch.GetTimestamp();
        thread = new(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "DuckbillLedger warm-up" };
        thread.Start(stop.Token);
    }

    private void Run(object? value)
    {
        var token = (CancellationToken)value!; var skipped = 0;
        try
        {
            CaptureRehearsal.Run();
            foreach (var type in Types()) { if (token.IsCancellationRequested) return; skipped += Prepare(type); }
            if (skipped > 0) log.Debug("DuckbillLedger: {Count} methods are compiled at their first use", skipped);
        }
        catch (Exception exception) { log.Warning(exception, "DuckbillLedger: preparation ended early; recording begins as usual"); }
        finally { done = true; }
    }

    private static IEnumerable<Type> Types()
    {
        var parts = new[] { (typeof(CaptureWarmUp).Assembly, typeof(CaptureWarmUp).Namespace!), (typeof(CharacterInventoryProjector).Assembly, "DuckbillLedger.Core"), (typeof(CharacterLedgerRecorder).Assembly, typeof(CharacterLedgerRecorder).Namespace!) };
        foreach (var (assembly, space) in parts)
            foreach (var type in assembly.GetTypes())
                if (!type.ContainsGenericParameters && !type.IsInterface && type.Namespace?.StartsWith(space, StringComparison.Ordinal) == true) yield return type;
    }

    private static int Prepare(Type type)
    {
        const BindingFlags Own = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var skipped = 0;
        foreach (var method in type.GetMethods(Own).Cast<MethodBase>().Concat(type.GetConstructors(Own)))
        {
            if (method.IsAbstract || method.ContainsGenericParameters || method == type.TypeInitializer) continue;
            try { RuntimeHelpers.PrepareMethod(method.MethodHandle); } catch (Exception) { skipped++; }
        }
        return skipped;
    }

    public void Dispose() => stop.Cancel();
}
