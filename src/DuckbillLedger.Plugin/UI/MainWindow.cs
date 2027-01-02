using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;
using DuckbillLedger.Plugin.Capture;
using DuckbillLedger.Infrastructure.Catalog;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Diagnostics;

namespace DuckbillLedger.Plugin.UI;

/// <summary>Saved-ledger browser. Draw consumes prepared DTOs, with no game or disk reads.</summary>
internal sealed partial class MainWindow : Window
{
    private readonly UiText text;
    private readonly Action openDiagnostics;
    private readonly LedgerBrowser browser;
    private readonly CharacterCapture capture;
    private readonly AssetNameCache names;
    private readonly SavedAssetBrowser assets;
    private string assetSearch = "", assetSourceKey = "";
    private readonly string configRoot;
    private string databasePath = "", characterId = "fffffffffffffffe", lastOpened = "";
    private bool offline = true, gapsOnly, rawHistory;
    private bool scopeAttentionOnly;
    private string annotationEditor = "", annotationNote = "";
    private int annotationClassification;
    private long annotationPrevious;
    private bool annotationSaving;
    private bool refreshAnnotationOnOpen;
    private int statisticsPeriod = (int)StatisticsPeriod.Month;
    private string annotationSearch = "";
    private int annotationFilterCategory;
    private bool annotationIncludeCleared;
    private long selectedAnnotation;
    private UserAnnotationQuery appliedAnnotationQuery = new();
    private WeakReference<DashboardSnapshot>? annotationAttemptedSnapshot, statisticsAttemptedSnapshot;
    private StatisticsPeriod? statisticsAttemptedPeriod;
    private int statisticsData;
    private WeakReference<DashboardSnapshot>? quantityAttemptedSnapshot;
    private StatisticsPeriod? quantityAttemptedPeriod;
    private string from = "", to = "", itemId = "", domain = "", restoreDirectory = "";
    private AssetKey? exactAssetFilter;
    private bool? assetCurrencyFilter;
    private MoneyHistoryScope? moneyScopeFilter;
    private StatisticsFlowSelection? statisticsFlowFilter;
    private bool quantityRecordsOnly;
    private int confidence, defaultMonths;
    private int automaticCause;
    private MoneySourceGroup? sourceGroupFilter;
    private bool moneyEstimates = true;
    private bool unresolvedMoneyOnly;
    private string? filterError;
    private readonly PlaceNames places;
    private long selectedCommit;
    private long selectedActivity;
    private ActivityPage? displayedActivityPage;
    private HistoryRange lastAppliedRange;
    private HistoryFilter? lastAppliedConditions;
    private bool openHistory;
    private bool defaultPeriodDraft = true, periodDraftDirty;

    public MainWindow(UiText text, Preferences preferences, bool readOnly, bool recovered, Func<Preferences, bool> savePreferences, Action openDiagnostics,
        LedgerBrowser browser, CharacterCapture capture, AssetNameCache names, PlaceNames places, ILedgerIcons icons, string configRoot) : base("DuckbillLedger###DuckbillLedger.Main")
    {
        this.text = text; this.preferences = preferences; preferencesReadOnly = readOnly; preferencesRecovered = recovered; this.savePreferences = savePreferences;
        monthsDraft = defaultMonths = preferences.DefaultHistoryMonths; this.openDiagnostics = openDiagnostics;
        browser.SetStartPeriod(preferences.HomePeriod);
        this.browser = browser; this.capture = capture; this.configRoot = configRoot;
        this.names = names; this.places = places; this.icons = icons;
        browser.AssetNames = names.ResolveAsync;
        assets = new(names);
        SetDates(browser.State.Filter.Range);
        lastAppliedRange = browser.State.Filter.Range;
        Size = new Vector2(1060, 720); SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new() { MinimumSize = new Vector2(520, 400), MaximumSize = new Vector2(float.MaxValue) };
    }

    private static WeakReference<DashboardSnapshot>? CaptureRequestSnapshot(DashboardSnapshot? snapshot) =>
        snapshot is null ? null : new(snapshot);
    private static bool MatchesRequestSnapshot(WeakReference<DashboardSnapshot>? attempted, DashboardSnapshot? current) =>
        attempted is not null && attempted.TryGetTarget(out var previous) && ReferenceEquals(previous, current);

    private void SetDefaultMonths(int months)
    {
        defaultMonths = months;
        browser.SetDefaultMonths(months);
        if (defaultPeriodDraft && !periodDraftDirty) SetDates(HistoryRange.RecentMonths(DateTimeOffset.Now, months));
    }
    public override void PreDraw()
    {
        WindowName = T(TextKey.MainTitle) + "###DuckbillLedger.Main";
    }
    public override void OnOpen()
    {
        if (UpdatesUnread) ShowUpdates?.Invoke();
        if (!refreshAnnotationOnOpen) return;
        refreshAnnotationOnOpen = false;
        var state = browser.State;
        if (state.Path is not null && !state.Busy) browser.Refresh();
    }
    public override void OnClose()
    {
        if (annotationSaving || linkSaving) refreshAnnotationOnOpen = true;
        browser.Cancel();
    }
    public Task StopAssetBrowsingAsync() => assets.StopAsync();
    private string T(TextKey key) => text.Get(key);
    private bool Button(TextKey key, string id) => GameThemeChrome.Button(T(key) + "###" + id);
    private string C(Confidence value) => T(value switch { Confidence.Confirmed => TextKey.Confirmed, Confidence.Estimated => TextKey.Estimated, _ => TextKey.Unclassified });
    private string Coverage(DomainCoverage value) => T(value switch { DomainCoverage.LastKnown => TextKey.LastKnown, DomainCoverage.Gap => TextKey.CoverageGap, _ => TextKey.Unverified });
    private string Name(AssetKey asset, string saved, LedgerBrowserState state) => names.Display(asset, saved, state.Purpose == LedgerPurpose.Offline);
    private string Cause(FlowCause cause) => T(cause switch { FlowCause.ItemUse => TextKey.CauseItemUse,
        FlowCause.ItemObtained => TextKey.CauseItemObtained, FlowCause.NpcSale => TextKey.CauseNpcSale,
        FlowCause.NpcPurchase => TextKey.CauseNpcPurchase, FlowCause.ItemDiscard => TextKey.CauseItemDiscard,
        FlowCause.CraftResult => TextKey.CauseCraftResult, FlowCause.DesynthesisInput => TextKey.CauseDesynthesisInput,
        FlowCause.ReductionInput => TextKey.CauseReductionInput, FlowCause.MateriaExtraction => TextKey.CauseMateriaExtraction,
        FlowCause.MailReceived => TextKey.CauseMailReceived, FlowCause.ItemExchange => TextKey.CauseItemExchange,
        FlowCause.Crafting => TextKey.CauseCrafting, FlowCause.MateriaMeld => TextKey.CauseMateriaMeld,
        FlowCause.MateriaLoss => TextKey.CauseMateriaLoss, FlowCause.DyeUse => TextKey.CauseDyeUse,
        FlowCause.ItemHandedOver => TextKey.CauseItemHandedOver,
        FlowCause.DesynthesisResult => TextKey.CauseDesynthesisResult, FlowCause.ReductionResult => TextKey.CauseReductionResult,
        FlowCause.RouletteBonus => TextKey.CauseRouletteBonus, FlowCause.AdventurerBonus => TextKey.CauseAdventurerBonus,
        FlowCause.DutyGil => TextKey.CauseDutyGil, FlowCause.FirstTimeBonus => TextKey.CauseFirstTimeBonus, FlowCause.GilObtained => TextKey.CauseGilObtained,
        FlowCause.RetainerTransfer => TextKey.CauseRetainerTransfer, FlowCause.MarketPurchase => TextKey.CauseMarketPurchase,
        FlowCause.MarketSale => TextKey.CauseMarketSale, FlowCause.MarketSaleAway => TextKey.CauseMarketSaleAway,
        FlowCause.Teleport => TextKey.CauseTeleport, FlowCause.Repair => TextKey.CauseRepair, FlowCause.MarketListing => TextKey.CauseMarketListing, FlowCause.DutyLoot => TextKey.CauseDutyLoot, FlowCause.DutyFinish => TextKey.CauseDutyFinish, FlowCause.RetainerItem => TextKey.CauseRetainerItem, FlowCause.SaddlebagItem => TextKey.CauseSaddlebagItem, FlowCause.CurrencyObtained => TextKey.CauseCurrencyObtained,
        FlowCause.QuestGil => TextKey.CauseQuestGil, FlowCause.ServerBonus => TextKey.CauseServerBonus, FlowCause.CompanyChestPut => TextKey.CauseCompanyChestPut, FlowCause.CompanyChestTaken => TextKey.CauseCompanyChestTaken,
        FlowCause.Donation => TextKey.CauseDonation, FlowCause.RepairReward => TextKey.CauseRepairReward, FlowCause.Received => TextKey.CauseReceived, FlowCause.GilSpent => TextKey.CauseGilSpent,
        FlowCause.MailSent => TextKey.CauseMailSent, FlowCause.MannequinPurchase => TextKey.CauseMannequinPurchase,
        FlowCause.ItemOpened => TextKey.CauseItemOpened, FlowCause.ItemAppraised => TextKey.CauseItemAppraised, FlowCause.MapDeciphered => TextKey.CauseMapDeciphered, FlowCause.EnemyDrop => TextKey.CauseEnemyDrop,
        FlowCause.CompanyItemPut => TextKey.CauseCompanyItemPut, FlowCause.CompanyItemTaken => TextKey.CauseCompanyItemTaken, FlowCause.FishCaught => TextKey.CauseFishCaught, FlowCause.PrizeWon => TextKey.CausePrizeWon,
        FlowCause.CardSale => TextKey.CauseCardSale, FlowCause.PaidTravel => TextKey.CausePaidTravel, FlowCause.ChocoboPorter => TextKey.CauseChocoboPorter, FlowCause.MeldFee => TextKey.CauseMeldFee, FlowCause.EventFee => TextKey.CauseEventFee,
        FlowCause.LotteryTicket => TextKey.CauseLotteryTicket, FlowCause.CardMatch => TextKey.CauseCardMatch, FlowCause.WeeklyLottery => TextKey.CauseWeeklyLottery, FlowCause.PointExchange => TextKey.CausePointExchange,
        _ => TextKey.Unclassified });
    private string AssetCaption(AssetKey asset, string saved, LedgerBrowserState s) => FormatAssetName(asset, Name(asset, saved, s));
    private string FormatAssetName(AssetKey asset, string displayed) => displayed +
        (asset.IsHq ? " HQ" : "") + (asset.IsCollectable ? $" · {T(TextKey.Collectability)} {asset.Collectability?.ToString() ?? T(TextKey.Unknown)}" : "");
    private string Location(LedgerDomain value, LedgerBrowserState state)
    {
        if (value == MarketSales.Place(state.Character)) return T(TextKey.MarketPlace);
        if (value.Kind == "character" && CharacterCurrencyProjector.TryWallet(value.Container, out var id))
            return T(TextKey.CurrencyWallet) + " · " + Name(new(AssetNamespace.Item, id), "Item " + id.ToString(CultureInfo.InvariantCulture), state);
        return value.Kind == "character" ? value.Container switch
    { >= 0 and <= 3 => T(TextKey.BagLocation) + " " + (value.Container + 1), 2000 => T(TextKey.WalletLocation),
        2001 => T(TextKey.CrystalLocation), 1000 => T(TextKey.EquippedLocation), 2004 => T(TextKey.KeyItemsLocation),
        CharacterCabinetProjector.Container => T(TextKey.CabinetLocation),
        CharacterDresserProjector.Container => T(TextKey.DresserLocation),
        3200 => Armoury(TextKey.GearOffHand), 3201 => Armoury(TextKey.GearHead), 3202 => Armoury(TextKey.GearBody),
        3203 => Armoury(TextKey.GearHands), 3205 => Armoury(TextKey.GearLegs), 3206 => Armoury(TextKey.GearFeet),
        3207 => Armoury(TextKey.GearEars), 3208 => Armoury(TextKey.GearNeck), 3209 => Armoury(TextKey.GearWrists),
        3300 => Armoury(TextKey.GearRings), 3400 => Armoury(TextKey.GearSoulCrystal), 3500 => Armoury(TextKey.GearMainHand),
        _ => value.ToString() } : value.Kind == "retainer" && Retainers(state).Retainers.FirstOrDefault(r => r.Id == value.OwnerId) is { } retainer
            ? retainer.Name + (value.Container switch { 12000 => "", 12001 => " · " + T(TextKey.CrystalLocation), 11000 => " · " + T(TextKey.EquippedLocation), _ => " · " + T(TextKey.RetainerBag) }) : value.ToString();
    }
    private string Armoury(TextKey part) => T(TextKey.ArmouryLocation) + " · " + T(part);

