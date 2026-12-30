using System.Diagnostics;

namespace DuckbillLedger.Core.Capture;

/// <summary>A job change rewrites worn equipment and the armoury. A read in the middle of it can miss one of
/// these places. Saving the others would leave half of a move, so the whole read is made again for up to a
/// second. A place that stays unreadable is a gap, as before.</summary>
public sealed class EquipmentReadRetry
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);
    private long? since;

    public void Reset() => since = null;

    public bool ShouldRetry(CharacterInventoryFrame frame, bool wornKnown, int armouryKnown, long now)
    {
        var missing = wornKnown && frame.Equipped is null || (frame.Armoury.IsDefault ? 0 : frame.Armoury.Length) < armouryKnown;
        if (!missing) { since = null; return false; }
        since ??= now;
        return Stopwatch.GetElapsedTime(since.Value, now) < Limit;
    }
}
