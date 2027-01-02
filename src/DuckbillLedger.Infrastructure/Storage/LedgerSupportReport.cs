using System.Globalization;
using System.Text;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Catalog;
using DuckbillLedger.Core.Capture;

namespace DuckbillLedger.Infrastructure.Storage;

public readonly record struct CaptureSupportStatus(bool Requested, bool Active, bool NeedsBags, bool NeedsGil,
    bool NeedsCrystals, bool NeedsEquipped, bool NeedsKeyItems, int ArmouryObserved, int CurrenciesObserved,
    int CurrencyContracts, long Reads, long Rejected, bool Error, int RetainerHooks, long RetainerDropped, ReadbackDiagnostics? Readback = null, ExplainedCounts Explained = default);

public sealed record LedgerSupportSnapshot(string PluginVersion, DateTimeOffset At, LedgerBrowserState View,
    CharacterRecordingStatus Recording, CaptureSupportStatus Capture, SavedAssetPage Assets,
    bool AssetsBelongToView, int CachedNames, int PendingNames);

/// <summary>Explicit user-copy summary of existing managed snapshots. Never opens a database,
/// reads a game object, serializes records, or outputs paths/character IDs/search text.</summary>
public static class LedgerSupportReport
{
    public static string Create(LedgerSupportSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var view = snapshot.View; var recording = snapshot.Recording; var capture = snapshot.Capture;
        var output = new StringBuilder(2048);
        void Line(FormattableString value) => output.AppendLine(value.ToString(CultureInfo.InvariantCulture));
        output.AppendLine("DuckbillLedgerSupport/v1");
        Line($"Plugin={VersionText(snapshot.PluginVersion)} Runtime={Environment.Version} At={snapshot.At.ToUniversalTime():O}");
        output.AppendLine("Times=local-report-and-commit-times; GameBuild=not-captured; not-a-server-receipt");
        Line($"View={(view.Path is null ? "none" : view.Purpose.ToString())} Prepared={view.Dashboard is not null} Busy={view.Busy} Error={view.Error is not null} DerivedError={view.ViewError is not null}");
        var current = recording.Phase == RecordingPhase.Ready && recording.Session.IsValid && view.Path is not null;
        Line($"Recording={recording.Phase} Requested={capture.Requested} Active={capture.Active} Error={recording.Error is not null || capture.Error}");
        Line($"MatchCharacter={(current ? view.Purpose == LedgerPurpose.Character && view.Character == recording.Session.Character ? "same" : "different" : "not-current")} MatchSelectedFile={(current && recording.Path is not null ? SamePath(view.Path!, recording.Path) ? "same" : "different" : "not-current")}");
        void Storage(string label, LedgerStorageStatus? status)
        {
            if (status is null) { output.Append(label).AppendLine("=unavailable"); return; }
            Line($"{label}={status.Availability} Accepting={status.Accepting} Accepted={status.Accepted} Completed={status.Completed} Pending={status.Pending} PendingBytes={status.PendingBytes} Rejected={status.Rejected} Gaps={status.GapCount} Commit={status.LastCommit} Clean={status.CleanShutdown} Error={status.Error is not null} SQLite={VersionText(status.SqliteVersion)} PendingGapSignals={status.PendingGapSignals}");
        }
        Storage("Storage", recording.Storage);
        Storage("LastClosed", recording.LastClosed?.Storage);
        if (view.Dashboard is { } dashboard)
            Line($"Snapshot=present Fence={dashboard.Fence} LastCommitAt={dashboard.LastSavedAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? "unknown"} Clean={dashboard.CleanShutdown} SQLite={VersionText(dashboard.SqliteVersion)}");
        else output.AppendLine("Snapshot=unavailable");
        Line($"Filter From={view.Filter.Range.FromUtc:O} ToExclusive={view.Filter.Range.ToUtc:O} DefaultPeriod={view.UsesDefaultPeriod} ItemSelected={view.Filter.ItemId is not null} LocationSelected={view.Filter.Domain is not null} Confidence={view.Filter.Confidence?.ToString() ?? "all"} GapsOnly={view.Filter.GapsOnly} ExactAssetSelected={view.Filter.ExactAsset is not null} AssetUnitSelected={view.Filter.AssetCurrency is not null} MoneyScope={view.Filter.MoneyScope?.ToString() ?? "none"} UnresolvedMoneyOnly={view.Filter.UnresolvedMoneyOnly}");
        Line($"History RawRows={(view.Rows.IsDefault ? 0 : view.Rows.Length)} RawOffset={view.RawHistoryOffset} RawMore={view.Page?.Next is not null} GroupedRows={(view.Activities.IsDefault ? 0 : view.Activities.Length)} GroupedOffset={view.ActivityHistoryOffset} GroupedMore={view.ActivitiesPage?.Next is not null} StatisticsFlow={view.Filter.StatisticsFlow is not null} QuantitiesOnly={view.Filter.QuantityRecordsOnly} ReturnTo={view.HistoryReturn?.Origin.ToString() ?? "none"}");
        if (view.CaptureScope is { } scope)
            Line($"Scope Supported={scope.Supported} LastKnown={scope.LastKnown} NeverObserved={scope.NeverObserved} Gaps={scope.Gaps} Unverified={scope.Unverified} Additional={scope.AdditionalRecorded}");
        else output.AppendLine("Scope=unavailable");
        if (snapshot.AssetsBelongToView)
        {
            var assets = snapshot.Assets;
            Line($"Assets Total={assets.Total} Matched={assets.Matched} Page={assets.Page} Displayed={(assets.Items.IsDefault ? 0 : assets.Items.Length)} Searching={assets.Search.Length > 0} Busy={assets.Busy} Error={assets.Error is not null}");
        }
        else output.AppendLine("Assets=not-prepared-for-this-view");
        Line($"NameCacheGlobal Cached={snapshot.CachedNames} Pending={snapshot.PendingNames}");
        Line($"Capture Reads={capture.Reads} Rejected={capture.Rejected} NeedsBags={capture.NeedsBags} NeedsGil={capture.NeedsGil} NeedsCrystals={capture.NeedsCrystals} NeedsEquipped={capture.NeedsEquipped} NeedsKeyItems={capture.NeedsKeyItems} ArmouryObserved={capture.ArmouryObserved} CurrenciesObserved={capture.CurrenciesObserved} CurrencyContracts={capture.CurrencyContracts}");
        if (capture.Readback is { } readback)
        {
            string Issue(ReadbackIssue issue) => Enum.IsDefined(issue) ? issue.ToString() : "Unsupported";
            var wallets = readback.Wallets.IsDefault ? "not-read" : string.Join(',', readback.Wallets.Take(10).GroupBy(w => w.Issue).OrderBy(g => g.Key)
                .Select(g => Issue(g.Key) + ":" + g.Count().ToString(CultureInfo.InvariantCulture)));
            Line($"Readback KeyItems={Issue(readback.KeyItems)} WalletReasons={wallets} Truncated={!readback.Wallets.IsDefault && readback.Wallets.Length > 10} Meaning=local-validation-not-receipt");
        }
        else output.AppendLine("Readback=not-read-for-current-context");
        var found = capture.Explained;
        Line($"Explained TeleportCasts={found.TeleportCasts} TeleportArrivals={found.TeleportArrivals} Teleports={found.Teleports} RepairTotals={found.RepairTotals} RepairNotices={found.RepairNotices} Repairs={found.Repairs} MarketChanges={found.MarketChanges} Listings={found.Listings}");
        Line($"Moves RetainerChanges={found.Moves.RetainerChanges} RetainerItems={found.Moves.RetainerItems} SaddlebagChanges={found.Moves.SaddlebagChanges} SaddlebagItems={found.Moves.SaddlebagItems}");
        Line($"Currencies Messages={found.Currencies.Messages} Explained={found.Currencies.Explained}");
        Line($"Quests Completed={found.Quests.Completed} Named={found.Quests.Named}");
        Line($"Trades Offers={found.Trades.Offers} Found={found.Trades.Found} Learned={found.Trades.Learned} Uses={found.Uses.Left}/{found.Uses.Found}");
        Line($"Opened Known={found.Opened.Known} Left={found.Opened.Left} Found={found.Opened.Found}");
        Line($"Kept Known={found.Kept.Known} Seen={found.Kept.Seen} Recorded={found.Kept.Recorded} Held={found.Kept.Held}");
        if (found.Restarts > 0) Line($"RecordingRestarts={found.Restarts}");
        Line($"Services People={found.Services.People} Payments={found.Services.Payments} Found={found.Services.Found}");
        Line($"KeptFrom Stored={found.KeptFrom.Stored} Counted={found.KeptFrom.Counted} Shown={found.KeptFrom.Shown} Differ={found.KeptFrom.Differ} Cosmic={found.KeptFrom.Cosmic} Crescent={found.KeptFrom.Crescent}");
        Line($"Field Coffers={found.Field.Coffers} Kills={found.Field.Kills} Items={found.Field.Items}");
        if (!string.IsNullOrEmpty(found.RepairSteps)) Line($"RepairSteps={(found.RepairSteps.Length <= 1600 ? found.RepairSteps : found.RepairSteps[^1600..])}");
        if (!string.IsNullOrEmpty(found.DutySteps)) Line($"DutySteps={(found.DutySteps.Length <= 1600 ? found.DutySteps : found.DutySteps[^1600..])}");
        Line($"Retainer DiagnosticOnly=True Hooks={capture.RetainerHooks} Dropped={capture.RetainerDropped} DurableLedger=False");
        return output.ToString();
    }

    private static string VersionText(string? value) => string.IsNullOrEmpty(value) ? "unknown" :
        new(value.Take(64).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray());

    private static bool SamePath(string a, string b)
    {
        try { return Path.IsPathFullyQualified(a) && Path.IsPathFullyQualified(b) && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException) { return false; }
    }
}
