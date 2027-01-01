using DuckbillLedger.Core.Capture;

internal static class RehearsalChecks
{
    public static void Run(Action<bool, string> check)
    {
        var first = CaptureRehearsal.Run();
        check(first > 20 && CaptureRehearsal.Run() == first, "The rehearsal before the first read ends early or keeps something.");
    }
}
