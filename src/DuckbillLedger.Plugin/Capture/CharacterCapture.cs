using System.Diagnostics;
using System.Text.Json;
using Dalamud.Game.Chat;
using Dalamud.Game.DutyState;
using Dalamud.Utility;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Infrastructure.Storage;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace DuckbillLedger.Plugin.Capture;

internal sealed class CaptureServices(IGameInventory inventory, IChatGui chat, IDutyState duty, IObjectTable objects, IAetheryteList aetherytes, IUnlockState unlocks, IPartyList party, ITargetManager targets)
{
    public IGameInventory Inventory { get; } = inventory; public IChatGui Chat { get; } = chat; public IDutyState Duty { get; } = duty;
    public IObjectTable Objects { get; } = objects; public IAetheryteList Aetherytes { get; } = aetherytes; public IUnlockState Unlocks { get; } = unlocks; public IPartyList Party { get; } = party; public ITargetManager Targets { get; } = targets;
}

/// <summary>Starts only on request: by the user, or at login while automatic recording is on. Inventory events only invalidate a view; the diagnostic ring is unrelated.
/// All native reads and projection stay on Framework, all SQLite work is owned by the recorder.</summary>
internal sealed class CharacterCapture : IDisposable
{
    private readonly IDalamudPluginInterface plugin;
    private readonly IFramework framework;
    private readonly IPlayerState player;
    private readonly IClientState client;
    private readonly ICondition conditions;
    private readonly IPluginLog log;
    private readonly Action markInventoryUse;
    private readonly CharacterLedgerRecorder recorder;
    private readonly CharacterInventoryProjector projector = new((int)InventoryType.Currency, (int)InventoryType.Crystals, (int)InventoryType.EquippedItems);
    private readonly CharacterArmouryProjector armoury = new();
    private readonly EquipmentReadRetry equipmentRetry = new();
    private readonly CharacterCurrencyProjector currencies = new();
    private readonly CharacterKeyItemsProjector keyItems = new((int)InventoryType.KeyItems);
    private readonly CharacterEquipmentProjector equipment = new();
    private readonly GameEquipmentContracts equipmentContracts;
    private readonly GameCabinetContracts cabinetContracts;
    private readonly CharacterCabinetProjector cabinet = new();
    private readonly CharacterCabinetReader cabinetReader = new();
    private long lastCabinetRead;
    private bool cabinetErrorLogged;
    private readonly GameDresserContracts dresserContracts;
    private readonly CharacterDresserProjector dresser = new();
    private readonly CharacterDresserReader dresserReader = new();
    private long lastDresserRead;
    private bool dresserErrorLogged;
    private readonly GameCurrencyContracts currencyContracts;
    private readonly CharacterInventoryReader reader = new();
    private readonly RetainerEvidenceReader retainerReader;
    private readonly RetainerEvidenceTracker retainerEvidence = new();
    private readonly RetainerReceiveProbe receive;
    private readonly RetainerHoldingsReader holdingsReader;
    private readonly RetainerKeeper holdings;
    private readonly GameLostFinds lostFinds;
    private readonly BozjaKeeper bozja;
    private bool bozjaErrorLogged;
    private long lastBozjaRead;
    private int bozjaNotices;
    private string bozjaSeen = "";
    private readonly RetainerGilTracker retainerGil = new(Stopwatch.Frequency);
    private readonly MarketListingTracker listings = new(Stopwatch.Frequency);
    private readonly ItemMoveTracker retainerItems = new(OwnStore.Retainer, Stopwatch.Frequency), saddlebag = new(OwnStore.Saddlebag, Stopwatch.Frequency);
    private readonly ItemNoticeTracker currencyNotices = new(Stopwatch.Frequency);
    private readonly QuestGil quests = new(Stopwatch.Frequency);
    private readonly ShopTradeTracker trades = new(Stopwatch.Frequency);
    private readonly ServiceTracker paidServices = new(Stopwatch.Frequency);
    private readonly GameServicePrices servicePrices;
    private bool serviceErrorLogged;
    private readonly ItemLearnedTracker learned = new(Stopwatch.Frequency);
    private readonly ItemOpenedTracker opened = new(Stopwatch.Frequency);
    private readonly ItemUseTracker uses = new(Stopwatch.Frequency);
    private bool useErrorLogged;
    private long lastEffectRead;
    private int unclearUses;
    private readonly EnemyDrops enemies = new(Stopwatch.Frequency);
    private readonly Dictionary<uint, bool> teaches = [];
    private readonly GameShopOffers shops;
    private readonly TeleportTracker teleports = new(Stopwatch.Frequency);
    private readonly RepairTracker repairs = new(Stopwatch.Frequency);
    private readonly DutyVisit visit = new();
    private readonly DutyLoot loot = new(Stopwatch.Frequency);
    private bool holdingsErrorLogged, listingErrorLogged, teleportErrorLogged, repairErrorLogged;
    private bool retainerErrorLogged;
    private long lastRetainerRead;
    private readonly CharacterCausePipeline causes;
    private readonly CaptureWarmUp warm;
    private readonly SlowUpdate slow;
    private readonly GameCauseContracts contracts;
    private readonly object gate = new();
    private readonly RecordingRetry retry = new(Stopwatch.Frequency);
    private CaptureServices? services;
    private int requested, restart, dirty = 1;
    private bool active, initialized, disposed;
    private long reads, rejected, lastRead;
    private bool changedLast, keptErrorLogged;
    private KeptReading? keptRead;
    private long saleSequence, logSequence, ignoredLogs, lostCauseCallbacks, lastLostCauseCallbacks;
    private uint territory;
    private string? error;
    private bool causeErrorLogged, placeErrorLogged, cofferErrorLogged, storeErrorLogged, tradeErrorLogged, learnedErrorLogged, openedErrorLogged, enemyErrorLogged;
    private long completed, lastCoffers, lastEnemies;
    private ReadbackDiagnostics? readback;

    public CharacterCapture(IDalamudPluginInterface plugin, IFramework framework, IPlayerState player,
        IClientState client, ICondition conditions, IPluginLog log, string configRoot, Action markInventoryUse, IDataManager data, IGameGui gui,
        IGameInteropProvider interop)
    {
        this.plugin = plugin; this.framework = framework; this.player = player;
        this.client = client; this.conditions = conditions; this.log = log;
        this.markInventoryUse = markInventoryUse;
        retainerReader = new(gui);
        receive = new(interop, gui, log);
        warm = new(log); slow = new(log);
        holdingsReader = new(gui);
        holdings = new(ex => log.Error(ex, "DuckbillLedger: saved retainers unavailable; recording continues"));
        bozja = new(ex => log.Error(ex, "DuckbillLedger: saved Bozja state unavailable; recording continues")); lostFinds = new(data, log);
        contracts = new(data, log);
        shops = new(data, log); servicePrices = new(data, log);
        currencyContracts = new(data, log);
        equipmentContracts = new(data, log);
        cabinetContracts = new(data, log);
        dresserContracts = new(data, log);
        recorder = new(configRoot, ex => log.Error(ex, "DuckbillLedger: character recording failed"));
        causes = new(recorder.TryEnqueue, ex => log.Error(ex, "DuckbillLedger: cause matching skipped; quantity recording continues"));
    }