    public override void Draw()
    {
        using var content = GameThemeChrome.Content();
        GameThemeChrome.WindowSurface();
        var status = capture.Status;
        browser.FollowRecording(status.Recording);
        var s = browser.State;
        var sourceJustOpened = s.Path is not null && s.Path != lastOpened && s.Dashboard is not null;
        ApplyHistoryNavigation(s);
        TrackLinkSource(s);
        if (sourceJustOpened || lastAppliedConditions is not { } previous || previous.ItemId != s.Filter.ItemId || previous.ExactAsset != s.Filter.ExactAsset || previous.Domain != s.Filter.Domain ||
            previous.Confidence != s.Filter.Confidence || previous.GapsOnly != s.Filter.GapsOnly || previous.Cause != s.Filter.Cause || previous.Group != s.Filter.Group || previous.Named != s.Filter.Named ||
            previous.AssetCurrency != s.Filter.AssetCurrency || previous.StatisticsFlow != s.Filter.StatisticsFlow || previous.QuantityRecordsOnly != s.Filter.QuantityRecordsOnly ||
            previous.UnresolvedMoneyOnly != s.Filter.UnresolvedMoneyOnly || previous.MoneyScope != s.Filter.MoneyScope)
        {
            SetFilterInputs(s.Filter);
            lastAppliedConditions = s.Filter;
        }
        if (!ReferenceEquals(s.ActivitiesPage, displayedActivityPage))
        { displayedActivityPage = s.ActivitiesPage; if (s.ActivityDetail?.RootCommit != selectedActivity) selectedActivity = 0; }
        if (s.Filter.Range != lastAppliedRange)
        {
            if (!periodDraftDirty) { SetDates(s.Filter.Range); defaultPeriodDraft = s.UsesDefaultPeriod; }
            lastAppliedRange = s.Filter.Range;
        }
        if (s.Path is not null && s.Path != lastOpened)
        {
            SetDates(s.Filter.Range); defaultPeriodDraft = s.UsesDefaultPeriod; periodDraftDirty = false;
            selectedCommit = selectedActivity = 0; filterError = null; historyReturnTab = null; openHistory = false;
            databasePath = lastOpened = s.Path; characterId = s.Character.ContentId.ToString("x16"); offline = s.Purpose == LedgerPurpose.Offline;
            annotationEditor = annotationNote = annotationSearch = ""; annotationFilterCategory = 0; annotationIncludeCleared = false; selectedAnnotation = 0;
            appliedAnnotationQuery = new();
            annotationAttemptedSnapshot = statisticsAttemptedSnapshot = null; statisticsAttemptedPeriod = null;
            quantityAttemptedSnapshot = null; quantityAttemptedPeriod = null;
        }
        DrawNavigation(status);
        DrawProblems(s, status);
        // The menu and problems stay in place. Only the page below them scrolls.
        var visible = ImGui.BeginChild("Page", Vector2.Zero);
        try { if (visible) DrawPage(s, status, sourceJustOpened); }
        finally { ImGui.EndChild(); }
    }

    private void DrawPage(LedgerBrowserState s, CaptureStatus status, bool sourceJustOpened)
    {
        SelectPage();
        ShowPage("Settings", s, () => DrawSettings(s, sourceJustOpened));
        if (page == "Settings") return;
        if (s.Path is null) { DrawNoLedger(s, status); return; }
        ShowPage("Dashboard", s, () => DrawHome(s));
        ShowPage("History", s, () => DrawHistoryPage(s));
        ShowPage("Sources", s, () => DrawAnalysis(s, DrawSources));
        ShowPage("Compare", s, () => DrawAnalysis(s, DrawComparedPeriods, comparison: true));
        ShowPage("Balance", s, () => DrawAnalysis(s, DrawBalance, balance: true));
        ShowPage("Places", s, () => DrawAnalysis(s, DrawPlaces));
        ShowPage("Items", s, () => DrawAnalysis(s, DrawItemChanges));
        ShowPage("Owned", s, () => DrawOwned(s));
        ShowPage("Money", s, () => { DrawAnalysisMenu(); ImGui.Spacing(); if (Button(TextKey.RecordsSimple, "MoneySimple")) GoTo("Sources"); DrawPageTools(s, period: false); DrawDashboard(s); });
        ShowPage("Statistics", s, () => { DrawAnalysisMenu(); ImGui.Spacing(); if (Button(TextKey.RecordsSimple, "StatisticsSimple")) GoTo("Items"); DrawPageTools(s, period: true); DrawStatistics(s); });
        ShowPage("Assets", s, () => { DrawHoldingsMenu(); DrawPageTools(s, period: false); DrawHoldings(s); });
        ShowPage("Locations", s, () => { DrawHoldingsMenu(); DrawPageTools(s, period: false); DrawCoverage(s); });
    }

    private void DrawPageTools(LedgerBrowserState s, bool period)
    {
        DrawFilterReset(s);
        if (period) DrawFilters(s);
        ImGui.Separator();
        DrawViewContext(s, period);
    }

