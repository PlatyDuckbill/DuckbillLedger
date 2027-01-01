using System.Collections.Immutable;

namespace DuckbillLedger.Core.Capture;

public enum CurrencyGroupKind { Common, Hunts, Scrips, Pvp, GoldSaucer, Crescent, Cosmic, Bozja, Island, Variant, Other, Tribes }

/// <summary>Currencies that are used together. Place: they belong to one content, so the group is named also while nothing was recorded.
/// Together: once one of them was read, the others were read too, so one without a record was never there.</summary>
public sealed record CurrencyGroup(CurrencyGroupKind Kind, bool Place, bool Together, ImmutableArray<uint> Items);

/// <summary>The order of the currency page: what is used every day, then the contents from the latest to the oldest, and last the long list of the tribes. Every recorded currency is in one group.</summary>
public static class CurrencyGroups
{
    public static ImmutableArray<CurrencyGroup> All { get; } = [
        new(CurrencyGroupKind.Common, false, false, [1, 49, 48, 28, 47, 20, 21, 22]),
        new(CurrencyGroupKind.Hunts, false, true, [27, 10307, 26533, 26807]),
        new(CurrencyGroupKind.Scrips, false, true, [41784, 33913, 25199, 41785, 33914, 25200, 28063]),
        new(CurrencyGroupKind.Pvp, false, true, [25, 36656]),
        new(CurrencyGroupKind.GoldSaucer, false, true, [29, 41629, 52322]),
        // The order of the game's own window: the southern part, then the northern part. In the north the coins of the south are read as well.
        new(CurrencyGroupKind.Crescent, true, true, [45043, 45044, 47739, 51975, 51976, 51977]),
        // Nobody has seen whether the currency of one planet is read on another.
        new(CurrencyGroupKind.Cosmic, true, false, KeptCurrencyContracts.Cosmic),
        new(CurrencyGroupKind.Bozja, true, true, [31135]),
        new(CurrencyGroupKind.Island, true, true, [37549, 37550, 41668]),
        new(CurrencyGroupKind.Variant, false, true, [49125, 41079, 39885, 38534]),
        new(CurrencyGroupKind.Other, false, true, [21072, 21172, 30341]),
        new(CurrencyGroupKind.Tribes, false, true, [46178, 48084, 44472, 38952, 37854, 36657, 28188, 28187, 28186, 22525, 21935, 21081, 21080, 21079, 21074, 21073, 21077, 21078, 21075, 21076])];
}
