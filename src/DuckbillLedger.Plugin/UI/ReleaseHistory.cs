using System.Globalization;
using System.Text.Json;

namespace DuckbillLedger.Plugin.UI;

internal sealed record ReleaseNote(string Version, string? Date, string TitleKorean, string TitleEnglish, string[] Korean, string[] English, string[] OtherKorean, string[] OtherEnglish);

/// <summary>What changed in the versions that were published, and in the one being made. It ships inside the plugin; nothing is asked from the internet.</summary>
internal static class ReleaseHistory
{
    private static readonly Lazy<IReadOnlyList<ReleaseNote>> Notes = new(Load);
    public static Version Current { get; } = typeof(Plugin).Assembly.GetName().Version!;
    /// <summary>Newest first. Read when the window is first drawn.</summary>
    public static IReadOnlyList<ReleaseNote> Entries => Notes.Value;

    /// <summary>Whether this version is newer than the one whose changes the user has seen. Going back to an older one says nothing new.</summary>
    public static bool IsNew(string seen) => !Version.TryParse(seen, out var version) || version < Current;

    private static IReadOnlyList<ReleaseNote> Load()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("DuckbillLedger.ReleaseHistory") ?? throw new InvalidDataException("The release history is missing.");
        return Parse(stream);
    }

    public static IReadOnlyList<ReleaseNote> Parse(Stream stream)
    {
        var notes = JsonSerializer.Deserialize<ReleaseNote[]>(stream) ?? [];
        if (notes.Length == 0 || notes.Any(n => !Version.TryParse(n.Version, out _) || n.Date is not null && !DateOnly.TryParseExact(n.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                string.IsNullOrWhiteSpace(n.TitleKorean) || string.IsNullOrWhiteSpace(n.TitleEnglish) || n.Korean is not { Length: > 0 } || n.English?.Length != n.Korean.Length ||
                n.OtherKorean is null || n.OtherEnglish?.Length != n.OtherKorean.Length || n.Korean.Concat(n.English).Concat(n.OtherKorean).Concat(n.OtherEnglish).Any(string.IsNullOrWhiteSpace)) ||
            notes.Zip(notes.Skip(1)).Any(pair => Version.Parse(pair.First.Version) <= Version.Parse(pair.Second.Version)))
            throw new InvalidDataException("The release history is not valid.");
        return notes;
    }
}