    /// <summary>Only what the recorder keeps ready. The whole status is for an open window.</summary>
    public CharacterRecordingStatus Recording => recorder.Status;

    public void Initialize()
    {
        if (initialized || disposed) return;
        framework.Update += Tick; initialized = true;
    }

    public void Request(bool enabled)
    {
        // A new start is a new attempt. An earlier failure must not keep the status at "problem".
        lock (gate) { retry.Reset(); if (enabled) error = null; }
        if (enabled) warm.Start();
        Volatile.Write(ref requested, enabled ? 1 : 0);
    }
    /// <summary>Ends the recording that has a problem and begins again. What was saved stays.</summary>
    public void Restart()
    {
        lock (gate) { retry.Reset(); error = null; }
        warm.Start();
        Volatile.Write(ref restart, 1); Volatile.Write(ref requested, 1);
    }
    public EquipmentReadbackContract? EquipmentNames => equipmentContracts.Snapshot;
    /// <summary>Empty until the static data is read.</summary>
    public System.Collections.Immutable.ImmutableArray<LostFindName> LostFinds => lostFinds.Names;
    public Task<UserAnnotationReceipt> SaveAnnotationAsync(LedgerReader reader, UserAnnotationCommand command, CancellationToken token) =>
        recorder.SaveAnnotationAsync(reader, command, token);
    public Task<UserLinkReceipt> SaveLinkAsync(LedgerReader reader, UserLinkCommand command, CancellationToken token) =>
        recorder.SaveLinkAsync(reader, command, token);
    public void RequestRetainerReceive(bool enabled) => receive.Request(enabled);
    public CaptureStatus Status
    {
        get { lock (gate) return new(Volatile.Read(ref requested) != 0, active, projector.NeedsBags,
            projector.NeedsGil, projector.NeedsCrystals, projector.NeedsEquipped, keyItems.NeedsView, armoury.ObservedContainers, currencies.ObservedWallets,
            currencyContracts.Valid.Count, reads, rejected, error, recorder.Status, contracts.Valid.Count, contracts.Ready,
            causes.Status, ignoredLogs, Interlocked.Read(ref lostCauseCallbacks), retainerEvidence.Snapshot, receive.Status, readback, holdings.Current,
            new(teleports.Casts, teleports.Arrivals, teleports.Found, repairs.Totals, repairs.Notices, repairs.Found, listings.Changes, listings.Found, repairs.Steps, loot.Steps) { Restarts = retry.Failures, Moves = (retainerItems.Changes, retainerItems.Found, saddlebag.Changes, saddlebag.Found), Currencies = (currencyNotices.Messages, currencyNotices.Found), Quests = (quests.Quests, quests.Named), Trades = (shops.Offers.Count, trades.Found, learned.Found), Uses = (uses.Left, uses.Found), Opened = (shops.Opened.Count, opened.Left, opened.Found), Services = (servicePrices.People, paidServices.Payments, paidServices.Found), Field = (loot.FieldCoffers, enemies.Kills, loot.FieldItems), Kept = (currencyContracts.Kept.Count, currencies.Kept.Seen, currencies.Kept.Recorded, currencies.Kept.Held), KeptFrom = (keptRead?.Stored ?? 0, keptRead?.Counted ?? 0, keptRead?.Shown ?? 0, keptRead?.Differ ?? 0, currencies.Kept.SeenOf(KeptCurrencyContracts.Cosmic), currencies.Kept.SeenOf(KeptCurrencyContracts.Crescent)) }, bozja.Current); }
    }

    private void Changed(IReadOnlyCollection<InventoryEventArgs> _) => Interlocked.Exchange(ref dirty, 1);

    private bool Ready => client.IsLoggedIn && player.IsLoaded && player.ContentId != 0 &&
        !conditions[ConditionFlag.BetweenAreas] && !conditions[ConditionFlag.BetweenAreas51] && !conditions[ConditionFlag.LoggingOut];

    // Public managed state only, read on Framework beside the value it belongs to.
    private CapturePlace? Place()
    {
        try
        {
            var place = new CapturePlace(client.TerritoryType, services!.Duty.ContentFinderCondition.RowId);
            return visit.At(place.IsValid ? place : null, DateTimeOffset.UtcNow);
        }
        catch (Exception exception)
        {
            if (!placeErrorLogged) { placeErrorLogged = true; log.Warning(exception, "DuckbillLedger: place unavailable; recording continues"); }
            return null;
        }
    }

    // A starting quantity did not change where it was read.
    private static CaptureEnvelope At(CaptureEnvelope value, CapturePlace? place) => value.Updates.Any(update => !update.IsBaseline) ? value with { Place = place } : value;

    // Loading another area keeps the character and the wallet. Logging out or another character does not.
    private bool SameWallet => client.IsLoggedIn && player.IsLoaded && !conditions[ConditionFlag.LoggingOut] &&
        projector.Session.IsValid && projector.Session.Character.ContentId == player.ContentId;

    private void LoseView(string reason, bool sameWallet = false)
    {
        // Messages that still wait belong to the view that ends here.
        FollowDuty(Stopwatch.GetTimestamp(), true);
        readback = null; equipmentRetry.Reset();
        receive.Stop();
        retainerEvidence.Reset(); holdings.Reset(); bozja.Reset(); retainerGil.Reset(); listings.Reset(); retainerItems.Reset(); saddlebag.Reset(); currencyNotices.Reset(); quests.Reset(); trades.Reset(); learned.Reset(); opened.Reset(); uses.Reset(); lastEffectRead = 0; enemies.Reset(); repairs.Reset(); if (!sameWallet) { teleports.Reset(); paidServices.Reset(); }
        causes.Invalidate();
        cabinetReader.Reset(); lastCabinetRead = 0;
        dresserReader.Reset(); lastDresserRead = 0;
        foreach (var domain in equipment.InvalidateDomains()) recorder.ReportEquipmentGap(projector.Session, reason, domain.Container);
        var domains = projector.Invalidate(sameWallet).AddRange(armoury.Invalidate()).AddRange(currencies.Invalidate()).AddRange(keyItems.Invalidate()).AddRange(cabinet.Invalidate()).AddRange(dresser.Invalidate());
        if (sameWallet) currencies.Kept.Pause(); else currencies.Kept.Forget();
        if (domains.Length > 0) recorder.ReportGap(projector.Session, domains, reason);
        Interlocked.Exchange(ref dirty, 1);
    }

    private void Tick(IFramework _)
    {
        if (disposed || !active && Volatile.Read(ref requested) == 0) return;
        if (!framework.IsInFrameworkUpdateThread) { Interlocked.Exchange(ref dirty, 1); return; }
        // The place where the first read would compile hundreds of methods inside one frame.
        if (!active && Volatile.Read(ref requested) != 0 && !warm.Ready) return;
        slow.Begin();
        try { Update(); } finally { slow.End(); }
    }

