using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Catalog;

/// <summary>The shown name of a saved place. The duty is named when there is one, otherwise the area.
/// Reads static data on the worker of its own cache, never while drawing.</summary>
public sealed class PlaceNames(Func<uint, bool, string?> lookup, Action<Exception>? reportError = null) : IAsyncDisposable
{
    // The two kinds of number are kept apart by the two number spaces of the shared cache.
    private readonly AssetNameCache names = new((key, _) => ValueTask.FromResult(lookup(key.Id, key.Namespace == AssetNamespace.EventItem)), reportError, 512, 64);
    public Task PendingOperation => names.PendingOperation;

    /// <summary>An empty text until the name is known, and for a place that has none.</summary>
    public string Display(CapturePlace? place)
    {
        if (place is not { IsValid: true } known) return "";
        var duty = known.Duty > 0 ? names.Display(new(AssetNamespace.EventItem, known.Duty), "") : "";
        return duty.Length > 0 ? duty : names.Display(new(AssetNamespace.Item, known.Territory), "");
    }

    /// <summary>Quests have numbers above every duty, so one lookup serves both.</summary>
    public string Quest(uint quest) => quest > QuestGil.FirstQuest ? names.Display(new(AssetNamespace.EventItem, quest), "") : "";

    public ValueTask DisposeAsync() => names.DisposeAsync();
}
