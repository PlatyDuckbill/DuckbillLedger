using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core.Capture;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework-only copy of the mettle and the lost actions by public named fields. No request, action, write or hook, and no pointer escapes.</summary>
internal static unsafe class BozjaReader
{
    /// <returns>What was read, and in short which parts the game had.</returns>
    public static (BozjaReading Reading, string Seen) Read(ImmutableDictionary<uint, uint> known)
    {
        uint? mettle = null; uint needed = 0; ImmutableArray<LostCount> stored = default, carried = default; bool listed = false, open = false; var seen = "";
        // The state is there only inside Bozja.
        var bozja = PublicContentBozja.GetInstance(); var ready = bozja is not null && bozja->StateInitialized;
        if (ready)
        {
            mettle = bozja->State.CurrentExperience; needed = bozja->State.NeededExperience;
            if (known.Count > 0) carried = BozjaNotes.Places(bozja->State.HolsterActions, known);
        }
        var box = AgentMycItemBox.Instance(); var data = box is null ? null : box->ItemBoxData;
        if (data is not null && known.Count > 0)
        {
            open = box->IsAgentActive(); var cache = Rows(data->ItemCaches); var holster = Rows(data->ItemHolsters);
            stored = BozjaNotes.List(cache, known);
            if (carried.IsDefault) { carried = BozjaNotes.List(holster, known); listed = !carried.IsDefault; }
            seen = $" cache={cache.Count}/{cache.Count(row => known.ContainsKey((uint)Math.Max(0, row.Item1)))} holster={holster.Count}";
        }
        seen = $"area={bozja is not null} state={ready} names={known.Count > 0} list={data is not null} open={open}{seen} read={(mettle is null ? "" : "m")}{(stored.IsDefault ? "" : "s")}{(carried.IsDefault ? "" : "c")}";
        return (new(mettle, needed, stored, carried, open, listed), seen);
    }

    // The places that are used come first. Their number is believed only when that many places are used.
    private static List<(int, int)> Rows(Span<MycItemCategory> kinds)
    {
        var rows = new List<(int, int)>();
        foreach (ref var kind in kinds)
        {
            var items = kind.Items; var used = 0; while (used < items.Length && items[used].ActionId != 0) used++;
            if (kind.ItemCount > 0 && kind.ItemCount < used) used = kind.ItemCount;
            for (var i = 0; i < used; i++) rows.Add((items[i].ActionId, items[i].Count));
        }
        return rows;
    }
}

/// <summary>Names and kinds of the lost actions, read from static data away from game callbacks.</summary>
internal sealed class GameLostFinds(IDataManager data, IPluginLog log)
{
    private sealed record Snapshot(ImmutableArray<LostFindName> Names, ImmutableDictionary<uint, uint> Known);
    private Task<Snapshot>? operation;
    public ImmutableArray<LostFindName> Names => operation?.IsCompletedSuccessfully == true ? operation.Result.Names : [];
    /// <summary>The action by its own number and by its row in the list of lost actions. The two ranges do not meet.</summary>
    public ImmutableDictionary<uint, uint> Known => operation?.IsCompletedSuccessfully == true ? operation.Result.Known : ImmutableDictionary<uint, uint>.Empty;
    public void Start() => operation ??= Task.Run(() =>
    {
        try
        {
            ImmutableArray<LostFindName> names = [.. data.GetExcelSheet<MYCTemporaryItem>().Where(row => row.Action.RowId != 0 && row.Action.IsValid)
                .Select(row => new LostFindName(row.Action.RowId, row.Action.Value.Name.ExtractText(), row.Category.RowId, row.Category.ValueNullable?.Name.ExtractText() ?? "", row.Order)).DistinctBy(row => row.Action)];
            var known = names.ToDictionary(row => row.Action, row => row.Action);
            foreach (var row in data.GetExcelSheet<MYCTemporaryItem>()) if (row.RowId != 0 && known.ContainsKey(row.Action.RowId) && !known.TryAdd(row.RowId, row.Action.RowId)) throw new InvalidDataException("The numbers of the lost actions meet.");
            return new Snapshot(names, known.ToImmutableDictionary());

        }
        catch (Exception exception) { log.Warning(exception, "DuckbillLedger: lost actions unavailable; other recording continues"); return new Snapshot([], ImmutableDictionary<uint, uint>.Empty); }
    });
}
