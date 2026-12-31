using System.Collections.Immutable;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core.Capture;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework-only copy of the loaded enemies: whether they fell, and whether the game marks them as fought by the own party. No request, action, write or hook, and no pointer or name escapes.</summary>
internal static unsafe class EnemyReader
{
    private const uint Nobody = 0xE0000000;
    private const byte CharacterTag = 1, PartyTag = 2;

    public static ImmutableArray<EnemyView> Read(IObjectTable objects, IPartyList party)
    {
        if (objects.LocalPlayer is not { } self) return [];
        var own = new HashSet<uint> { self.EntityId };
        foreach (var member in party) if (member is { EntityId: not (0 or Nobody) }) own.Add(member.EntityId);
        var enemies = new List<IBattleNpc>();
        var helpers = new List<uint>();
        foreach (var value in objects)
        {
            if (value is not IBattleNpc { Address: not 0 } npc) continue;
            if (npc.BattleNpcKind == BattleNpcSubKind.Combatant) enemies.Add(npc);
            else if (npc.BattleNpcKind is BattleNpcSubKind.Pet or BattleNpcSubKind.Buddy && own.Contains(npc.OwnerId)) helpers.Add(npc.EntityId);
        }
        own.UnionWith(helpers);
        var result = ImmutableArray.CreateBuilder<EnemyView>(enemies.Count);
        foreach (var npc in enemies)
        {
            var enemy = (BattleChara*)npc.Address;
            result.Add(new(npc.GameObjectId, npc.IsDead || npc.CurrentHp == 0, enemy->CombatTagType is CharacterTag or PartyTag && own.Contains(enemy->CombatTaggerId.ObjectId)));
        }
        return result.ToImmutable();
    }
}
