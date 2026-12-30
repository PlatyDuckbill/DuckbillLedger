namespace DuckbillLedger.Core.Ledger;

/// <summary>Records in which an asset with this name changed. Names come from the game language, so the
/// matching saved assets are found first. Values are compared as text, like every other condition.</summary>
public sealed record AssetNameFilter(string Text, string Assets = "", int Count = 0)
{
    public const int MaximumLength = 64, MaximumAssets = 512;
    public bool IsValid => Text.Length is > 0 and <= MaximumLength && Text.Trim() == Text && Count is >= 0 and <= MaximumAssets && (Count == 0) == (Assets.Length == 0);
    public string[] Keys => Assets.Length == 0 ? [] : Assets.Split('\n');
    public static AssetNameFilter? For(string text)
    {
        text = text.Trim(); if (text.Length > MaximumLength) text = text[..MaximumLength].Trim();
        return text.Length == 0 ? null : new(text);
    }
}
