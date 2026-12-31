namespace DuckbillLedger.Core.Capture;

/// <summary>One enemy that the client has loaded. Own: the game marks it as fought by the own character or party.</summary>
public readonly record struct EnemyView(ulong Id, bool Dead, bool Own);

/// <summary>When enemies of the own party fell outside duties. No message and no table of the game says what an enemy gave, so an item that arrives right after is only kept as that.</summary>
public sealed class EnemyDrops(long ticksPerSecond)
{
    private const int Maximum = 512;
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private Dictionary<ulong, bool> alive = [];
    private readonly List<long> fallen = [];

    /// <summary>Since the plugin started.</summary>
    public int Kills { get; private set; }
    public void Reset() { alive.Clear(); fallen.Clear(); }

    /// <summary>Only an enemy that was seen alive before can fall. The mark can come with the last hit or be gone after it.</summary>
    public void Seen(IReadOnlyList<EnemyView> enemies, long ticks)
    {
        var now = new Dictionary<ulong, bool>();
        foreach (var enemy in enemies)
        {
            if (!enemy.Dead) { if (now.Count < Maximum) now[enemy.Id] = enemy.Own; continue; }
            if (alive.TryGetValue(enemy.Id, out var own) && (own || enemy.Own)) { fallen.Add(ticks); Kills++; }
        }
        alive = now; fallen.RemoveAll(at => ticks - at > 5 * frequency);
    }

    /// <summary>The message can come a moment before the enemy is seen fallen.</summary>
    public bool Near(long ticks) => fallen.Any(at => ticks - at >= -frequency / 2 && ticks - at <= frequency * 3 / 2);
}
