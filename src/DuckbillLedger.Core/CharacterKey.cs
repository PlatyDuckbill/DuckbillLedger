namespace DuckbillLedger.Core;

public enum GameRegion
{
    Korea,
}

/// <summary>Character identity is independent of launcher, display name and visiting world.</summary>
public readonly record struct CharacterKey
{
    public GameRegion Region { get; }
    public ulong ContentId { get; }
    public bool IsValid => Region == GameRegion.Korea && ContentId != 0;

    [System.Text.Json.Serialization.JsonConstructor]
    public CharacterKey(GameRegion region, ulong contentId)
    {
        if (region != GameRegion.Korea) throw new ArgumentOutOfRangeException(nameof(region));
        if (contentId == 0) throw new ArgumentOutOfRangeException(nameof(contentId));
        Region = region;
        ContentId = contentId;
    }
}
