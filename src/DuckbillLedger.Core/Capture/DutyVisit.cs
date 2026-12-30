using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Numbers one stay in a duty by the time it was first seen, so that the same duty twice in a row stays two.
/// Seen again after any place outside a duty, or in another duty, it is another stay.</summary>
public sealed class DutyVisit
{
    private uint duty;
    private long entered;
    public void Reset() => duty = 0;
    public CapturePlace? At(CapturePlace? place, DateTimeOffset now)
    {
        // An unreadable place says nothing about leaving.
        if (place is not { IsValid: true } here) return place;
        if (here.Duty == 0) { duty = 0; return here; }
        if (here.Duty != duty) { duty = here.Duty; entered = Math.Max(entered + 1, now.ToUnixTimeSeconds()); }
        return here with { Entered = entered };
    }
}
