using DuckbillLedger.Core.Capture;

internal static class RecordingRetryChecks
{
    public static void Run(Action<bool, string> check)
    {
        const long second = 1000; var retry = new RecordingRetry(second); long at = 5_000;
        check(retry.MayRun(at) && retry is { Pending: false, Failures: 0 }, "A recording without a failure had to wait.");
        // The waits grow and then stay the same.
        foreach (var wait in new[] { 10, 30, 60, 300, 900, 900, 900 })
        {
            retry.Failed(at); check(retry.Pending && !retry.MayRun(at) && !retry.MayRun(at + wait * second - 1), "A failed recording began too early: " + wait);
            at += wait * second; check(retry.MayRun(at) && !retry.Pending && retry.MayRun(at), "A failed recording did not begin again: " + wait); at += 599 * second;
        }
        check(retry.Failures == 7, "The failures were not counted.");
        // Ten quiet minutes make the next failure a first one.
        at += second; retry.Failed(at); check(retry.Failures == 1 && !retry.MayRun(at + 9 * second) && retry.MayRun(at + 10 * second), "A quiet time did not shorten the wait.");
        // The time of waiting is not quiet time.
        at += 10 * second; retry.Failed(at); retry.MayRun(at + 30 * second); at += 31 * second; retry.Failed(at); check(retry.Failures == 3 && !retry.MayRun(at + 59 * second), "Waiting was taken for a quiet time.");
        // The player decides at once.
        retry.Reset(); check(retry.MayRun(at) && retry is { Pending: false, Failures: 0 }, "The player had to wait.");
        retry.Failed(at); check(!retry.MayRun(at + 9 * second) && retry.MayRun(at + 10 * second), "The first wait after a reset is wrong.");
        try { _ = new RecordingRetry(0); check(false, "A clock without ticks was accepted."); } catch (ArgumentOutOfRangeException) { check(true, "A clock without ticks was accepted."); }
    }
}
