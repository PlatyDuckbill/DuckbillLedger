using System.Globalization;

namespace DuckbillLedger.Core.Ledger;

/// <summary>Since when one character is in the game. The host keeps the text for as long as the game runs, so that loading the plugin
/// again does not begin a new session. A plugin that is loaded in the middle of a session knows only the time from then on.</summary>
public sealed class LoginTime
{
    private sealed record Entry(CharacterKey Character, DateTimeOffset At);
    private volatile Entry? entry;
    private DateTimeOffset? login;

    public LoginTime(string? kept = null)
    {
        if (kept?.Split('|') is [var region, var id, var ticks] && int.TryParse(region, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && Enum.IsDefined((GameRegion)number) &&
            ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var content) && content != 0 &&
            long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at > DateTimeOffset.UnixEpoch.UtcTicks && at <= DateTimeOffset.MaxValue.UtcTicks)
            entry = new(new((GameRegion)number, content), new(at, TimeSpan.Zero));
    }

    public string? Kept => entry is { } known ? string.Create(CultureInfo.InvariantCulture, $"{(int)known.Character.Region}|{known.Character.ContentId}|{known.At.UtcTicks}") : null;

    /// <summary>The game said that a character came in. Which one is known a little later.</summary>
    public void LoggedIn(DateTimeOffset now) => login = now.ToUniversalTime();

    /// <summary>The character that is played now. True when a session began with it.</summary>
    public bool Seen(CharacterKey character, DateTimeOffset now)
    {
        now = now.ToUniversalTime();
        // A clock that was set back would put the start in the future.
        if (login is null && entry is { } known && known.Character == character && known.At <= now) return false;
        entry = new(character, login is { } at && at <= now ? at : now); login = null;
        return true;
    }

    /// <summary>The last session stays known after the character left, until the next one begins.</summary>
    public DateTimeOffset? Since(CharacterKey character) => entry is { } known && known.Character == character ? known.At : null;
}
