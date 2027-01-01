using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Plugin.Localization;
using DuckbillLedger.Plugin.UI;

namespace DuckbillLedger.Plugin;

/// <summary>What the user can choose. The saved file keeps its first format; older files simply lack
/// the newer values and use these defaults.</summary>
internal sealed record Preferences(UiLanguage Language = UiLanguage.Korean, int DefaultHistoryMonths = HistoryRange.DefaultMonths,
    bool AutomaticRecording = true, bool LightTheme = false, int Brightness = GameThemePalette.DefaultBrightness,
    int Depth = GameThemePalette.DefaultDepth, int Transparency = GameThemePalette.DefaultTransparency,
    MoneyPeriodPreset HomePeriod = MoneyPeriodPreset.ThisMonth, bool CombineSources = true, bool IncludeRetainers = true, bool ShowOriginals = false,
    string CurrencyOrder = "", string HiddenCurrencies = "", string HiddenCurrencyItems = "")
{
    public bool IsValid => Enum.IsDefined(Language) && DefaultHistoryMonths is >= 1 and <= HistoryRange.MaxDefaultMonths &&
        Brightness == GameThemePalette.NormalizeBrightness(Brightness) && Depth == GameThemePalette.NormalizeDepth(Depth) &&
        Transparency == GameThemePalette.NormalizeTransparency(Transparency) && MoneyPeriods.Follows(HomePeriod) && CurrencyLayout.IsValid(CurrencyOrder) && CurrencyLayout.IsValid(HiddenCurrencies) && CurrencyLayout.IsValidItems(HiddenCurrencyItems);

    public Preferences Normalized() => this with
    {
        Language = Enum.IsDefined(Language) ? Language : UiLanguage.Korean,
        DefaultHistoryMonths = DefaultHistoryMonths is >= 1 and <= HistoryRange.MaxDefaultMonths ? DefaultHistoryMonths : HistoryRange.DefaultMonths,
        Brightness = GameThemePalette.NormalizeBrightness(Brightness), Depth = GameThemePalette.NormalizeDepth(Depth),
        Transparency = GameThemePalette.NormalizeTransparency(Transparency),
        HomePeriod = MoneyPeriods.Follows(HomePeriod) ? HomePeriod : MoneyPeriodPreset.ThisMonth,
        CurrencyOrder = CurrencyLayout.Format(CurrencyLayout.Parse(CurrencyOrder)), HiddenCurrencies = CurrencyLayout.Format(CurrencyLayout.Parse(HiddenCurrencies)),
        HiddenCurrencyItems = CurrencyLayout.FormatItems(CurrencyLayout.ParseItems(HiddenCurrencyItems)),
    };
}
