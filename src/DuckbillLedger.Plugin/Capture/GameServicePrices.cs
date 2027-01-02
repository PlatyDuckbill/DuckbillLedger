using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core.Capture;
using Lumina.Excel.Sheets;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Reads what a person takes when the character talks to them, away from game callbacks. Most people take nothing. Without it nothing is explained by it.</summary>
internal sealed class GameServicePrices(IDataManager data, IPluginLog log)
{
    private readonly Dictionary<uint, Task<ImmutableArray<ServicePrice>>> people = [];
    private bool warned;
    public int People => people.Count;

    /// <summary>Framework only. Asking again costs nothing.</summary>
    public void Ask(uint person)
    {
        if (people.ContainsKey(person)) return;
        if (people.Count >= 512) people.Clear();
        people.Add(person, Task.Run(() => ServiceSheets.Read(person, data.GetExcelSheet<ENpcBase>(), data.GetExcelSheet<Warp>(), data.GetExcelSheet<ChocoboTaxiStand>(), data.GetExcelSheet<MateriaGrade>(), data.GetExcelSheet<TripleTriad>(), data.GetExcelSheet<CustomTalk>())));
    }

    /// <returns>Null while it is being read.</returns>
    public IReadOnlyList<ServicePrice>? Of(uint person)
    {
        if (!people.TryGetValue(person, out var read)) return [];
        if (!read.IsCompleted) return null;
        if (read.IsCompletedSuccessfully) return read.Result;
        if (!warned) { warned = true; log.Warning(read.Exception!.GetBaseException(), "DuckbillLedger: prices of people unavailable; what they take stays unknown"); }
        return [];
    }
}
