using Dalamud.Configuration;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Plugin.Localization;
using Newtonsoft.Json;

namespace DuckbillLedger.Plugin;

internal sealed class Configuration : IPluginConfiguration
{
    public const int CurrentVersion = 1;
    private static readonly Preferences Defaults = new();
    public int Version { get; set; } = CurrentVersion;
    public UiLanguage Language { get; set; } = Defaults.Language;
    public int DefaultHistoryMonths { get; set; } = Defaults.DefaultHistoryMonths;
    public bool AutomaticRecording { get; set; } = Defaults.AutomaticRecording;
    public bool LightTheme { get; set; } = Defaults.LightTheme;
    public int Brightness { get; set; } = Defaults.Brightness;
    public int Depth { get; set; } = Defaults.Depth;
    public int Transparency { get; set; } = Defaults.Transparency;
    public MoneyPeriodPreset HomePeriod { get; set; } = Defaults.HomePeriod;
    public bool CombineSources { get; set; } = Defaults.CombineSources;
    public bool IncludeRetainers { get; set; } = Defaults.IncludeRetainers;
    public bool ShowOriginals { get; set; } = Defaults.ShowOriginals;
    public string CurrencyOrder { get; set; } = Defaults.CurrencyOrder;
    public string HiddenCurrencies { get; set; } = Defaults.HiddenCurrencies;
    public string HiddenCurrencyItems { get; set; } = Defaults.HiddenCurrencyItems;
    public bool HideMoves { get; set; } = Defaults.HideMoves;
    public ServerBarPeriod ServerBar { get; set; } = Defaults.ServerBar;
    public string SeenVersion { get; set; } = Defaults.SeenVersion;

    [JsonIgnore] public bool HasSupportedVersion => Version == CurrentVersion;
    [JsonIgnore] public Preferences Preferences => new(Language, DefaultHistoryMonths, AutomaticRecording, LightTheme, Brightness, Depth, Transparency, HomePeriod, CombineSources, IncludeRetainers, ShowOriginals, CurrencyOrder, HiddenCurrencies, HiddenCurrencyItems, HideMoves, ServerBar, SeenVersion);

    public static Configuration From(Preferences value) => new()
    {
        Language = value.Language, DefaultHistoryMonths = value.DefaultHistoryMonths, AutomaticRecording = value.AutomaticRecording,
        LightTheme = value.LightTheme, Brightness = value.Brightness, Depth = value.Depth, Transparency = value.Transparency, HomePeriod = value.HomePeriod, CombineSources = value.CombineSources, IncludeRetainers = value.IncludeRetainers, ShowOriginals = value.ShowOriginals,
        CurrencyOrder = value.CurrencyOrder, HiddenCurrencies = value.HiddenCurrencies, HiddenCurrencyItems = value.HiddenCurrencyItems, HideMoves = value.HideMoves, ServerBar = value.ServerBar, SeenVersion = value.SeenVersion,
    };
}
