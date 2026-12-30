using System.Text.Json;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

internal static class DutyVisitChecks
{
    public static void Run(Action<bool, string> check)
    {
        var at = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero); var visit = new DutyVisit(); CapturePlace duty = new(1036, 4), town = new(132);
        var first = visit.At(duty, at)!.Value;
        check(first == duty with { Entered = at.ToUnixTimeSeconds() } && first.IsValid && visit.At(duty, at.AddMinutes(9)) == first, "One stay in a duty got two numbers.");
        check(visit.At(new CapturePlace(1037, 4), at.AddMinutes(10)) == new CapturePlace(1037, 4, first.Entered), "Another area of the same duty began another stay.");
        check(visit.At(null, at.AddMinutes(11)) is null && visit.At(duty, at.AddMinutes(12)) == first, "An unreadable place ended the stay.");
        check(visit.At(town, at.AddMinutes(13)) == town && visit.At(duty, at.AddMinutes(14))!.Value.Entered == at.AddMinutes(14).ToUnixTimeSeconds(), "The same duty after a town is not another stay.");
        check(visit.At(duty with { Duty = 5 }, at.AddMinutes(14))!.Value.Entered > at.AddMinutes(14).ToUnixTimeSeconds(), "Another duty in the same second has no own number.");
        visit.Reset(); check(visit.At(duty with { Duty = 5 }, at.AddMinutes(20))!.Value.Entered == at.AddMinutes(20).ToUnixTimeSeconds(), "A new session kept the old stay.");
        check(JsonSerializer.Serialize(duty) == """{"Territory":1036,"Duty":4}""" && JsonSerializer.Deserialize<CapturePlace>("""{"Territory":1036,"Duty":4}""") == duty && JsonSerializer.Deserialize<CapturePlace>(JsonSerializer.Serialize(first)) == first, "The number of a stay changed older places.");
        check(!new CapturePlace(1036, 0, 5).IsValid && !new CapturePlace(1036, 4, -1).IsValid, "A stay outside a duty was accepted.");
    }
}
