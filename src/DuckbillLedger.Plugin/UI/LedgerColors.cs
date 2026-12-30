using System.Numerics;

namespace DuckbillLedger.Plugin.UI;

/// <summary>Meaning of colours on every page. Green is income, red is expense and gold is a choice.
/// Text and signs always say the same, so no page depends on colour alone.</summary>
internal static class LedgerColors
{
    private static GameThemePalette? Theme => GameThemeScope.Current;
    private static Vector4 Role(uint light, uint dark) => GameThemePalette.Hex(Theme is { Light: true } ? light : dark);
    public static Vector4 Income => Role(0x236b50, 0x76d6af);
    public static Vector4 Expense => Role(0xa43d3d, 0xf1a09d);
    public static Vector4 Information => Role(0x275f9c, 0x9dc5ff);
    public static Vector4 Accent => Theme?.Accent ?? GameThemePalette.Hex(0xf0cb78);
    public static Vector4 Text => Theme?.Text ?? Vector4.One;
    public static Vector4 Muted => Theme?.Muted ?? new(.7f, .7f, .7f, 1);
    public static Vector4 Panel => Theme?.Inset ?? new(.075f, .095f, .09f, .98f);
    public static Vector4 Border => (Theme?.Border ?? new(.22f, .31f, .27f, 1)) with { W = .4f };
}
