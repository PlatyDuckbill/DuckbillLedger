using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Plugin.Localization;
using DuckbillLedger.Plugin.UI;

namespace DuckbillLedger.Plugin;

/// <summary>The period whose gil stands in the server info bar of the game.</summary>
internal enum ServerBarPeriod { Off, Today, ThisSession }

/// <summary>What the user can choose. The saved file keeps its first format; older files simply lack
/// the newer values and use these defaults.</summary>
internal sealed record Preferences(UiLanguage Language = UiLanguage.Korean, int DefaultHistoryMonths = HistoryRange.DefaultMonths,
    bool AutomaticRecording = true, bool LightTheme = false, int Brightness = GameThemePalette.DefaultBrightness,
    int Depth = GameThemePalette.DefaultDepth, int Transparency = GameThemePalette.DefaultTransparency,
    MoneyPeriodPreset HomePeriod = MoneyPeriodPreset.ThisMonth, bool CombineSources = true, bool IncludeRetainers = true, bool ShowOriginals = false,
    string CurrencyOrder = "", string HiddenCurrencies = "", string HiddenCurrencyItems = "", bool HideMoves = false, ServerBarPeriod ServerBar = ServerBarPeriod.Today, string SeenVersion = "")
{
    public bool IsValid => Enum.IsDefined(Language) && DefaultHistoryMonths is >= 1 and <= HistoryRange.MaxDefaultMonths &&
        Brightness == GameThemePalette.NormalizeBrightness(Brightness) && Depth == GameThemePalette.NormalizeDepth(Depth) &&
        Transparency == GameThemePalette.NormalizeTransparency(Transparency) && MoneyPeriods.Follows(HomePeriod) && Enum.IsDefined(ServerBar) && (SeenVersion == "" || Version.TryParse(SeenVersion, out _)) && CurrencyLayout.IsValid(CurrencyOrder) && CurrencyLayout.IsValid(HiddenCurrencies) && CurrencyLayout.IsValidItems(HiddenCurrencyItems);

    public Preferences Normalized() => this with
    {
        Language = Enum.IsDefined(Language) ? Language : UiLanguage.Korean,
        DefaultHistoryMonths = DefaultHistoryMonths is >= 1 and <= HistoryRange.MaxDefaultMonths ? DefaultHistoryMonths : HistoryRange.DefaultMonths,
        Brightness = GameThemePalette.NormalizeBrightness(Brightness), Depth = GameThemePalette.NormalizeDepth(Depth),
        Transparency = GameThemePalette.NormalizeTransparency(Transparency),
        HomePeriod = MoneyPeriods.Follows(HomePeriod) ? HomePeriod : MoneyPeriodPreset.ThisMonth, ServerBar = Enum.IsDefined(ServerBar) ? ServerBar : ServerBarPeriod.Today, SeenVersion = Version.TryParse(SeenVersion, out _) ? SeenVersion : "",
        CurrencyOrder = CurrencyLayout.Format(CurrencyLayout.Parse(CurrencyOrder)), HiddenCurrencies = CurrencyLayout.Format(CurrencyLayout.Parse(HiddenCurrencies)),
        HiddenCurrencyItems = CurrencyLayout.FormatItems(CurrencyLayout.ParseItems(HiddenCurrencyItems)),
    };
}
