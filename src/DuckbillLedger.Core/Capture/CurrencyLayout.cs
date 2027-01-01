using System.Collections.Immutable;

namespace DuckbillLedger.Core.Capture;

/// <summary>The groups of the currency page as the player arranged them. Saved as the names of the groups; an empty text is the usual order.</summary>
public static class CurrencyLayout
{
    public const int Longest = 400;
    public static bool IsValid(string? saved) => saved is not null && saved.Length <= Longest && Format(Parse(saved)) == saved;
    /// <summary>A name of a newer or damaged file is left out.</summary>
    public static ImmutableArray<CurrencyGroupKind> Parse(string? saved) => [.. (saved ?? "").Split(',').Where(Enum.GetNames<CurrencyGroupKind>().Contains).Select(Enum.Parse<CurrencyGroupKind>).Distinct()];
    public static string Format(IEnumerable<CurrencyGroupKind> kinds) => string.Join(',', kinds);
    /// <summary>Every group once: the saved ones first, and a group that is not in the text at the end.</summary>
    public static ImmutableArray<CurrencyGroup> Order(string? saved)
    {
        var order = Parse(saved);
        return [.. order.Select(kind => CurrencyGroups.All.Single(group => group.Kind == kind)), .. CurrencyGroups.All.Where(group => !order.Contains(group.Kind))];
    }
    public static string Move(IReadOnlyList<CurrencyGroupKind> shown, CurrencyGroupKind kind, int by)
    {
        var all = shown.ToList(); var from = all.IndexOf(kind); var to = from + by; if (from < 0 || to < 0 || to >= all.Count) return Format(all);
        all.RemoveAt(from); all.Insert(to, kind); return Format(all);
    }
    // Single lines are saved as the number of the item. Two lines of Bozja are no items and have a name.
    public const string Mettle = "Mettle", Finds = "Finds";
    public const int LongestItems = 1000;
    private static readonly ImmutableArray<string> AllItems = [.. CurrencyGroups.All.SelectMany(group => group.Items).Select(Item), Mettle, Finds];
    public static string Item(uint id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public static bool IsValidItems(string? saved) => saved is not null && saved.Length <= LongestItems && FormatItems(ParseItems(saved)) == saved;
    public static ImmutableArray<string> ParseItems(string? saved) => [.. (saved ?? "").Split(',').Where(item => AllItems.Contains(item)).Distinct()];
    public static string FormatItems(IEnumerable<string> items) => string.Join(',', items);
    public static string ToggleItem(string? hidden, string item) { var all = ParseItems(hidden); return FormatItems(all.Contains(item) ? all.Remove(item) : all.Add(item)); }
    public static string Toggle(string? hidden, CurrencyGroupKind kind) { var all = Parse(hidden); return Format(all.Contains(kind) ? all.Remove(kind) : all.Add(kind)); }
}