    private void DrawCapture()
    {
        var c = capture.Status;
        var r = c.Recording;
        ImGui.TextWrapped(T(TextKey.CaptureNotice));
        if (Button(c.Requested ? TextKey.StopRecording : TextKey.StartRecording, "CaptureToggle")) capture.Request(!c.Requested);
        ImGui.SameLine();
        var available = r.Phase == RecordingPhase.Ready && r.Path is not null;
        ImGui.BeginDisabled(!available);
        try
        {
            if (Button(TextKey.OpenCurrentLedger, "OpenCurrentLedger"))
                browser.Open(r.Path!, r.Session.Character, LedgerPurpose.Character);
        }
        finally { ImGui.EndDisabled(); }
        var phase = r.Phase switch
        {
            RecordingPhase.Opening => TextKey.RecordingOpening,
            RecordingPhase.Closing => TextKey.RecordingClosing,
            RecordingPhase.Faulted => TextKey.OperationFailed,
            RecordingPhase.Ready when r.Storage is { Availability: LedgerAvailability.Unavailable } => TextKey.RecordingRetry,
            RecordingPhase.Ready => TextKey.RecordingActive,
            _ => c.Requested ? TextKey.RecordingWaiting : TextKey.RecordingStopped,
        };
        ImGui.TextWrapped(T(phase));
        if (c.Active && r.Phase == RecordingPhase.Ready)
        {
            ImGui.TextWrapped($"{T(TextKey.CaptureCoverage)}: {(c.NeedsBags ? T(TextKey.Unknown) : T(TextKey.LastKnown))} / {(c.NeedsGil ? T(TextKey.Unknown) : T(TextKey.LastKnown))} / {(c.NeedsCrystals ? T(TextKey.Unknown) : T(TextKey.LastKnown))} / {(c.NeedsEquipped ? T(TextKey.Unknown) : T(TextKey.LastKnown))} · {T(TextKey.CaptureReads)} {c.Reads}");
            ImGui.TextUnformatted($"{T(TextKey.ArmouryLocation)}: {c.ObservedArmouryContainers}/{CharacterArmouryProjector.Containers.Length} · {T(TextKey.LastKnown)}");
            ImGui.TextUnformatted($"{T(TextKey.KeyItemsLocation)}: {(c.NeedsKeyItems ? T(TextKey.Unknown) : T(TextKey.LastKnown))}");
            ImGui.TextUnformatted($"{T(TextKey.CurrencyWallet)}: {c.ObservedCurrencies}/{CharacterCurrencyContracts.All.Length} · {T(TextKey.CurrencyContracts)} {c.ValidCurrencyContracts}/{CharacterCurrencyContracts.All.Length}");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.CurrencySupportNotice));
            DrawReadback(c);
        }
        if (r.Storage is { } storage) DrawRecordingStorage(storage);
        if (GameThemeChrome.Disclosure(T(TextKey.RetainerEvidenceTitle) + "###RetainerEvidence"))
        {
            ImGui.TextWrapped(T(TextKey.RetainerEvidenceNotice));
            if (c.Retainers.Current is { } current)
            {
                var e = current.Comparison;
                ImGui.TextWrapped($"R{current.Alias} · {e.State} · CurrentSessionCache={e.CurrentSessionCache} · Slots={e.CacheSlots}/{e.PhysicalSlots} · MatchingAssets={e.MatchingAssets} · DifferentAssets={e.DifferentAssets} · Unsupported={e.UnsupportedAssets} · GilMatches={e.GilMatches?.ToString() ?? T(TextKey.Unknown)}");
                ImGui.TextUnformatted(current.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
            }
            else ImGui.TextUnformatted(T(TextKey.RetainerEvidenceWaiting));
            if (Button(TextKey.RetainerEvidenceCopy, "RetainerEvidenceCopy"))
                ImGui.SetClipboardText("Plugin=" + typeof(Plugin).Assembly.GetName().Version + "\n" + RetainerEvidence.Report(c.Retainers));
            ImGui.Separator();
            var receive = c.Receiving;
            ImGui.TextWrapped(T(TextKey.RetainerReceiveNotice));
            ImGui.BeginDisabled(receive.Hooks < 0 || !receive.Requested && (!c.Active || r.Phase != RecordingPhase.Ready));
            try
            {
                if (Button(receive.Requested ? TextKey.RetainerReceiveStop : TextKey.RetainerReceiveStart, "RetainerReceiveToggle"))
                    capture.RequestRetainerReceive(!receive.Requested);
            }
            finally { ImGui.EndDisabled(); }
            ImGui.SameLine();
            if (Button(TextKey.RetainerReceiveCopy, "RetainerReceiveCopy"))
                ImGui.SetClipboardText($"Plugin={typeof(Plugin).Assembly.GetName().Version}; Hooks={receive.Hooks}; InFlight={receive.InFlight}\n{receive.Environment}\n" + RetainerReceiveReport.Create(receive.Data) + "\n" + RetainerEvidence.Report(c.Retainers));
            var d = receive.Data;
            ImGui.TextWrapped($"Hooks={receive.Hooks}/4 · Accepted={d.Accepted} · Processed={d.Processed} · Pending={d.Pending} · Dropped={d.Dropped} · Stale={d.Stale} · Invalid={d.Invalid} · EvictedGroups={d.EvictedGroups} · EvictedRecords={d.EvictedRecords}");
            if (receive.Error is not null) ImGui.TextWrapped(T(TextKey.OperationFailed) + " " + receive.Error);
        }
        if (c.Requested)
        {
            ImGui.TextWrapped($"{T(TextKey.CauseMatching)} · {T(TextKey.CauseContracts)} {(c.ContractsReady ? $"{c.ValidContracts}/{CauseLogContracts.Expected.Count}" : T(TextKey.Working))} · {T(TextKey.CauseMatched)} {c.Causes.Matching.Matched} · {T(TextKey.CausePending)} {c.Causes.Matching.Quantities}/{c.Causes.Matching.Logs}+{c.Causes.Queued} · {T(TextKey.CauseAmbiguous)} {c.Causes.Matching.Ambiguous} · {T(TextKey.CauseUnmatched)} {c.Causes.Matching.Unmatched}");
            if (c.Causes.Dropped > 0 || c.LostCauseCallbacks > 0)
                ImGui.TextWrapped($"{T(TextKey.CauseDropped)} {c.Causes.Dropped}/{c.LostCauseCallbacks}");
            if (c.Causes.Error is not null) ImGui.TextWrapped(T(TextKey.OperationFailed) + " " + c.Causes.Error);
        }
        if (r.LastClosed is { } closed && !closed.Storage.CleanShutdown)
        { ImGui.TextWrapped(T(TextKey.UnsavedRecording) + " " + closed.Path); DrawRecordingStorage(closed.Storage); }
        if (c.Error is not null || r.Error is not null) ImGui.TextWrapped(T(TextKey.OperationFailed) + " " + (c.Error ?? r.Error));
    }

    private string ReadbackReason(ReadbackIssue issue) => T(issue switch
    {
        ReadbackIssue.Accepted => TextKey.LastKnown,
        ReadbackIssue.ContractUnavailable => TextKey.ReadbackContract, ReadbackIssue.AddressUnavailable => TextKey.ReadbackAddress,
        ReadbackIssue.ContainerMissing => TextKey.ReadbackContainer, ReadbackIssue.NotLoaded => TextKey.ReadbackUnloaded,
        ReadbackIssue.ContainerTypeMismatch or ReadbackIssue.InvalidBounds or ReadbackIssue.InvalidLayout => TextKey.ReadbackLayout,
        ReadbackIssue.MissingPhysicalRow => TextKey.ReadbackMissing, ReadbackIssue.DuplicatePhysicalRow => TextKey.ReadbackDuplicate,
        ReadbackIssue.SymbolicRow => TextKey.ReadbackSymbolic, ReadbackIssue.InvalidFlags => TextKey.ReadbackFlags,
        ReadbackIssue.InvalidQuantity => TextKey.ReadbackQuantity, ReadbackIssue.GetterUnavailable => TextKey.ReadbackGetter,
        ReadbackIssue.GetterMismatch => TextKey.ReadbackMismatch, ReadbackIssue.SheetSlotMismatch => TextKey.ReadbackSheetSlot,
        ReadbackIssue.ItemNamespaceMismatch => TextKey.ReadbackNamespace, _ => TextKey.Unknown,
    });

    private void DrawReadback(CaptureStatus status)
    {
        if (!GameThemeChrome.Disclosure(T(TextKey.ReadbackTitle) + "###Readback")) return;
        ImGui.TextWrapped(T(TextKey.ReadbackNotice));
        if (status.Readback is not { } readback) { ImGui.TextUnformatted(T(TextKey.Unknown)); return; }
        ImGui.TextUnformatted(T(TextKey.KeyItemsLocation) + " · " + ReadbackReason(readback.KeyItems));
        if (readback.Wallets.IsDefault) return;
        foreach (var wallet in readback.Wallets.Take(10))
        {
            var name = names.Display(new(AssetNamespace.Item, wallet.ItemId), "Item " + wallet.ItemId.ToString(CultureInfo.InvariantCulture), synthetic: false);
            ImGui.TextUnformatted(name + " · " + ReadbackReason(wallet.Issue));
        }
    }

    private void DrawStoredLedgers(LedgerBrowserState s)
    {
        if (Button(TextKey.ListStoredLedgers, "ListStoredLedgers")) browser.LoadStoredLedgers(configRoot);
        if (s.StoredLedgers is not { } catalog) return;
        ImGui.TextWrapped(T(TextKey.StoredLedgerListNotice));
        ImGui.TextUnformatted($"{T(TextKey.StoredLedgerScan)} {catalog.Scanned:N0} · {T(TextKey.BackupExcluded)} {catalog.Excluded:N0}");
        if (catalog.Truncated) ImGui.TextWrapped(T(TextKey.StoredLedgerListTruncated));
        if (catalog.Items.IsEmpty) ImGui.TextUnformatted(T(TextKey.NoStoredLedgers));
        foreach (var candidate in catalog.Items)
        {
            ImGui.PushID(candidate.Character.ContentId.ToString("x16", CultureInfo.InvariantCulture));
            try
            {
                ImGui.TextUnformatted($"{candidate.Character.ContentId:x16} · {T(TextKey.ViewCommit)} {(candidate.LastCommit is { } last ? $"#{last}" : T(TextKey.Unknown))} · {candidate.LastSavedAt?.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(candidate.Error ?? candidate.Path);
                ImGui.BeginDisabled(!candidate.Readable);
                try
                {
                    if (Button(TextKey.OpenDatabase, "OpenListedLedger"))
                    {
                        databasePath = candidate.Path; characterId = candidate.Character.ContentId.ToString("x16", CultureInfo.InvariantCulture); offline = false;
                        browser.Open(candidate.Path, candidate.Character, LedgerPurpose.Character);
                    }
                }
                finally { ImGui.EndDisabled(); }
            }
            finally { ImGui.PopID(); }
        }
        ImGui.Separator();
    }

    private void CopySupportStatus(LedgerBrowserState s)
    {
        var status = capture.Status;
        var captureSummary = new CaptureSupportStatus(status.Requested, status.Active, status.NeedsBags, status.NeedsGil,
            status.NeedsCrystals, status.NeedsEquipped, status.NeedsKeyItems, status.ObservedArmouryContainers,
            status.ObservedCurrencies, status.ValidCurrencyContracts, status.Reads, status.Rejected, status.Error is not null,
            status.Receiving.Hooks, status.Receiving.Data.Dropped, status.Readback, status.Explained);
        var assetMatch = s.Dashboard is { } dashboard && assets.HasSource($"{s.Path}|{dashboard.Dataset:N}|{dashboard.Revision:N}|{s.Purpose}",
            s.AssetTotals, s.Purpose == LedgerPurpose.Offline);
        ImGui.SetClipboardText(LedgerSupportReport.Create(new(typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "unknown",
            DateTimeOffset.UtcNow, s, status.Recording, captureSummary, assets.State, assetMatch, names.CachedCount, names.PendingCount)));
    }

    private void DrawRecordingStorage(LedgerStorageStatus storage)
    {
        ViewParagraph($"{T(TextKey.CaptureSaved)} {storage.Completed}/{storage.Accepted} · {T(TextKey.CapturePending)} {storage.Pending} · {T(TextKey.CaptureRejected)} {storage.Rejected} · {T(TextKey.CaptureGaps)} {storage.GapCount}");
        if (storage.PendingGapSignals > 0)
            ViewParagraph(string.Format(CultureInfo.CurrentCulture,T(TextKey.RecordingGapWaiting),storage.PendingGapSignals));
        if (storage.Error is not null) ImGui.TextWrapped(T(TextKey.OperationFailed) + " " + storage.Error);
    }

    private void DrawViewContext(LedgerBrowserState s, bool showPeriod)
    {
        // Use the same committed browser snapshot as the tab body, never the editable
        // Offline checkbox or a second, potentially newer browser.State read.
        if (s.Purpose == LedgerPurpose.Offline)
        {
            ImGui.TextDisabled(T(TextKey.ViewOfflineShort));
            if (ImGui.IsItemHovered() && s.Path is not null) ImGui.SetTooltip(s.Path);
        }
        if (showPeriod)
            ImGui.TextWrapped($"{s.Filter.Range.FromUtc.ToLocalTime():yyyy-MM-dd HH:mm} ~ {s.Filter.Range.ToUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
        var conditions = FilterConditions(s);
        if (conditions.Count > 0) ImGui.TextWrapped(T(TextKey.ActiveFilters) + ": " + string.Join(" · ", conditions));
        if (s.Purpose != LedgerPurpose.Offline && conditions.Count == 0) return;
        ImGui.PushID("ViewContextActions");
        try
        {
            ImGui.BeginDisabled(s.Busy);
            try
            {
                if (conditions.Count > 0 && Button(TextKey.ShowAllRecords, "ShowAll")) ResetFilterView(s);
                if (s.Purpose == LedgerPurpose.Offline)
                {
                    if (conditions.Count > 0) ImGui.SameLine();
                    var current = capture.Status.Recording;
                    ImGui.BeginDisabled(current.Phase != RecordingPhase.Ready || current.Path is null);
                    try
                    {
                        if (Button(TextKey.OpenCurrentLedger, "OpenCurrent")) browser.Open(current.Path!, current.Session.Character, LedgerPurpose.Character);
                    }
                    finally { ImGui.EndDisabled(); }
                }
            }
            finally { ImGui.EndDisabled(); }
        }
        finally { ImGui.PopID(); }
    }

    private void SetFilterInputs(HistoryFilter filter)
    {
        itemId = filter.ItemId?.ToString(CultureInfo.InvariantCulture) ?? "";
        exactAssetFilter = filter.ExactAsset;
        assetCurrencyFilter = filter.AssetCurrency;
        moneyScopeFilter = filter.MoneyScope;
        statisticsFlowFilter = filter.StatisticsFlow;
        quantityRecordsOnly = filter.QuantityRecordsOnly;
        domain = filter.Domain ?? "";
        confidence = filter.Confidence is { } value ? (int)value + 1 : 0;
        gapsOnly = filter.GapsOnly;
        automaticCause = filter.Cause is { } cause ? (int)cause + 1 : 0;
        sourceGroupFilter = filter.Group;
        unresolvedMoneyOnly = filter.UnresolvedMoneyOnly;
    }

    private string MoneyScopeLabel(MoneyHistoryScope scope) => T(scope switch
    {
        MoneyHistoryScope.WalletEvidence => TextKey.MoneyWalletEvidence,
        MoneyHistoryScope.WalletUnapplied => TextKey.WalletRecordUnapplied,
        MoneyHistoryScope.WalletUnknownUnit => TextKey.WalletRecordUnknownUnit,
        MoneyHistoryScope.WalletBaselines => TextKey.WalletRecordBaseline,
        MoneyHistoryScope.WalletCompared => TextKey.WalletRecordCompared,
        MoneyHistoryScope.ConfirmedSource => TextKey.MoneyConfirmedSource,
        MoneyHistoryScope.Income => TextKey.HomeIncome, MoneyHistoryScope.Expense => TextKey.HomeExpense,
        _ => TextKey.MoneySourceWithEstimates
    });

    private string StatisticsScopeLabel(StatisticsFlowSelection row) =>
        $"{T(TextKey.StatisticsRecordedSource)} · {T(row.IsCurrency ? TextKey.TrendCurrency : TextKey.TrendItems)} · {Cause(row.RecordedCause)}";

    private void ClearStatisticsScope()
    {
        statisticsFlowFilter = null;
        quantityRecordsOnly = false;
    }

    private void DrawFilterReset(LedgerBrowserState s)
    {
        if (Button(TextKey.ShowAllRecords, "ShowAllRecords"))
            ResetFilterView(s);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.ResetFiltersHint));
        ImGui.SameLine(); if (Button(TextKey.Refresh, "Refresh")) browser.Refresh();
        DrawProgress(s);
        var conditions = FilterConditions(s);
        if (conditions.Count > 0) ImGui.TextWrapped(T(TextKey.ActiveFilters) + ": " + string.Join(" · ", conditions));
    }

    private List<string> FilterConditions(LedgerBrowserState s)
    {
        var conditions = new List<string>(4);
        if (s.Filter.ExactAsset is { } exact) conditions.Add(T(TextKey.ExactAssetFilter) + ": " + AssetCaption(exact, "Item " + exact.Id.ToString(CultureInfo.InvariantCulture), s));
        else if (s.Filter.ItemId is { } item) conditions.Add($"#{item}");
        if (s.Filter.AssetCurrency is { } currency) conditions.Add(T(TextKey.AssetUnit) + ": " + UnitLabel(currency));
        if (s.Filter.Domain is { } location) conditions.Add(Location(LedgerKeys.ParseDomain(location), s));
        if (s.Filter.Named is { } named) conditions.Add(T(TextKey.RecordSearch) + ": " + named.Text);
        if (s.Filter.Confidence is { } certainty) conditions.Add(C(certainty));
        if (s.Filter.GapsOnly) conditions.Add(T(TextKey.GapsOnly));
        if (s.Filter.Cause is { } cause) conditions.Add(Source(cause, s.Filter.Group));
        if (s.Filter.UnresolvedMoneyOnly) conditions.Add(T(TextKey.MoneyUnresolvedOnly));
        if (s.Filter.MoneyScope is { } scope) conditions.Add(MoneyScopeLabel(scope));
        if (s.Filter.StatisticsFlow is { } row) conditions.Add(StatisticsScopeLabel(row));
        if (s.Filter.QuantityRecordsOnly) conditions.Add(T(TextKey.QuantityRecordsOnly));
        return conditions;
    }

    private void ResetFilterView(LedgerBrowserState s)
    {
        SetFilterInputs(new(s.Filter.Range));
        SetDates(s.Filter.Range);
        defaultPeriodDraft = s.UsesDefaultPeriod; periodDraftDirty = false;
        filterError = null; selectedCommit = selectedActivity = 0;
        assetSearch = ""; assets.Search("");
        annotationSearch = ""; annotationFilterCategory = 0; annotationIncludeCleared = false; selectedAnnotation = 0; annotationEditor = "";
        appliedAnnotationQuery = new();
        appliedLinkQuery = new(); includeUnlinked = false; selectedLinkRecord = 0; linkAnchor = null;
        browser.ResetFilters();
    }

    private void OpenRelatedHistory(LedgerBrowserState s, HistoryFilter filter, HistoryOrigin origin = HistoryOrigin.Dashboard)
    {
        if (s.Dashboard is not { } source || !browser.TryOpenRelatedHistory(s, filter, origin)) return;
        enteringHistory = new(source);
        historyReturnScroll = pageScroll;
        if (origin == HistoryOrigin.Dashboard) moneyOrigin = page;
    }

    private void SetDates(HistoryRange range)
    {
        from = HistoryRangeInput.Format(range.FromUtc, TimeZoneInfo.Local);
        to = HistoryRangeInput.Format(range.ToUtc, TimeZoneInfo.Local);
    }

    private void DrawFilters(LedgerBrowserState s)
    {
        if (!GameThemeChrome.Disclosure(T(TextKey.Filters) + "###Filters")) return;
        ViewHelp(TextKey.RecordTimeBasis);
        if (Button(TextKey.Today, "Today")) DraftMoneyPeriod(MoneyPeriodPreset.Today);
        ViewSameLine(TextKey.Last7Days); if (Button(TextKey.Last7Days, "Last7")) DraftMoneyPeriod(MoneyPeriodPreset.Last7Days);
        ViewSameLine(TextKey.DefaultPeriod); if (Button(TextKey.DefaultPeriod, "DefaultPeriod")) DraftMoneyPeriod(MoneyPeriodPreset.DefaultRecent);
        ViewSameLine(TextKey.AllTime); if (Button(TextKey.AllTime, "AllTime")) DraftMoneyPeriod(MoneyPeriodPreset.AllTime);
        if (ViewInput(TextKey.FromLocal,"From",ref from,64)) { defaultPeriodDraft = false; periodDraftDirty = true; }
        if (ViewInput(TextKey.ToLocal,"To",ref to,64)) { defaultPeriodDraft = false; periodDraftDirty = true; }
        ImGui.BeginDisabled(unresolvedMoneyOnly);
        try
        {
            if (ViewInput(TextKey.ItemFilter,"Item",ref itemId,16)) { exactAssetFilter = null; assetCurrencyFilter = null; moneyScopeFilter = null; ClearStatisticsScope(); }
            if (exactAssetFilter is { } exact)
            {
                ImGui.TextWrapped(T(TextKey.ExactAssetFilter) + ": " + AssetCaption(exact, "Item " + exact.Id.ToString(CultureInfo.InvariantCulture), s));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(LedgerKeys.Asset(exact) + "\n" + T(TextKey.ExactAssetFilterNotice));
                if (!unresolvedMoneyOnly && moneyScopeFilter is null && statisticsFlowFilter is null)
                {
                    var unit = assetCurrencyFilter switch { true => 1, false => 2, _ => 0 };
                    if (ViewCombo(TextKey.AssetUnit,"AssetUnit",ref unit,[T(TextKey.Any),UnitLabel(true),UnitLabel(false)]))
                        assetCurrencyFilter = unit switch { 1 => true, 2 => false, _ => null };
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.AssetUnitNotice));
                }
                if (Button(TextKey.ClearExactAssetFilter, "ClearExactAsset")) { exactAssetFilter = null; assetCurrencyFilter = null; moneyScopeFilter = null; ClearStatisticsScope(); }
            }
            if (ViewInput(TextKey.DomainFilter,"Domain",ref domain,128)) moneyScopeFilter = null;
        }
        finally { ImGui.EndDisabled(); }
        ViewCombo(TextKey.CauseConfidence,"Confidence",ref confidence,[T(TextKey.Any),T(TextKey.Unclassified),T(TextKey.Estimated),T(TextKey.Confirmed)]);
        ImGui.Checkbox(T(TextKey.GapsOnly) + "###GapsOnly", ref gapsOnly);
        ImGui.BeginDisabled(!s.Character.IsValid);
        try
        {
            if (ImGui.Checkbox(T(TextKey.MoneyUnresolvedOnly) + "###UnresolvedMoneyOnly", ref unresolvedMoneyOnly) && unresolvedMoneyOnly)
            { itemId = "1"; exactAssetFilter = new(AssetNamespace.Item, 1); assetCurrencyFilter = null; moneyScopeFilter = null; ClearStatisticsScope(); domain = new LedgerDomain("character", s.Character.ContentId, 2000).ToString(); automaticCause = confidence = 0; }
        }
        finally { ImGui.EndDisabled(); }
        var causes = new[] { T(TextKey.Any) }.Concat(Enum.GetValues<FlowCause>().Select(Cause)).ToArray();
        ImGui.BeginDisabled(unresolvedMoneyOnly);
        try { if (ViewCombo(TextKey.MoneySource,"AutomaticCause",ref automaticCause,causes)) { moneyScopeFilter = null; statisticsFlowFilter = null; sourceGroupFilter = null; } }
        finally { ImGui.EndDisabled(); }
        if (moneyScopeFilter is { } scope)
        {
            ImGui.TextWrapped(MoneyScopeLabel(scope));
            if (Button(TextKey.ClearMoneyScope, "ClearMoneyScope")) moneyScopeFilter = null;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.ClearMoneyScopeNotice));
        }
        if (statisticsFlowFilter is not null || quantityRecordsOnly)
        {
            if (statisticsFlowFilter is { } row) ViewParagraph(StatisticsScopeLabel(row));
            if (quantityRecordsOnly) ViewParagraph(T(TextKey.QuantityRecordsOnly));
            if (Button(TextKey.ClearStatisticsScope, "ClearStatisticsScope")) ClearStatisticsScope();
        }
        if (Button(TextKey.ApplyFilters, "ApplyFilters"))
        {
            try
            {
                if (!HistoryRangeInput.TryParse(from, out var start) ||
                    !HistoryRangeInput.TryParse(to, out var end)) throw new FormatException();
                uint? item = string.IsNullOrWhiteSpace(itemId) ? null : uint.Parse(itemId, CultureInfo.InvariantCulture);
                var location = string.IsNullOrWhiteSpace(domain) ? null : domain.Trim();
                if (location is not null && !LedgerKeys.ParseDomain(location).IsValid || item == 0) throw new FormatException();
                var filter = new HistoryFilter(new(start, end), item, location, confidence == 0 ? null : (Confidence)(confidence - 1), gapsOnly,
                    automaticCause == 0 ? null : (FlowCause)(automaticCause - 1), unresolvedMoneyOnly)
                    { ExactAsset = exactAssetFilter, AssetCurrency = assetCurrencyFilter, MoneyScope = moneyScopeFilter, StatisticsFlow = statisticsFlowFilter, QuantityRecordsOnly = quantityRecordsOnly, Group = unresolvedMoneyOnly || automaticCause == 0 ? null : sourceGroupFilter };
                filterError = null; selectedCommit = 0; periodDraftDirty = false;
                browser.Refresh(filter, useDefaultPeriod: defaultPeriodDraft);
            }
            catch (Exception e) when (e is FormatException or ArgumentException or OverflowException or IndexOutOfRangeException) { filterError = T(TextKey.InvalidFilter); }
        }
        if (filterError is not null) ImGui.TextUnformatted(filterError);
        if (s.Filter.Range.ToUtc - s.Filter.Range.FromUtc > TimeSpan.FromDays(184)) ImGui.TextWrapped(T(TextKey.LongRangeNotice));
    }

    private void DrawDashboard(LedgerBrowserState s)
    {
        if (ShowMoneyComparison(s)) return;
        if (ShowWalletBalances(s)) return;
        if (DrawMoneyPeriodControls(s)) s = s with { Busy = true };
        if (DrawMoneyLiveControls(s)) s = s with { Busy = true };
        if (s.Dashboard is not { } d) return;
        DrawMoneyFlow(s);
        ImGui.Spacing(); ImGui.Separator(); ImGui.TextUnformatted(T(TextKey.RecentRecords));
        var recentCount = s.ActivitiesPage is not null ? Math.Min(s.Activities.Length, 10) : d.Recent.Length;
        var recentHeight = (Math.Clamp(recentCount, 2, 6) + 1) * ImGui.GetFrameHeightWithSpacing();
        var recentVisible = ImGui.BeginChild("DashboardRecent", new Vector2(0, recentHeight), true, ImGuiWindowFlags.HorizontalScrollbar);
        try
        {
            if (recentVisible)
            {
                if (s.ActivitiesPage is not null) foreach (var row in s.Activities.Take(10)) DrawActivity(row, s);
                else foreach (var row in d.Recent) DrawRow(row, s);
                if (recentCount == 0) ImGui.TextDisabled(T(TextKey.NoRecords));
            }
        }
        finally { ImGui.EndChild(); }
        ImGui.Spacing();
        if (!GameThemeChrome.Disclosure(T(TextKey.MoneyTechnicalDetails) + "###DashboardTechnical")) return;
        ImGui.TextWrapped(T(TextKey.SavedDatabase) + $" · SQLite {d.SqliteVersion} · {T(TextKey.ViewCommit)} #{d.Fence}");
        ImGui.TextUnformatted(T(TextKey.LastSaved) + " " + (d.LastSavedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? T(TextKey.Unknown)));
        var recording = capture.Status.Recording;
        var live = recording.Path == s.Path && recording.Phase == RecordingPhase.Ready;
        ImGui.TextUnformatted(T(TextKey.SessionEnded) + " " + (live ? T(TextKey.RecordingActive) : d.CleanShutdown ? T(TextKey.Clean) : T(TextKey.Unclean)));
        ImGui.TextWrapped(T(TextKey.ConfirmedOnly));
        ImGui.TextUnformatted($"{T(TextKey.UnconfirmedCount)}: {d.UnconfirmedFlows} · {T(TextKey.UnverifiedCount)}: {d.UnverifiedUpdates}");
        DrawCaptureScope(s, false);
        DrawCurrencyHoldings(s);
        ImGui.Separator(); ImGui.TextUnformatted(T(TextKey.PeriodConfirmedFlows));
        DrawTotals(s);
    }

    private void DrawCaptureScope(LedgerBrowserState s, bool locationTab)
    {
        if (ScopeNow(s) is not { } scope) return;
        if (scope.Supported > 0)
            ImGui.TextWrapped($"{T(TextKey.ScopeSupported)} · {T(TextKey.LastKnown)} {scope.LastKnown}/{scope.Supported} · {T(TextKey.NeverObserved)} {scope.NeverObserved} · {T(TextKey.CoverageGap)} {scope.Gaps - scope.LastSeen} · {T(TextKey.Unverified)} {scope.Unverified}{ScopeAbsent(scope)}");
        else ImGui.TextWrapped(T(TextKey.ScopeOutsideRegistry));
        if (!GameThemeChrome.Disclosure(T(TextKey.ScopeTitle) + (locationTab ? "###ScopeLocations" : "###ScopeDashboard"),
            locationTab ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None)) return;
        ImGui.TextWrapped(T(scope.LocationFiltered ? TextKey.ScopeFiltered : TextKey.ScopeNotice));
        if (scope.AdditionalRecorded > 0) ImGui.TextUnformatted($"{T(TextKey.ScopeAdditional)}: {scope.AdditionalRecorded}");
        ImGui.Checkbox(T(TextKey.ScopeAttentionOnly) + (locationTab ? "###ScopeAttentionLocations" : "###ScopeAttentionDashboard"), ref scopeAttentionOnly);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T(TextKey.ScopeAttentionNotice));
        var displayed = 0;
        foreach (var row in scope.Domains)
        {
            if (scopeAttentionOnly && !row.NeedsReview) continue;
            displayed++;
            var label = row.LastSeen ? TextKey.ScopeLastSeen : row.Observation switch
            {
                ScopeObservation.LastKnown => TextKey.LastKnown,
                ScopeObservation.Gap => TextKey.CoverageGap,
                ScopeObservation.Unverified => TextKey.Unverified,
                ScopeObservation.NotInGame => TextKey.ScopeNotInGame,
                _ => TextKey.NeverObserved,
            };
            var title = Location(row.Domain, s) + " · " + T(label) + (row.Supported ? "" : " · " + T(TextKey.ScopeOutsideRegistry));
            if (!ImGui.TreeNodeEx(title + "###ScopeDomain" + row.Domain, ImGuiTreeNodeFlags.None)) continue;
            try
            {
                if (row.LastSeen) ImGui.TextWrapped(T(TextKey.ScopeLastSeenNotice));
                if (row.Stored is { } stored)
                {
                    ImGui.TextUnformatted($"{T(TextKey.ViewCommit)} #{stored.Commit}");
                    if (!string.IsNullOrWhiteSpace(stored.Reason)) ImGui.TextWrapped(stored.Reason);
                }
                else ImGui.TextWrapped(T(row.Observation == ScopeObservation.NotInGame ? TextKey.ScopeNotInGameNotice : TextKey.NeverObservedNotice));
                // A domain can have flow/log evidence without a saved quantity snapshot.
                if (GameThemeChrome.SmallButton(T(TextKey.RelatedHistory) + "###ScopeRelated" + row.Domain))
                    OpenRelatedHistory(s, s.Filter.ForLocation(row.Domain.ToString()));
            }
            finally { ImGui.TreePop(); }
        }
        if (scopeAttentionOnly && displayed == 0) ImGui.TextWrapped(T(TextKey.NoScopeAttention));
    }

    private void DrawStatistics(LedgerBrowserState s) => DrawStatisticsView(s);

    private void DrawQuantityStatistics(LedgerBrowserState s) => DrawQuantityStatisticsView(s);

    private void DrawCurrencyHoldings(LedgerBrowserState s)
    {
        if (!GameThemeChrome.Disclosure(T(TextKey.CurrencyHoldings) + "###CurrencyHoldings", ImGuiTreeNodeFlags.DefaultOpen)) return;
        ImGui.TextWrapped(T(TextKey.HoldingsNotice));
        if (s.ViewError is not null) { ImGui.TextWrapped(T(TextKey.OperationFailed) + " " + s.ViewError); return; }
        // AssetTotals are prepared on the background reader, sorted currency-first. Draw never
        // scans/aggregates the full holdings set or starts an automatic dashboard refresh.
        var values = s.AssetTotals.TakeWhile(h => h.IsCurrency).Take(32);
        var any = false;
        foreach (var holding in values)
        {
            any = true;
            var amount = holding.KnownQuantity is { } quantity ? quantity.ToString("N0", CultureInfo.CurrentCulture) : T(TextKey.Unknown);
            var title = $"{AssetCaption(holding.Asset, holding.Name, s)} · {T(TextKey.KnownLocationTotal)} {amount}" +
                (holding.Incomplete ? " · " + T(TextKey.IncompleteCoverage) : "");
            if (!ImGui.TreeNodeEx(title + "###DashboardWallet" + LedgerKeys.Asset(holding.Asset), ImGuiTreeNodeFlags.None)) continue;
            try
            {
                foreach (var location in holding.Locations.Take(32)) DrawHoldingLocation(location, s);
                if (holding.Locations.Length > 32) ImGui.TextUnformatted(T(TextKey.NarrowFilter));
                if (GameThemeChrome.SmallButton(T(TextKey.RelatedHistory) + "###WalletRelated" + LedgerKeys.Asset(holding.Asset)))
                    OpenRelatedHistory(s, s.Filter.ForAsset(holding.Asset, holding.IsCurrency));
            }
            finally { ImGui.TreePop(); }
        }
        if (!any) ImGui.TextUnformatted(T(TextKey.NoObservedHoldings));
        if (s.AssetTotals.Length > 32 && s.AssetTotals[32].IsCurrency) ImGui.TextUnformatted(T(TextKey.NarrowFilter));
    }

    private void DrawTotals(LedgerBrowserState s)
    {
        if (s.Dashboard is not { } d) return;
        ImGui.TextWrapped(T(TextKey.RecordTimeBasis));
        if (d.Totals.IsEmpty) ImGui.TextUnformatted(T(TextKey.NoConfirmedFlows));
        foreach (var total in d.Totals.Take(200))
        {
            ImGui.TextWrapped($"{Name(total.Asset, total.Name, s)} [{LedgerKeys.Asset(total.Asset)}] · {UnitLabel(total.IsCurrency)} · {T(TextKey.Acquired)} {total.Acquired:N0} · {T(TextKey.Expended)} {total.Expended:N0} · {T(TextKey.Conversion)} +{total.ConversionIn:N0}/-{total.ConversionOut:N0}");
            if (GameThemeChrome.SmallButton(T(TextKey.RelatedHistory) + $"###Related{LedgerKeys.Asset(total.Asset)}/{total.IsCurrency}"))
                OpenRelatedHistory(s, s.Filter.ForAsset(total.Asset, total.IsCurrency));
        }
        if (d.Totals.Length > 200) ImGui.TextUnformatted(T(TextKey.NarrowFilter));
    }

    private void DrawHoldings(LedgerBrowserState s) => DrawHoldingsView(s);

    private void DrawHoldingLocation(Holding h, LedgerBrowserState s)
    {
        ImGui.TextWrapped($"{Location(h.Domain, s)} · {UnitLabel(h.IsCurrency)} {h.Quantity:N0} · {Coverage(h.Coverage)} · {h.LastVerifiedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        ImGui.PushID($"Balance/{h.Domain}/{LedgerKeys.Asset(h.Asset)}/{h.IsCurrency}");
        try
        {
            ImGui.BeginDisabled(s.Busy || s.Restore is not null);
            try
            {
                if (Button(TextKey.HistoricalBalances, "OpenBalances") &&
                    browser.TryLoadHistoricalBalances(s, h.Asset, h.Domain, (StatisticsPeriod)balancePeriod))
                {
                    balanceSourceKey = BalanceSourceKey(s); balanceAsset = LedgerKeys.Asset(h.Asset); balanceDomain = h.Domain.ToString();
                    balanceInputError = null; statisticsData = 2; openBalances = true;
                }
            }
            finally { ImGui.EndDisabled(); }
        }
        finally { ImGui.PopID(); }
    }

    private void DrawCoverage(LedgerBrowserState s) => DrawCoverageView(s);

    private void DrawHistory(LedgerBrowserState s) => DrawHistoryView(s);

    private void DrawActivity(LedgerActivity row, LedgerBrowserState s)
    {
        var label = ActivityKind(row);
        var amounts = ActivitySummary(row, s);
        if (row.SelectedMoney is { } selected) amounts = $"{Source(selected.Cause, selected.Group)} · {amounts}";
        var title = $"{(selectedActivity == row.RootCommit ? "▼" : "▶")} {row.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {label}";
        if (amounts.Length > 0) title += " · " + amounts;
        if (row.Kind is not ("Annotation" or "UserLink")) title += " · " + ActivityQuality(row);
        if (ImGui.Selectable(title + "###Activity" + row.RootCommit, selectedActivity == row.RootCommit,
            ImGuiSelectableFlags.None, new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), 0)))
        { selectedActivity = selectedActivity == row.RootCommit ? 0 : row.RootCommit; if (selectedActivity != 0) browser.ExpandActivity(selectedActivity); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(title);
        if (selectedActivity != row.RootCommit) return;
        ImGui.Indent();
        try
        {
            if (ActivityNotice(row) is { } notice) ImGui.TextWrapped(T(notice));
            if (!row.Causes.IsDefaultOrEmpty && row.Causes.Length > 1) ImGui.TextWrapped(string.Join(" · ", row.Causes.Select(Cause)));
            DrawSelectedMoney(row);
            foreach (var amount in row.Amounts.Take(200)) ImGui.TextUnformatted(ActivityAmount(amount, s));
            ImGui.TextUnformatted($"{T(TextKey.ActivityEvidence)} {row.EvidenceCount}");
            if (s.ActivityDetail is not { } detail || detail.RootCommit != row.RootCommit) return;
            foreach (var record in detail.Records)
            {
                var role = record.Item.Id.Source == CauseLogContracts.LogSource ? T(TextKey.CauseLogEvidence) :
                    record.Item.Id.Source == CauseLogContracts.FlowSource ? T(TextKey.CauseMatching) : T(TextKey.QuantityChange);
                if (GameThemeChrome.Disclosure($"{role} · #{record.Item.Commit}###Evidence{row.RootCommit}_{record.Item.Commit}")) DrawObservationDetail(record, s);
            }
        }
        finally { ImGui.Unindent(); }
    }

    private string ActivityAmount(ActivityAmount amount, LedgerBrowserState s)
    {
        var name = AssetCaption(amount.Asset, amount.Name, s) + (amount.LabelsComplete ? "" : " · " + T(TextKey.ActivityLabelsIncomplete));
        if (amount.MultipleUnits) name += " · " + UnitLabel(amount.IsCurrency);
        if (!amount.FromQuantity) name += " · " + T(TextKey.ActivityFlowAmount);
        if (amount.StartingQuantity is { } starting) return $"{name} · {T(TextKey.BaselineQuantity)} {starting:N0}";
        if (amount.Change is { } change) return $"{name} {change.ToString("+#,0;-#,0;±0", CultureInfo.CurrentCulture)}";
        return name + " · " + T(amount.Applied ? TextKey.Unknown : TextKey.Unverified);
    }

    private string UnitLabel(bool? currency) => T(currency switch
    {
        true => TextKey.UnitCurrency, false => TextKey.UnitItem, _ => TextKey.UnitUnspecified
    });

    private void DrawRow(HistoryItem row, LedgerBrowserState s)
    {
        var kind = row.Kind == "UserLink" ? T(TextKey.UserLinks) : row.Kind == "Annotation" ? T(TextKey.UserAnnotation) : row.Id.Source == CauseLogContracts.LogSource ? T(TextKey.CauseLogEvidence) : row.Kind;
        if (ImGui.Selectable($"{(selectedCommit == row.Commit ? "▼" : "▶")} {row.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · #{row.Commit} · {kind} · {C(row.Confidence)} · {(row.HasGap ? T(TextKey.CoverageGap) : "")}###Record{row.Commit}", selectedCommit == row.Commit))
        {
            selectedCommit = selectedCommit == row.Commit ? 0 : row.Commit;
            if (selectedCommit != 0) browser.Expand(selectedCommit);
        }
        if (selectedCommit != row.Commit || s.Detail is not { } detail || detail.Item.Commit != row.Commit) return;
        ImGui.Indent();
        try { DrawObservationDetail(detail, s); }
        finally { ImGui.Unindent(); }
    }

    private void DrawObservationDetail(ObservationDetail detail, LedgerBrowserState s, bool preview = false)
    {
        DrawStoredEvidence(detail, s, preview);
        if (detail.UnreadableOriginal) ViewParagraph(T(TextKey.OriginalPayloadUnavailable));
        var e = detail.Original;
        if (e is not null)
        {
            if (!preview) DrawCauseLogWindow(detail, s);
            if (e.Equipment is { } equipment)
            {
                ViewParagraph(T(TextKey.EquipmentRawNotice));
                DrawEquipmentValues(equipment, s);
            }
            for (var i = 0; i < e.Updates.Length; i++)
            {
                var update = e.Updates[i];
                var proof = i < detail.UpdateEvidence.Length ? detail.UpdateEvidence[i] : default;
                ImGui.Separator();
                var kind = T(proof.IsBaseline switch
                {
                    true => TextKey.BaselineObservation, false => TextKey.QuantityChange, null => TextKey.ObservationTypeUnknown
                });
                ViewParagraph($"{Location(update.Domain, s)} · {kind} · {OriginalAssertion(proof.Assertion)}");
                if (update.Values.IsEmpty)
                {
                    var empty = T(proof.IsBaseline == true ? TextKey.EmptyBaselineObservation : TextKey.OriginalNoValues);
                    ViewParagraph($"{empty} · {OriginalApplication(proof.Applied)}");
                }
                for (var j = 0; j < update.Values.Length; j++)
                {
                    var value = update.Values[j];
                    var evidence = !proof.Values.IsDefault && j < proof.Values.Length ? proof.Values[j] : default;
                    var amount = proof.IsBaseline == true
                        ? $"{T(TextKey.BaselineQuantity)} {value.After:N0}"
                        : $"{value.Before?.ToString("N0") ?? T(TextKey.Unknown)} → {value.After:N0}";
                    if (proof.IsBaseline == false && value.Before is { } before)
                        amount += $" ({checked(value.After - before).ToString("+#,0;-#,0;±0", CultureInfo.CurrentCulture)})";
                    ViewParagraph($"{AssetCaption(value.Asset, value.Name, s)} · {UnitLabel(evidence.IsCurrency)} · {amount} · {OriginalApplication(evidence.Applied)}");
                }
            }
            if (!e.Flows.IsEmpty) { ImGui.Separator(); ViewParagraph(T(TextKey.OriginalFlowNotice)); }
            for (var i = 0; i < e.Flows.Length; i++)
            {
                var f = e.Flows[i];
                var proof = i < detail.FlowEvidence.Length ? detail.FlowEvidence[i] : default;
                var cause = f.Cause == FlowCause.Unspecified ? "" : Cause(f.Cause) + " · ";
                var kind = T(f.Kind switch
                {
                    FlowKind.Acquisition => TextKey.Acquired, FlowKind.Expenditure => TextKey.Expended,
                    FlowKind.Transfer => TextKey.FlowTransfer, FlowKind.Conversion => TextKey.Conversion,
                    _ => TextKey.QuantityChange
                });
                var amount = proof.Outward(f.Kind) switch
                {
                    true => $"-{f.Quantity:N0}", false => $"+{f.Quantity:N0}",
                    null => $"{f.Quantity:N0} · {T(TextKey.OriginalDirectionUnknown)}"
                };
                var saved = T(proof.Verified switch
                {
                    true => TextKey.OriginalFlowPassed, false => TextKey.OriginalFlowFailed, null => TextKey.OriginalDecisionUnknown
                });
                if (i > 0) ImGui.Spacing();
                ViewParagraph($"{cause}{kind} · {C(f.Confidence)} · {Location(f.Domain, s)}");
                ViewParagraph($"{AssetCaption(f.Asset, f.Name, s)} · {UnitLabel(proof.IsCurrency)} · {amount}");
                ViewParagraph($"{OriginalAssertion(proof.Assertion)} · {saved}");
                ViewParagraph(f.Evidence);
            }
        }
        // Keep failure reasons visible even when the structured evidence cannot be decoded.
        var showDecisions = e is null || detail.Item.HasGap || detail.FlowEvidence.Any(proof => proof.Verified != true);
        if (showDecisions) foreach (var decision in detail.Decisions) ViewParagraph(decision);
        if (!GameThemeChrome.Disclosure(T(TextKey.OriginalCaptureDetails) + "###OriginalCaptureDetails/" + detail.Item.Commit)) return;
        ViewParagraph(detail.Item.Id.ToString());
        if (detail.RecordedCauseLog is not null) ViewParagraph(detail.Item.Evidence);
        if (!showDecisions) foreach (var decision in detail.Decisions) ViewParagraph(decision);
        if (e is null) return;
        ViewParagraph($"{T(TextKey.OccurredAt)} · {e.OccurredAt?.ToLocalTime().ToString("O") ?? T(TextKey.Unknown)}");
        ViewParagraph($"{T(TextKey.Contract)} · {e.ContractVersion} · mono {e.MonotonicTicks}");
        foreach (var update in e.Updates)
        {
            ViewParagraph($"{update.Domain} · epoch {update.Epoch}");
            foreach (var value in update.Values)
                ViewParagraph($"{value.Name} [{LedgerKeys.Asset(value.Asset)}] {value.Before?.ToString("N0") ?? T(TextKey.Unknown)} → {value.After:N0}");
        }
        foreach (var f in e.Flows)
        {
            ViewParagraph($"{f.Domain} · {f.Kind} · {f.Name} [{LedgerKeys.Asset(f.Asset)}] ×{f.Quantity:N0}");
            if (f.QuantityObservation is not null || f.CauseObservation is not null)
                ViewParagraph($"{T(TextKey.CauseQuantityLink)} {f.QuantityObservation ?? T(TextKey.Unknown)} · {f.CauseObservation ?? T(TextKey.Unknown)}");
        }
    }

    private string OriginalAssertion(bool? asserted) => T(asserted switch
    {
        true => TextKey.OriginalClaimed, false => TextKey.OriginalUnverified, null => TextKey.OriginalAssertionUnknown
    });

    private string OriginalApplication(bool? applied) => T(applied switch
    {
        true => TextKey.OriginalApplied, false => TextKey.OriginalNotApplied, null => TextKey.OriginalDecisionUnknown
    });

    private string UserCategory(UserClassification classification) => T(classification switch
    {
        UserClassification.Acquisition => TextKey.Acquired, UserClassification.Expenditure => TextKey.Expended,
        UserClassification.Transfer => TextKey.FlowTransfer, UserClassification.Conversion => TextKey.Conversion,
        UserClassification.Other => TextKey.UserOther, _ => TextKey.UserNone,
    });

    private void DrawAnnotation(ObservationDetail detail, LedgerBrowserState s)
    {
        if (detail.Item.Kind is "Annotation" or "UserLink" || s.Dashboard is not { } dashboard) return;
        ImGui.PushID("UserAnnotation" + detail.Item.Commit);
        try
        {
            ImGui.TextUnformatted(T(TextKey.UserAnnotation));
            var latest = detail.Annotations?.Latest;
            if (latest is not null)
            {
                ImGui.TextUnformatted(UserCategory(latest.Classification));
                if (latest.Note.Length > 0) ImGui.TextWrapped(latest.Note);
                else if (latest.Classification == UserClassification.None) ImGui.TextUnformatted(T(TextKey.AnnotationCleared));
            }
            var editor = $"{s.Path}/{dashboard.Dataset:N}/{dashboard.Revision:N}/{detail.Item.Commit}";
            ImGui.BeginDisabled(s.Busy);
            try
            {
                if (Button(TextKey.EditUserAnnotation, "Edit"))
                {
                    annotationEditor = editor; annotationPrevious = latest?.Commit ?? 0;
                    annotationClassification = (int)(latest?.Classification ?? UserClassification.None);
                    annotationNote = latest?.Note ?? ""; annotationSaving = false;
                }
                if (annotationEditor == editor)
                {
                    if (annotationSaving && !s.Busy)
                    {
                        annotationSaving = false;
                        if (latest is not null && latest.Commit > annotationPrevious && latest.Note == annotationNote && (int)latest.Classification == annotationClassification)
                            annotationEditor = "";
                    }
                    if (annotationEditor == editor)
                    {
                        ImGui.TextWrapped(T(TextKey.UserAnnotationNotice));
                        var choices = Enum.GetValues<UserClassification>().Select(UserCategory).ToArray();
                        GameThemeChrome.Combo(T(TextKey.UserClassification) + "###Category", ref annotationClassification, choices, choices.Length);
                        ImGui.InputTextMultiline(T(TextKey.UserNote) + "###Note", ref annotationNote, LedgerAnnotations.MaximumNoteLength * 4 + 1,
                            new Vector2(Math.Max(120, ImGui.GetContentRegionAvail().X - 90), 90));
                        if (annotationNote.Length > LedgerAnnotations.MaximumNoteLength)
                        {
                            var length = LedgerAnnotations.MaximumNoteLength;
                            if (char.IsHighSurrogate(annotationNote[length - 1])) length--;
                            annotationNote = annotationNote[..length];
                        }
                        if (Button(TextKey.SaveUserAnnotation, "Save"))
                        {
                            annotationSaving = true;
                            browser.SaveAnnotation(detail.Item, annotationPrevious, (UserClassification)annotationClassification, annotationNote);
                        }
                        ImGui.SameLine();
                        if (Button(TextKey.CancelUserAnnotation, "CancelEdit")) annotationEditor = "";
                    }
                }
            }
            finally { ImGui.EndDisabled(); }
            if (detail.Annotations is { Items.IsEmpty: false } history && ImGui.TreeNode(T(TextKey.AnnotationHistory) + "###History"))
            {
                try
                {
                    foreach (var change in history.Items)
                    {
                        ImGui.TextUnformatted($"#{change.Commit} · {change.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {UserCategory(change.Classification)}");
                        if (change.Note.Length > 0) ImGui.TextWrapped(change.Note);
                        else if (change.Classification == UserClassification.None) ImGui.TextWrapped(T(TextKey.AnnotationCleared));
                    }
                    if (history.More) ImGui.TextWrapped(T(TextKey.AnnotationHistoryLimited));
                }
                finally { ImGui.TreePop(); }
            }
        }
        finally { ImGui.PopID(); }
    }

    private void DrawAnnotations(LedgerBrowserState s)
    {
        ImGui.TextWrapped(T(TextKey.UserAnnotationListNotice));
        var classifications = new[] { T(TextKey.Any) }.Concat(Enum.GetValues<UserClassification>().Select(UserCategory)).ToArray();
        GameThemeChrome.Combo(T(TextKey.UserClassification) + "###AnnotationFilter", ref annotationFilterCategory, classifications, classifications.Length);
        ImGui.InputText(T(TextKey.AnnotationSearch) + "###AnnotationSearch", ref annotationSearch, 1025);
        if (annotationSearch.Length > 256)
        {
            var length = char.IsHighSurrogate(annotationSearch[255]) ? 255 : 256;
            annotationSearch = annotationSearch[..length];
        }
        ImGui.Checkbox(T(TextKey.IncludeClearedAnnotations) + "###IncludeCleared", ref annotationIncludeCleared);
        var query = new UserAnnotationQuery(annotationFilterCategory == 0 ? null : (UserClassification?)(annotationFilterCategory - 1), annotationSearch, annotationIncludeCleared);
        ImGui.BeginDisabled(s.Busy);
        try
        {
            if (Button(TextKey.LoadAnnotations, "LoadAnnotations")) { selectedAnnotation = 0; appliedAnnotationQuery = query; annotationAttemptedSnapshot = CaptureRequestSnapshot(s.Dashboard); browser.LoadAnnotations(query, refresh: true); return; }
            ImGui.SameLine();
            if (Button(TextKey.ClearAnnotationSearch, "ClearAnnotationSearch"))
            {
                annotationFilterCategory = 0; annotationSearch = ""; annotationIncludeCleared = false; selectedAnnotation = 0;
                appliedAnnotationQuery = new(); annotationAttemptedSnapshot = CaptureRequestSnapshot(s.Dashboard); browser.LoadAnnotations(appliedAnnotationQuery, refresh: true); return;
            }
        }
        finally { ImGui.EndDisabled(); }
        if (s.UserAnnotations is not { } page)
        {
            if (!s.Busy && s.Error is null && s.Dashboard is not null && !MatchesRequestSnapshot(annotationAttemptedSnapshot, s.Dashboard))
            { annotationAttemptedSnapshot = CaptureRequestSnapshot(s.Dashboard); browser.LoadAnnotations(appliedAnnotationQuery); }
            else if (!s.Busy) ImGui.TextWrapped(T(TextKey.ViewNotLoaded));
            return;
        }
        if (!s.Busy) appliedAnnotationQuery = page.Query;
        ImGui.TextWrapped($"{T(TextKey.AppliedAnnotationQuery)} · {(page.Query.Classification is { } classification ? UserCategory(classification) : T(TextKey.Any))} · {page.Query.Contains} · {T(TextKey.ViewCommit)} #{page.Fence}");
        ImGui.BeginDisabled(s.Busy);
        try
        {
            if (Button(TextKey.FirstAnnotations, "FirstAnnotations")) { selectedAnnotation = 0; browser.NextAnnotations(first: true); return; }
            ImGui.SameLine(); ImGui.BeginDisabled(page.NextBeforeCommit is null);
            try { if (Button(TextKey.NextAnnotations, "NextAnnotations")) { selectedAnnotation = 0; browser.NextAnnotations(); return; } }
            finally { ImGui.EndDisabled(); }
            ImGui.SameLine();
            if (Button(TextKey.ExportAnnotations, "ExportAnnotations")) browser.ExportAnnotations(Path.Combine(configRoot, "exports", Stamp() + "-user-notes.csv"));
        }
        finally { ImGui.EndDisabled(); }
        if (page.Items.IsEmpty) ImGui.TextUnformatted(T(TextKey.NoAnnotations));
        DrawAnnotationComparison(s);
        foreach (var row in page.Items)
        {
            var label = $"#{row.Record.Commit} · {row.Record.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {UserCategory(row.Annotation.Classification)} · {T(TextKey.AnnotationEditedAt)} {row.Annotation.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            if (ImGui.Selectable(label + "###AnnotationRecord" + row.Record.Commit, selectedAnnotation == row.Record.Commit))
            {
                selectedAnnotation = selectedAnnotation == row.Record.Commit ? 0 : row.Record.Commit;
                if (selectedAnnotation != 0) browser.ExpandAnnotationTarget(selectedAnnotation);
            }
            if (row.Annotation.Note.Length > 0) ImGui.TextWrapped(row.Annotation.Note);
            if (selectedAnnotation == row.Record.Commit && s.Detail is { } detail && detail.Item.Commit == selectedAnnotation)
            { ImGui.Indent(); try { DrawObservationDetail(detail, s); } finally { ImGui.Unindent(); } }
        }
    }

    private void DrawData(LedgerBrowserState s) => DrawDataView(s);

    private void DraftMoneyPeriod(MoneyPeriodPreset preset) => DraftPeriod(
        MoneyPeriods.Range(preset, DateTimeOffset.UtcNow, TimeZoneInfo.Local, defaultMonths),
        useDefault: preset == MoneyPeriodPreset.DefaultRecent);

    private void DraftPeriod(HistoryRange range, bool useDefault = false)
    { SetDates(range); defaultPeriodDraft = useDefault; periodDraftDirty = true; }

    private static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
}
