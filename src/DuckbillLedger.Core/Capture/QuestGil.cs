using System.Collections.Immutable;

namespace DuckbillLedger.Core.Capture;

/// <summary>The game tells a completed quest and received gil in two messages. A generic gil message becomes the reward of a quest only when its amount
/// is exactly the gil reward of a quest that was completed within the same second. Either message can come first, so the gil waits for a second.</summary>
public sealed class QuestGil(long ticksPerSecond)
{
    public const uint CompletedMessage = 1602, FirstQuest = 65536;
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<CauseLog> held = [];
    private readonly List<(uint Quest, long Reward, long Ticks)> completed = [];

    public int Quests { get; private set; }
    public int Named { get; private set; }
    public void Reset() { held.Clear(); completed.Clear(); }
    public void Hold(CauseLog log) => held.Add(log);

    /// <param name="reward">What the game data says that this quest pays in gil. Null: an unknown quest.</param>
    public void Completed(uint quest, long? reward, long ticks)
    {
        Quests++; if (quest <= FirstQuest || reward is not > 0) return;
        if (completed.Count >= 32) completed.RemoveAt(0);
        completed.Add((quest, reward.Value, ticks));
    }

    /// <summary>The messages that waited long enough, or all of them when the view is about to be lost.</summary>
    public ImmutableArray<CauseLog> Release(long ticks, bool all = false)
    {
        var ready = ImmutableArray.CreateBuilder<CauseLog>();
        while (held.Count > 0 && (all || ticks - held[0].MonotonicTicks >= frequency))
        {
            var log = held[0]; held.RemoveAt(0);
            var found = completed.Select((quest, i) => (quest, i)).Where(row => row.quest.Reward == log.Quantity && Math.Abs(row.quest.Ticks - log.MonotonicTicks) <= frequency).OrderBy(row => Math.Abs(row.quest.Ticks - log.MonotonicTicks)).ToArray();
            if (found.Length > 0) { completed.RemoveAt(found[0].i); log = log with { Quest = found[0].quest.Quest }; Named++; }
            ready.Add(log);
        }
        completed.RemoveAll(row => ticks - row.Ticks > 3 * frequency);
        return ready.ToImmutable();
    }
}
