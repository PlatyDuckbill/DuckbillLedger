using System.Globalization;

namespace DuckbillLedger.Core;

/// <summary>Editable local boundary text preserving half-open range precision and
/// the offset of an ambiguous local time. Offset-free user input remains supported.</summary>
public static class HistoryRangeInput
{
    public static string Format(DateTimeOffset boundary, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(boundary, zone).ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture);

    public static bool TryParse(string text, out DateTimeOffset boundary) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out boundary);
}