    private void Update()
    {
        lock (gate)
        {
            if (disposed) return;
            try
            {
                if (Interlocked.Exchange(ref restart, 0) != 0 | Volatile.Read(ref requested) == 0)
                {
                    StopView(); return;
                }
                if (!retry.MayRun(Stopwatch.GetTimestamp())) return;
                if (!active)
                {
                    markInventoryUse();
                    services ??= plugin.Create<CaptureServices>() ?? throw new InvalidOperationException("Inventory service unavailable.");
                    active = true;
                    services.Inventory.InventoryChangedRaw += Changed;
                    services.Chat.LogMessage += LogMessage;
                    services.Duty.DutyCompleted += Completed;
                    contracts.Start();
                    shops.Start();
                    currencyContracts.Start(); lostFinds.Start();
                    equipmentContracts.Start();
                    cabinetContracts.Start();
                    dresserContracts.Start();
                    error = null; Interlocked.Exchange(ref dirty, 1); slow.Mark("start");
                }
                if (!Ready)
                {
                    LoseView("character unavailable or area transition", SameWallet); teleports.Away(Stopwatch.GetTimestamp()); paidServices.Away(Stopwatch.GetTimestamp());
                    if (!client.IsLoggedIn || !player.IsLoaded) recorder.Select(null);
                    return;
                }
                var character = new CharacterKey(GameRegion.Korea, player.ContentId);
                if (projector.Session.IsValid && projector.Session.Character != character) LoseView("character changed");
                recorder.Select(character);
                var state = recorder.Status;
                if (state.Phase == RecordingPhase.Faulted) throw new IOException(state.Error ?? "Recording workspace failed to open.");
                if (state.Phase != RecordingPhase.Ready) return;
                if (projector.Session != state.Session)
                { projector.Begin(state.Session); armoury.Begin(state.Session); currencies.Begin(state.Session, recorder.StoredDomains); keyItems.Begin(state.Session); equipment.Begin(state.Session); cabinet.Begin(state.Session); cabinetReader.Reset(); lastCabinetRead = 0; cabinetErrorLogged = false; dresser.Begin(state.Session); dresserReader.Reset(); lastDresserRead = 0; dresserErrorLogged = false; causes.Begin(state.Session); visit.Reset(); loot.Reset(); retainerEvidence.Reset(); retainerErrorLogged = false; lastRetainerRead = 0; logSequence = saleSequence = 0; causeErrorLogged = false; territory = client.TerritoryType; Interlocked.Exchange(ref dirty, 1); }
                if (territory != client.TerritoryType)
                { LoseView("territory changed", SameWallet); territory = client.TerritoryType; }
                if (state.Path is { } ledger) { holdings.Open(ledger); bozja.Open(ledger); }
                receive.Update(state.Session, client.ClientLanguage.ToString());
                var now = Stopwatch.GetTimestamp();
                if (lastRead != 0 && Stopwatch.GetElapsedTime(lastRead, now).TotalSeconds > 5)
                    LoseView("current-view read interval exceeded five seconds", SameWallet);
                var lostCallbacks = Interlocked.Read(ref lostCauseCallbacks);
                if (lostCallbacks != lastLostCauseCallbacks) { causes.Invalidate(); lastLostCauseCallbacks = lostCallbacks; }
                FollowRetainerGil(character, now); FollowListings(character, now); FollowTeleport(now); FollowServices(character, now); FollowRepairs(character, now); FollowDuty(now); FollowTrades(character, now); FollowUses(character, now);
                // The window of the lost actions may be open for a moment only, so this does not wait for the next read of the bags.
                if (lastBozjaRead == 0 || Stopwatch.GetElapsedTime(lastBozjaRead, now) >= TimeSpan.FromMilliseconds(250)) { lastBozjaRead = now; FollowBozja(character, state); }
                slow.Mark("follow");
                // Bounded retry when incomplete, plus a one-second reconciliation read in case the
                // inventory event source misses a wallet update. Neither is a receipt/freshness proof.
                // Some currencies change without an inventory event, a moment after the item that was bought with them.
                if (Volatile.Read(ref dirty) == 0 && Stopwatch.GetElapsedTime(lastRead, now).TotalMilliseconds < (changedLast ? 300 : 1000))
                { return; }
                if (Stopwatch.GetElapsedTime(lastRead, now).TotalMilliseconds < 100)
                { return; }
                Interlocked.Exchange(ref dirty, 0); lastRead = now;
                var copied = reader.Read(currencyContracts.Valid, currencyContracts.TomestoneSlots, equipmentContracts.Snapshot); reads++;
                if (!Ready || player.ContentId != character.ContentId || territory != client.TerritoryType)
                { LoseView("context changed while copying", SameWallet); return; }
                slow.Mark("read");
                var frame = copied.Frame; readback = copied.Diagnostics;
                // Nothing of this read is used. The next one, 100 ms later, reads every place together again.
                if (equipmentRetry.ShouldRetry(frame, !projector.NeedsEquipped, armoury.ObservedContainers, now))
                { Interlocked.Exchange(ref dirty, 1); return; }
                var observedAt = DateTimeOffset.UtcNow;
                var result = projector.Project(frame, observedAt, now);
                var armouryResult = armoury.Project(frame.Armoury, observedAt, now);
                var currencyResult = currencies.Project(frame.Currencies, observedAt, now);
                var keyResult = keyItems.Project(frame.KeyItems, observedAt, now);
                var gaps = result.Gaps.AddRange(armouryResult.Gaps).AddRange(currencyResult.Gaps).AddRange(keyResult.Gaps);
                if (gaps.Length > 0) { causes.Invalidate(); recorder.ReportGap(state.Session, gaps, "current-character view unavailable"); }
                var extraObservations = armouryResult.Observations.AddRange(currencyResult.Observations).AddRange(ReadKept(frame, observedAt, now));
                if (keyResult.Observation is { } keyObservation) extraObservations = extraObservations.Add(keyObservation);
                // Read every time, so that leaving a duty is seen even when nothing changed.
                var here = Place();
                var observations = (result.Observation is { } body ? extraObservations.Insert(0, body) : extraObservations).Select(value => At(value, here)).ToArray();
                slow.Mark("compare");
                var admissionFailed = false; changedLast = observations.Length > 0;
                foreach (var observation in observations)
                {
                    if (recorder.TryEnqueue(observation) != AdmissionResult.Accepted)
                    { rejected++; admissionFailed = true; LoseView("capture admission rejected; rebaseline required"); break; }
                    if (!CauseQuantityMatch.Forward(observation)) continue;
                    causes.AddQuantity(observation); loot.Changed(now); listings.Changed(observation); currencyNotices.Changed(observation); repairs.Paid(observation); trades.Changed(observation); learned.Changed(observation); opened.Changed(observation); ChangedUses(observation);
                    if (teleports.Paid(observation)) Explain(GilPayment.Of(observation, FlowCause.Teleport, new(state.Session.Id, CauseLogContracts.LogSource, ++logSequence)), character);
                    else paidServices.Changed(observation);
                }
                slow.Mark("queue");
                if (!admissionFailed)
                {
                    foreach (var notice in currencyNotices.Take(now, () => new(state.Session.Id, CauseLogContracts.LogSource, ++logSequence))) Explain(notice, character);
                    FollowStores(character, observations, now); slow.Mark("stores"); FollowCarried(frame); slow.Mark("carried");
                    var views = frame.EquipmentContainers.IsDefault ? [new EquipmentContainerSnapshot(EquipmentObservation.Container, frame.EquipmentSlots)] : frame.EquipmentContainers;
                    foreach (var view in views)
                        if (equipment.Project(view.Container, view.Slots, observedAt, now) is { } gearCapture && recorder.TryEnqueue(gearCapture) != AdmissionResult.Accepted)
                        { rejected++; equipment.Invalidate(view.Container); recorder.ReportEquipmentGap(state.Session, "equipment capture admission rejected", view.Container); }
                    if (lastCabinetRead == 0 || Stopwatch.GetElapsedTime(lastCabinetRead, now).TotalSeconds >= 2)
                    {
                        lastCabinetRead = now;
                        try
                        {
                            var stored = cabinetReader.Read(cabinetContracts.Snapshot);
                            if (!Ready || player.ContentId != character.ContentId || territory != client.TerritoryType)
                            { LoseView("context changed while copying armoire", SameWallet); return; }
                            var cabinetResult = cabinet.Project(stored, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
                            if (!cabinetResult.Gaps.IsEmpty) recorder.ReportGap(state.Session, cabinetResult.Gaps, "player armoire unavailable");
                            if (cabinetResult.Observation is { } cabinetObservation && recorder.TryEnqueue(cabinetObservation) != AdmissionResult.Accepted)
                            { rejected++; cabinetReader.Reset(); recorder.ReportGap(state.Session, cabinet.Invalidate(), "armoire admission rejected; complete baseline required"); }
                        }
                        catch (Exception exception)
                        {
                            cabinetReader.Reset();
                            var lost = cabinet.Invalidate();
                            if (!lost.IsEmpty) recorder.ReportGap(state.Session, lost, "player armoire readback failed");
                            if (!cabinetErrorLogged) { cabinetErrorLogged = true; log.Warning(exception, "DuckbillLedger: armoire unavailable; other recording continues"); }
                        }
                    }
                }
                slow.Mark("armoire");
                if (!admissionFailed && !CaptureDresser(character, state, now)) return;
                slow.Mark("dresser");
                if (lastRetainerRead == 0 || Stopwatch.GetElapsedTime(lastRetainerRead, now) >= TimeSpan.FromSeconds(1))
                {
                    lastRetainerRead = now;
                    try
                    {
                        var retainer = retainerReader.Read(character.ContentId);
                        if (Ready && player.ContentId == character.ContentId && territory == client.TerritoryType)
                            retainerEvidence.Observe(retainer.Candidate, retainer.Comparison, DateTimeOffset.UtcNow, now);
                        else retainerEvidence.Reset();
                    }
                    catch (Exception exception)
                    {
                        // Feature-local failure; this cannot recover invalid native pointers.
                        retainerEvidence.Observe(0, new(RetainerEvidenceState.Unavailable), DateTimeOffset.UtcNow, now);
                        if (!retainerErrorLogged) { retainerErrorLogged = true; log.Error(exception, "DuckbillLedger: retainer evidence unavailable; body recording continues"); }
                    }
                    FollowRetainers(character, state); slow.Mark("retainers");
                }
            }
            catch (Exception ex)
            {
                // The player asked for recording, so it begins again by itself. Every place is read anew then.
                error = ex.Message; retry.Failed(Stopwatch.GetTimestamp()); log.Error(ex, "DuckbillLedger: character capture stopped; it begins again by itself");
                try { StopView(); } catch (Exception exception) { log.Error(exception, "DuckbillLedger: character capture did not end cleanly"); }
            }
        }
    }


    // Currencies outside the currency container. A failure here stops only them.
    private System.Collections.Immutable.ImmutableArray<CaptureEnvelope> ReadKept(CharacterInventoryFrame frame, DateTimeOffset observedAt, long now)
    {
        if (!currencyContracts.Ready) return [];
        try
        {
            keptRead = WalletReader.Read(currencyContracts.Kept); var values = keptRead.Values;
            // An item that lies in the bags is recorded there and not a second time.
            values = frame.Bags is not { } bags ? [] : values.RemoveAll(value => bags.Any(bag => bag.Slots.Any(slot => slot.Asset.Namespace == AssetNamespace.Item && slot.Asset.Id == value.ItemId)));
            return currencies.Kept.Project(values, observedAt, now);
        }
        catch (Exception exception)
        {
            currencies.Kept.Forget();
            if (!keptErrorLogged) { keptErrorLogged = true; log.Warning(exception, "DuckbillLedger: other currencies unavailable; other recording continues"); }
            return [];
        }
    }

    // Last known state beside the ledger. It never becomes a quantity record, income or expense.
    // Shown beside the currencies. It makes no record, and a failure here stops only itself.
    private void FollowBozja(CharacterKey character, CharacterRecordingStatus state)
    {
        try
        {
            var (reading, seen) = BozjaReader.Read(lostFinds.Known);
            // What the game offered, without names or amounts. It tells why something is missing.
            if (seen != bozjaSeen && bozjaNotices < 40) { bozjaSeen = seen; bozjaNotices++; log.Information("DuckbillLedger: Bozja {State}", seen); }
            if (state.Path is { } ledger && Ready && player.ContentId == character.ContentId && territory == client.TerritoryType && !reading.IsNone) bozja.Observe(ledger, reading, DateTimeOffset.UtcNow);
            else bozja.Reset();
        }
        catch (Exception exception)
        {
            bozja.Reset();
            if (!bozjaErrorLogged) { bozjaErrorLogged = true; log.Warning(exception, "DuckbillLedger: Bozja state unavailable; other recording continues"); }
        }
    }

    private void FollowRetainers(CharacterKey character, CharacterRecordingStatus state)
    {
        try
        {
            var reading = holdingsReader.Read(character.ContentId);
            if (state.Path is { } ledger && Ready && player.ContentId == character.ContentId && territory == client.TerritoryType) {
                var at = DateTimeOffset.UtcNow;
                if (holdings.Observe(ledger, reading, at) is { } sale &&
                    recorder.TryEnqueue(MarketSales.Build(sale, character, new(state.Session.Id, MarketSales.Source, ++saleSequence), at, Stopwatch.GetTimestamp())) != AdmissionResult.Accepted) rejected++;
            }
            else holdings.Reset();
        }
        catch (Exception exception)
        {
            holdings.Reset();
            if (!holdingsErrorLogged) { holdingsErrorLogged = true; log.Error(exception, "DuckbillLedger: retainers unavailable; other recording continues"); }
        }
    }

    // Between once-a-second reads two balances are compared in every frame, but only while a retainer is proven to be open.
    // A change with the same sum on both sides is saved as evidence. The wallet record itself stays as it was read.
    private void FollowRetainerGil(CharacterKey character, long now)
    {
        var owner = holdings.Owner;
        if (owner == 0) { retainerGil.Reset(); return; }
        try
        {
            if (RetainerHoldingsReader.ReadGil(owner) is not { } gil) { retainerGil.Reset(); return; }
            if (retainerGil.Observe(owner, gil.Wallet, gil.Retainer, DateTimeOffset.UtcNow, now) is not { } change) return;
            var move = new RetainerGilMove(new(projector.Session.Id, CauseLogContracts.LogSource, ++logSequence), Guid.NewGuid(), change.Retainer,
                change.WalletBefore, change.WalletAfter, change.RetainerBefore, change.RetainerAfter, change.At, change.Ticks);
            if (!move.IsValid()) return;
            if (recorder.TryEnqueue(move.Original(character)) == AdmissionResult.Accepted) { causes.AddMove(move); if (recorder.Status.Path is { } ledger) holdings.Move(ledger, move.Retainer, move.RetainerAfter - move.RetainerBefore); }
            else { rejected++; causes.Invalidate(); }
            Interlocked.Exchange(ref dirty, 1);
        }
        catch (Exception exception)
        {
            retainerGil.Reset();
            if (!holdingsErrorLogged) { holdingsErrorLogged = true; log.Error(exception, "DuckbillLedger: retainer gil unavailable; other recording continues"); }
        }
    }

    // The quantity record is already saved as it was read. This only adds what explains it.
    private void Explain(IReadEvidence? evidence, CharacterKey character)
    {
        if (evidence?.IsValid() != true) return;
        if (evidence is not ItemOpened) opened.Told(evidence.Explains, evidence is ItemNotice notice ? notice.Cause : FlowCause.Unspecified, evidence.MonotonicTicks);
        if (evidence is not ItemLearned { By: not UsedBy.Learned }) uses.Told(evidence.Explains, evidence.MonotonicTicks);
        if (recorder.TryEnqueue(evidence.Original(character)) == AdmissionResult.Accepted) causes.AddMove(evidence);
        else { rejected++; causes.Invalidate(); }
    }

    private void FollowListings(CharacterKey character, long now)
    {
        var owner = holdings.Owner;
        if (owner == 0) { listings.Reset(); return; }
        try
        {
            if (listings.Observe(owner, RetainerHoldingsReader.ReadMarket(owner), now)) Interlocked.Exchange(ref dirty, 1);
            foreach (var change in listings.Take(now)) Explain(change.Saved(new(projector.Session.Id, CauseLogContracts.LogSource, ++logSequence)), character);
        }
        catch (Exception exception)
        {
            listings.Reset();
            if (!listingErrorLogged) { listingErrorLogged = true; log.Error(exception, "DuckbillLedger: market list unavailable; other recording continues"); }
        }
    }

    // Read together with the character's own places, so that both sides of a move are usually seen in the same moment.
    private void FollowStores(CharacterKey character, CaptureEnvelope[] observations, long now)
    {
        try
        {
            var owner = holdings.Owner; var changed = retainerItems.Observe(owner, owner == 0 ? null : RetainerHoldingsReader.ReadBags(owner), now);
            changed |= saddlebag.Observe(character.ContentId, SaddlebagReader.TryRead(), now);
            foreach (var observation in observations.Where(CauseQuantityMatch.Forward)) { retainerItems.Changed(observation); saddlebag.Changed(observation); }
            ObservationId Next() => new(projector.Session.Id, CauseLogContracts.LogSource, ++logSequence);
            foreach (var move in retainerItems.Take(now, Next)) Explain(move, character);
            foreach (var move in saddlebag.Take(now, Next)) Explain(move, character);
            if (changed) Interlocked.Exchange(ref dirty, 1);
        }
        catch (Exception exception)
        {
            retainerItems.Reset(); saddlebag.Reset();
            if (!storeErrorLogged) { storeErrorLogged = true; log.Error(exception, "DuckbillLedger: retainer bags or saddlebag unavailable; other recording continues"); }
        }
    }

    // Only what no message of the game explained is compared with the price tables and with what an item teaches.
    private void FollowTrades(CharacterKey character, long now)
    {
        ObservationId Next() => new(projector.Session.Id, CauseLogContracts.LogSource, ++logSequence);
        try { foreach (var trade in trades.Take(now, shops.Offers, Next)) Explain(trade, character); }
        catch (Exception exception)
        {
            trades.Reset();
            if (!tradeErrorLogged) { tradeErrorLogged = true; log.Error(exception, "DuckbillLedger: exchanges at shops skipped; other recording continues"); }
        }
        try { foreach (var use in learned.Take(now, Known, Next)) Explain(use, character); }
        catch (Exception exception) { LoseLearned(exception); }
        try { foreach (var side in opened.Take(now, shops.Opened, Next)) Explain(side, character); }
        catch (Exception exception)
        {
            opened.Reset();
            if (!openedErrorLogged) { openedErrorLogged = true; log.Error(exception, "DuckbillLedger: opened items skipped; other recording continues"); }
        }
    }

    // Public managed state of the character. The items are few, because most of what is carried teaches nothing.
    private bool Known(uint item) => shops.Row(item) is { } row && services!.Unlocks.IsItemUnlocked(row);
    private void FollowCarried(CharacterInventoryFrame frame)
    {
        if (frame.Bags is not { IsDefault: false } bags) return;
        try
        {
            foreach (var item in bags.Where(bag => bag is { Slots.IsDefault: false }).SelectMany(bag => bag.Slots).Where(slot => slot.Quantity > 0 && slot.Asset.Namespace == AssetNamespace.Item && shops.Usable(slot.Asset.Id)).Select(slot => slot.Asset.Id).Distinct())
            {
                if (!teaches.TryGetValue(item, out var teaching)) teaches[item] = teaching = shops.Row(item) is { } row && services!.Unlocks.IsItemUnlockable(row);
                if (teaching) learned.Carried(item, Known(item));
            }
        }
        catch (Exception exception) { LoseLearned(exception); }
    }
    // What is opened, and what teaches something, has a proof of its own that says more.
    private UseWay? Use(uint item) => shops.Opened.ContainsKey(item) || teaches.GetValueOrDefault(item) ? null : shops.Use(item);
    private void ChangedUses(CaptureEnvelope observation)
    {
        try { uses.Changed(observation, Use, ItemUseReader.Recast); }
        catch (Exception exception) { LoseUses(exception); }
    }
    private void FollowUses(CharacterKey character, long now)
    {
        try
        {
            var effects = lastEffectRead == 0 || Stopwatch.GetElapsedTime(lastEffectRead, now) >= TimeSpan.FromMilliseconds(250); if (effects) lastEffectRead = now;
            var seen = ItemUseReader.Read(services!.Objects.LocalPlayer, effects);
            uses.Casting(seen.Cast, now); if (!seen.Effects.IsDefault) uses.Effects(seen.Effects, now);
            foreach (var use in uses.Take(now, () => new(projector.Session.Id, CauseLogContracts.LogSource, ++logSequence))) Explain(use, character);
            if (uses.TakeUnclear() is var item and > 0 && unclearUses++ < 5 && shops.Use(item) is { } way)
                log.Information("DuckbillLedger: item {Item} left without a sign of its use (effect {Effect}, cast {Cast} s, timer {Recast} s)", item, way.Effect, way.Cast, way.Recast);
        }
        catch (Exception exception) { LoseUses(exception); }
    }
    private void LoseUses(Exception exception)
    {
        uses.Reset();
        if (!useErrorLogged) { useErrorLogged = true; log.Error(exception, "DuckbillLedger: the use of items is unavailable; other recording continues"); }
    }
    private void LoseLearned(Exception exception)
    {
        learned.Reset();
        if (!learnedErrorLogged) { learnedErrorLogged = true; log.Error(exception, "DuckbillLedger: what items teach is unavailable; other recording continues"); }
    }

    // The cast is public managed state. Prices are read once per cast, where the character still stands.
    private void FollowTeleport(long now)
    {
        try
        {
            var self = services!.Objects.LocalPlayer;
            var teleporting = self is { IsCasting: true, CastActionType: 1, CastActionId: TeleportTracker.Action };
            teleports.Here(teleporting, teleporting ? self!.CurrentCastTime : 0, teleporting ? self!.TotalCastTime : 0,
                () => [.. services.Aetherytes.Where(place => place.GilCost > 0).Select(place => (place.TerritoryId, (long)place.GilCost))], now);
        }
        catch (Exception exception)
        {
            teleports.Reset();
            if (!teleportErrorLogged) { teleportErrorLogged = true; log.Error(exception, "DuckbillLedger: teleport prices unavailable; other recording continues"); }
        }
    }

    // Public managed state. Only people of the game have a listed price, so nobody else is looked at.
    private void FollowServices(CharacterKey character, long now)
    {
        try
        {
            var person = Talking && services!.Targets.Target is { ObjectKind: Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc, BaseId: > 0 and var id } ? id : 0;
            if (person != 0) servicePrices.Ask(person);
            paidServices.Here(person, now);
            if (person != 0 && ServicePrices.SellsPoints(servicePrices.Of(person))) trades.Buying(now);
            foreach (var (quantity, proof) in paidServices.Take(now, servicePrices.Of, () => new(projector.Session.Id, CauseLogContracts.LogSource, ++logSequence)))
            {
                // The area may have changed since, and with it what waited to be explained. So the record comes along.
                if (recorder.TryEnqueue(proof.Original(character)) == AdmissionResult.Accepted) causes.AddExplained(quantity, proof);
                else { rejected++; causes.Invalidate(); }
            }
        }
        catch (Exception exception)
        {
            paidServices.Reset();
            if (!serviceErrorLogged) { serviceErrorLogged = true; log.Error(exception, "DuckbillLedger: prices of people unavailable; other recording continues"); }
        }
    }

    private bool Talking => conditions[ConditionFlag.OccupiedInEvent] || conditions[ConditionFlag.OccupiedInQuestEvent] || conditions[ConditionFlag.Occupied] || conditions[ConditionFlag.Occupied30] ||
        conditions[ConditionFlag.Occupied33] || conditions[ConditionFlag.Occupied38] || conditions[ConditionFlag.Occupied39];

    private void FollowRepairs(CharacterKey character, long now)
    {
        try
        {
            repairs.Observe(RepairListReader.TryRead(), now);
            if (repairs.Take(now) is { } paid) Explain(GilPayment.Of(paid, FlowCause.Repair, new(projector.Session.Id, CauseLogContracts.LogSource, ++logSequence)), character);
        }
        catch (Exception exception)
        {
            repairs.Reset();
            if (!repairErrorLogged) { repairErrorLogged = true; log.Error(exception, "DuckbillLedger: repair list unavailable; other recording continues"); }
        }
    }

    private bool CaptureDresser(CharacterKey character, CharacterRecordingStatus state, long now)
    {
        if (lastDresserRead != 0 && Stopwatch.GetElapsedTime(lastDresserRead, now).TotalSeconds < 2) return true;
        lastDresserRead = now;
        try
        {
            var values = dresserReader.Read(dresserContracts.Snapshot);
            if (!Ready || player.ContentId != character.ContentId || territory != client.TerritoryType)
            { LoseView("context changed while copying dresser", SameWallet); return false; }
            var result = dresser.Project(values, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
            if (!result.Gaps.IsEmpty) recorder.ReportGap(state.Session, result.Gaps, "player dresser unavailable");
            if (result.Observation is { } observation && recorder.TryEnqueue(observation) != AdmissionResult.Accepted)
            { rejected++; dresserReader.Reset(); recorder.ReportGap(state.Session, dresser.Invalidate(), "dresser admission rejected; complete baseline required"); }
        }
        catch (Exception exception)
        {
            dresserReader.Reset(); var lost = dresser.Invalidate();
            if (!lost.IsEmpty) recorder.ReportGap(state.Session, lost, "player dresser readback failed");
            if (!dresserErrorLogged) { dresserErrorLogged = true; log.Warning(exception, "DuckbillLedger: dresser unavailable; other recording continues"); }
        }
        return true;
    }

    private void StopView()
    {
        try
        {
            if (!active) return;
            // Whatever fails below, the game does not call an ended recording again.
            active = false;
            services!.Inventory.InventoryChangedRaw -= Changed;
            services.Chat.LogMessage -= LogMessage;
            services.Duty.DutyCompleted -= Completed;
            LoseView("recording stopped");
        }
        finally { recorder.Select(null); receive.Stop(); }
    }

    private void LogMessage(ILogMessage message)
    {
        if (disposed || !active || Volatile.Read(ref requested) == 0) return;
        if (!framework.IsInFrameworkUpdateThread || !Monitor.TryEnter(gate)) { Interlocked.Increment(ref lostCauseCallbacks); return; }
        try
        {
            var id = message.LogMessageId;
            if (RepairTracker.IsNotice(id)) { repairs.Told(Stopwatch.GetTimestamp(), id); Interlocked.Exchange(ref dirty, 1); return; }
            if (contracts.NamesItem(id)) loot.Message(id, Stopwatch.GetTimestamp());
            if (!contracts.Valid.Contains(id) || !Ready || !projector.Session.IsValid ||
                projector.Session.Character.ContentId != player.ContentId || recorder.Status.Session != projector.Session) return;
            if (message.ParameterCount is < 1 or > 128) { ignoredLogs++; return; }
            if (id is MarketSales.Several or MarketSales.One) { ReadSale(message, id); return; }
            if (id == DutyLoot.ListMessage)
            {
                if (TryReadCauseItem(message, 0, null, out var added) && message.TryGetIntParameter(1, out var count)) loot.Listed(added, Math.Max(count, 1)); else ignoredLogs++;
                return;
            }
            if (id == QuestGil.CompletedMessage)
            {
                if (message.TryGetIntParameter(0, out var quest) && quest > 0) quests.Completed((uint)quest, contracts.QuestReward((uint)quest), Stopwatch.GetTimestamp()); else ignoredLogs++;
                return;
            }
            if (id == ItemOpened.DecipherMessage)
            {
                if (TryReadCauseItem(message, 0, null, out var map) && TryReadKeyItem(message, 1, out var key)) opened.Deciphered(map, key, Stopwatch.GetTimestamp()); else ignoredLogs++;
                Interlocked.Exchange(ref dirty, 1); return;
            }
            var actor = Actor(message.SourceEntity);
            if (ReadCurrency(message, id, actor)) return;
            var binding = CauseLogContracts.Binding(id);
            var qty = 1;
            var gil = 0;
            uint? collectability = null;
            if (id == 3553)
            {
                if (!message.TryGetIntParameter(1, out var rating) || rating is < 0 or > ushort.MaxValue) { ignoredLogs++; return; }
                collectability = (uint)rating;
            }
            var asset = new AssetKey(AssetNamespace.Item, 1);
            if (!binding.WalletOnly && !TryReadCauseItem(message, binding.Item, collectability, out asset, binding.EventItem)) { ignoredLogs++; return; }
            if (binding.Quantity is { } quantityIndex && !message.TryGetIntParameter(quantityIndex, out qty)) { ignoredLogs++; return; }
            int? meldLosses = id is 1201 or 1202 ? qty : null;
            if (!CauseLogContracts.TryQuantity(id, qty, out qty)) { ignoredLogs++; return; }
            if (binding.Gil is { } gilIndex && !message.TryGetIntParameter(gilIndex, out gil)) { ignoredLogs++; return; }
            if (CauseLogContracts.Cause(id) == FlowCause.MarketPurchase && !MarketPurchaseReader.TryRead(asset, qty, out asset, out gil)) { ignoredLogs++; return; }
            AssetKey? counter = null;
            var counterQuantity = 0;
            if (binding.CounterItem is { } counterIndex)
            {
                if (!TryReadCauseItem(message, counterIndex, null, out var counterValue)) { ignoredLogs++; return; }
                counter = counterValue; counterQuantity = 1;
                if (binding.CounterQuantity is { } counterQtyIndex && !message.TryGetIntParameter(counterQtyIndex, out counterQuantity)) { ignoredLogs++; return; }
            }
            Explained(asset, id, qty); if (counter is { } exchanged) Explained(exchanged, id);
            var place = Place();
            var evidence = new CauseLog(new(projector.Session.Id, CauseLogContracts.LogSource, ++logSequence), Guid.NewGuid(),
                id, actor, asset, qty, gil, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), counter, counterQuantity,
                CauseLogContracts.Cause(id) == FlowCause.CraftResult ? contracts.Recipes.GetValueOrDefault(asset.Id) : null, meldLosses, place);
            // Whether it came from a coffer, or with the completion, can be known only a moment later.
            if (CauseLogContracts.Cause(id) == FlowCause.ItemObtained && place is not null) { logSequence--; loot.Hold(evidence, Occupied); Interlocked.Exchange(ref dirty, 1); return; }
            // The message that names the quest can come after the gil.
            if (CauseLogContracts.Cause(evidence) == FlowCause.GilObtained) { logSequence--; quests.Hold(evidence); Interlocked.Exchange(ref dirty, 1); return; }
            KeepLog(evidence);
        }
        catch (Exception exception)
        {
            ignoredLogs++; causes.Invalidate();
            if (!causeErrorLogged) { causeErrorLogged = true; log.Error(exception, "DuckbillLedger: cause evidence skipped; quantity recording continues"); }
        }
        finally { Monitor.Exit(gate); }
    }

    // What the game tells itself is not looked up in the price tables.
    private void Explained(AssetKey asset, uint id, long count = 0)
    {
        if (CauseLogContracts.Cause(id) == FlowCause.ItemAppraised) opened.Appraised(asset, count, Stopwatch.GetTimestamp()); else opened.Told(asset, CauseLogContracts.Cause(id), Stopwatch.GetTimestamp());
        var now = Stopwatch.GetTimestamp(); var obtained = CauseLogContracts.Cause(id) == FlowCause.ItemObtained;
        trades.Told(asset, obtained, now); if (!obtained) { learned.Told(asset, now); uses.Told(asset, now); }
    }

    // Talking, gathering, crafting and trading give items of their own.
    private bool Occupied => conditions[ConditionFlag.OccupiedInEvent] || conditions[ConditionFlag.OccupiedInQuestEvent] || conditions[ConditionFlag.OccupiedInCutSceneEvent] || conditions[ConditionFlag.OccupiedSummoningBell] ||
        conditions[ConditionFlag.TradeOpen] || conditions[ConditionFlag.Crafting] || conditions[ConditionFlag.Gathering] || conditions[ConditionFlag.Fishing];

    // A currency is not in the bags, so its messages are kept until its own record comes. False: a message about something else.
    private bool ReadCurrency(ILogMessage message, uint id, CauseActor actor)
    {
        var now = Stopwatch.GetTimestamp();
        if (id == ItemNotice.SealExchange)
        {
            if (TryReadCauseItem(message, 0, null, out var bought) && message.TryGetIntParameter(1, out var count) && message.TryGetIntParameter(2, out var seals) && ItemNotice.Seals(player.GrandCompany.RowId) is { } own)
            { Explained(own, id); Explained(bought, id); currencyNotices.Exchanged(id, own, seals, bought, count, now); Interlocked.Exchange(ref dirty, 1); } else ignoredLogs++;
            return true;
        }
        if (CauseLogContracts.Cause(id) == FlowCause.ItemExchange)
        {
            var places = CauseLogContracts.Binding(id); var given = 1; var received = 1;
            if (!TryReadCauseItem(message, places.Item, null, out var from) || places.CounterItem is not { } other || !TryReadCauseItem(message, other, null, out var to) || !ItemNotice.IsWallet(from) && !ItemNotice.IsWallet(to)) return false;
            if (places.Quantity is { } many && !message.TryGetIntParameter(many, out given) || places.CounterQuantity is { } much && !message.TryGetIntParameter(much, out received)) { ignoredLogs++; return true; }
            Explained(from, id); Explained(to, id); currencyNotices.Exchanged(id, from, given, to, received, now); Interlocked.Exchange(ref dirty, 1); return true;
        }
        if (ItemNotice.Obtained(id) is not { } binding) return false;
        var only = ItemNotice.Only(id); var amount = 1; AssetKey? asset = null;
        if (binding.Points) asset = new AssetKey(AssetNamespace.Item, 29);
        else if (binding.Company) { if (message.TryGetIntParameter(binding.Item, out var company) && company > 0) asset = ItemNotice.Seals((uint)company); }
        else if (TryReadCauseItem(message, binding.Item, null, out var named)) asset = named;
        if (asset is not { } currency || !ItemNotice.IsWallet(currency)) return only;
        if (actor == CauseActor.Other || !only && actor != CauseActor.Local) return true;
        if (binding.Count >= 0 && !message.TryGetIntParameter(binding.Count, out amount)) { ignoredLogs++; return true; }
        trades.Told(currency, id != ItemNotice.WeeklyTicket, now); opened.Told(currency, id == ItemNotice.WeeklyTicket ? FlowCause.WeeklyLottery : FlowCause.CurrencyObtained, now); 
        // The points of a lottery come with the same message as all others, so the person counts.
        var person = ItemNotice.IsPoints(id) ? paidServices.With(now) : 0;
        currencyNotices.Obtained(id, currency, amount, now, person == 0 ? null : ServicePrices.Lottery(servicePrices.Of(person)), person); Interlocked.Exchange(ref dirty, 1); return true;
    }

    // The callback wrapper is gone by now. Persist only the numeric, identity-free evidence.
    private void KeepLog(CauseLog evidence)
    {
        if (evidence.Id.Session != projector.Session.Id || !CauseLogContracts.IsValid(evidence)) { ignoredLogs++; return; }
        if (MoneyBonusSet.TouchesGil(evidence)) paidServices.Told(evidence.MonotonicTicks);
        var original = new CaptureEnvelope(projector.Session.Character, evidence.Id, evidence.ObservedAt, evidence.MonotonicTicks,
            "cause-log/v1", JsonSerializer.Serialize(evidence), [], []);
        if (recorder.TryEnqueue(original) == AdmissionResult.Accepted) causes.AddLog(evidence);
        else { rejected++; causes.Invalidate(); }
        Interlocked.Exchange(ref dirty, 1);
    }

    private void Completed(IDutyStateEventArgs _) => Interlocked.Exchange(ref completed, Stopwatch.GetTimestamp());

    // Coffers are read a few times in a second, and in every frame while a message waits for them.
    private void FollowDuty(long now, bool leaving = false)
    {
        try
        {
            if (Interlocked.Exchange(ref completed, 0) is > 0 and var ticks) loot.Finished(ticks);
            if (!leaving) loot.Here(Place(), services!.Duty.IsDutyStarted, now);
            if (!leaving && (loot.Waiting || lastCoffers == 0 || Stopwatch.GetElapsedTime(lastCoffers, now).TotalMilliseconds >= 250))
            { lastCoffers = now; loot.Coffers(CofferReader.Read(services!.Objects), now); }
        }
        catch (Exception exception)
        {
            if (!cofferErrorLogged) { cofferErrorLogged = true; log.Error(exception, "DuckbillLedger: coffers unavailable; other recording continues"); }
        }
        FollowEnemies(now, leaving);
        foreach (var message in loot.Release(now, leaving, enemies.Near).Concat(quests.Release(now, leaving)))
            KeepLog(message with { Id = message.Id with { Sequence = message.Id.Session == projector.Session.Id ? ++logSequence : message.Id.Sequence } });
    }

    // Only outside duties, where nothing else says why an item came. On a mount nothing is fought.
    private void FollowEnemies(long now, bool leaving)
    {
        if (leaving) return;
        try
        {
            if (loot.Inside || client.IsPvP) { enemies.Reset(); return; }
            if (!loot.Waiting && (conditions[ConditionFlag.Mounted] || lastEnemies != 0 && Stopwatch.GetElapsedTime(lastEnemies, now).TotalMilliseconds < 250)) return;
            lastEnemies = now; enemies.Seen(EnemyReader.Read(services!.Objects, services.Party), now);
        }
        catch (Exception exception)
        {
            enemies.Reset();
            if (!enemyErrorLogged) { enemyErrorLogged = true; log.Error(exception, "DuckbillLedger: enemies unavailable; other recording continues"); }
        }
    }

    // Town, item, count, listed price, received gil. The message for one item has no count, but keeps the place of it.
    private void ReadSale(ILogMessage message, uint id)
    {
        var quantity = 1;
        if (!TryReadCauseItem(message, 1, null, out var asset) || id == MarketSales.Several && !message.TryGetIntParameter(2, out quantity) ||
            !message.TryGetIntParameter(0, out var town) || town < 0 || !message.TryGetIntParameter(3, out var listed) || !message.TryGetIntParameter(4, out var received)) { ignoredLogs++; return; }
        var sale = new MarketSale(id, (uint)town, asset, quantity, listed, received);
        if (!sale.IsValid()) { ignoredLogs++; return; }
        var character = projector.Session.Character;
        if (recorder.TryEnqueue(MarketSales.Build(sale, character, new(projector.Session.Id, MarketSales.Source, ++saleSequence), DateTimeOffset.UtcNow, Stopwatch.GetTimestamp())) != AdmissionResult.Accepted) { rejected++; return; }
        if (recorder.Status.Path is { } ledger) holdings.Told(ledger, received);
    }

    private static bool TryReadCauseItem(ILogMessage message, int index, uint? collectability, out AssetKey asset, bool eventItem = false)
    {
        asset = default;
        if (!message.TryGetIntParameter(index, out var raw) || raw <= 0) return false;
        var (baseId, kind) = ItemUtil.GetBaseId((uint)raw);
        if (eventItem)
        {
            if (baseId == 0 || kind != ItemKind.EventItem || collectability is not null) return false;
            asset = new(AssetNamespace.EventItem, baseId); return true;
        }
        if (baseId == 0 || kind is not (ItemKind.Normal or ItemKind.Hq or ItemKind.Collectible)) return false;
        asset = new(AssetNamespace.Item, baseId, kind == ItemKind.Hq, collectability is not null || kind == ItemKind.Collectible, collectability);
        return true;
    }

    // This message says itself that it is a key item, so its number can also be the plain row.
    private static bool TryReadKeyItem(ILogMessage message, int index, out AssetKey asset)
    {
        asset = default;
        if (!message.TryGetIntParameter(index, out var raw) || raw <= 0) return false;
        var id = (uint)raw; if (id < 2_000_000) id += 2_000_000;
        asset = new(AssetNamespace.EventItem, id); return asset.IsValid;
    }

    private CauseActor Actor(ILogMessageEntity? entity)
    {
        if (entity is null || !entity.IsPlayer) return CauseActor.Unknown;
        var name = entity.Name.ExtractText();
        var home = player.HomeWorld.RowId;
        if (name.Length == 0 || home == 0 || entity.HomeWorldId == 0) return CauseActor.Unknown;
        return entity.HomeWorldId == home && name == player.CharacterName ? CauseActor.Local : CauseActor.Other;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true; Volatile.Write(ref requested, 0);
            framework.Update -= Tick;
            // The ledger file below is closed in any case.
            try { StopView(); } catch (Exception exception) { log.Error(exception, "DuckbillLedger: character capture did not end cleanly"); }
        }
        // The owned drain holds only immutable records and SQLite resources, no game services.
        _ = recorder.DisposeAsync();
        _ = causes.DisposeAsync();
        receive.Dispose(); warm.Dispose();
    }
}
