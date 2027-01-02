using System.Globalization;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

/// <summary>The words in the server info bar: one short amount, and under the pointer what it is made of.</summary>
internal static class ServerBarText
{
    private static string Signed(long value) => (value > 0 ? "+" : "") + value.ToString("N0", CultureInfo.CurrentCulture);
    private static string Period(UiText text, MoneyPeriodPreset period) => text.Get(period == MoneyPeriodPreset.ThisSession ? TextKey.PeriodThisSession : TextKey.Today);

    public static string Line(UiText text, MoneyGlanceValue value) => Period(text, value.Period) + " " + Signed(value.Net);

    public static string Tooltip(UiText text, MoneyGlanceValue value)
    {
        string Row(TextKey key, string amount) => text.Get(key) + " " + amount;
        // Gil without a known source is not in the amount, as on the first page.
        var unknown = string.Join(" ", new[] { value.UnknownIn, -value.UnknownOut }.Where(change => change != 0).Select(Signed));
        string[] lines = ["DuckbillLedger", Row(TextKey.HomeIncome, value.Income.ToString("N0", CultureInfo.CurrentCulture)), Row(TextKey.HomeExpense, value.Expense.ToString("N0", CultureInfo.CurrentCulture)),
            .. unknown.Length > 0 ? [Row(TextKey.HomeUnknownSource, unknown)] : (string[])[], text.Get(TextKey.ServerBarOpen)];
        return string.Join("\n", lines);
    }
}
