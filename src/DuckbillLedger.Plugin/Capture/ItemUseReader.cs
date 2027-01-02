using System.Collections.Immutable;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Utility;
using DuckbillLedger.Core.Capture;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework-only copy of what the client shows while the own character uses an item: the cast, the effect of food and medicine, and the timer until the next use. No request, action, write or hook, and no pointer escapes.</summary>
internal static unsafe class ItemUseReader
{
    public static (uint Cast, ImmutableArray<UseEffect> Effects) Read(IPlayerCharacter? self, bool effects)
    {
        uint cast = 0;
        if (self is { IsCasting: true } && self.CastActionType == (byte)ActionType.Item) cast = self.CastActionId;
        else if (ActionManager.Instance() is var actions && actions is not null && actions->CastActionType == ActionType.Item && actions->CastTimeTotal > 0 && actions->CastTimeElapsed > 0) cast = actions->CastActionId;
        return (cast == 0 ? 0 : ItemUtil.GetBaseId(cast).ItemId, effects && self is not null ? [.. self.StatusList.Where(row => row.StatusId is UseWay.Food or UseWay.Medicine).Select(row => new UseEffect(row.StatusId, row.Param, row.RemainingTime))] : default);
    }

    /// <summary>The timer that the item shares with others of its kind. Null: it does not run.</summary>
    public static (float Elapsed, float Total)? Recast(uint item)
    {
        var actions = ActionManager.Instance(); if (actions is null) return null;
        var group = actions->GetRecastGroup((int)ActionType.Item, item); if (group < 0) return null;
        var timer = actions->GetRecastGroupDetail(group);
        return timer is null || !timer->IsActive ? null : (timer->Elapsed, timer->Total);
    }
}
