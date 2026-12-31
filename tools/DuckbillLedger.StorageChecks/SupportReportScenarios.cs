using System.Globalization;
using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Catalog;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Core.Capture;

internal static class SupportReportScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        const string privateValue = "PRIVATE_RECORD_CONTENT_9E24";
        var character = new CharacterKey(GameRegion.Korea, 0xaabbccddeeff);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var path = Path.Combine(root, privateValue, "does-not-exist.db");
        var store = new LedgerStorageStatus(true, LedgerAvailability.Ready, 25, 20, 5, 123456, 2, 1, 20,
            DateTimeOffset.UtcNow, privateValue + path, false, "3.53.4") { PendingGapSignals = 1 };
        var recording = new CharacterRecordingStatus(RecordingPhase.Ready, session, path, store, new(session, path, store), privateValue);
        var browser = new LedgerBrowser();
        var view = browser.State with { Path = path, Character = character, Purpose = LedgerPurpose.Character,
            Error = privateValue, ViewError = privateValue,
            Filter = browser.State.Filter with { ItemId = 12042, Domain = new LedgerDomain("character", character.ContentId, 0).ToString() } };
        var capture = new CaptureSupportStatus(true, true, false, false, true, false, false, 12, 9, 10, 1000, 2, false, 0, 0);
        var assetPage = new SavedAssetPage([new(new(new(AssetNamespace.Item, 12042), privateValue, false, 987654321, false, []), privateValue)],
            334, 3, 0, privateValue, false, privateValue);
        var snapshot = new LedgerSupportSnapshot("0.0.22.0", DateTimeOffset.UtcNow, view, recording, capture, assetPage, true, 200, 2);
        var report = LedgerSupportReport.Create(snapshot);
        var readback = new ReadbackDiagnostics(ReadbackIssue.ItemNamespaceMismatch,
            [new(987654321, ReadbackIssue.GetterMismatch), new(12042, ReadbackIssue.MissingPhysicalRow)]);
        var diagnosis = LedgerSupportReport.Create(snapshot with { Capture = capture with { Readback = readback } });
        check(diagnosis.Contains("Readback KeyItems=ItemNamespaceMismatch", StringComparison.Ordinal) &&
            diagnosis.Contains("GetterMismatch:1", StringComparison.Ordinal) && diagnosis.Contains("MissingPhysicalRow:1", StringComparison.Ordinal) &&
            !diagnosis.Contains("987654321", StringComparison.Ordinal) && !diagnosis.Contains(privateValue, StringComparison.Ordinal),
            "Readback support output lost reason counts or exposed item identity/content.");
        var explained = LedgerSupportReport.Create(snapshot with { Capture = capture with { Explained = new(5, 4, 3, 6, 2, 1, 8, 7, "0T358/1/0/1/4 90P358 5F") } });
        check(explained.Contains("Explained TeleportCasts=5 TeleportArrivals=4 Teleports=3 RepairTotals=6 RepairNotices=2 Repairs=1 MarketChanges=8 Listings=7", StringComparison.Ordinal), "The report does not say how far teleports, repairs and listings got.");
        check(explained.Contains("RepairSteps=0T358/1/0/1/4 90P358 5F", StringComparison.Ordinal) && !report.Contains("RepairSteps", StringComparison.Ordinal) && LedgerSupportReport.Create(snapshot with { Capture = capture with { Explained = new(0, 0, 0, 0, 0, 0, 0, 0, new string('9', 9000)) } }).Length < 6000, "The steps of a repair are missing or unbounded.");
        check(LedgerSupportReport.Create(snapshot with { Capture = capture with { Explained = new ExplainedCounts() with { Moves = (4, 3, 2, 1) } } }).Contains("Moves RetainerChanges=4 RetainerItems=3 SaddlebagChanges=2 SaddlebagItems=1", StringComparison.Ordinal), "The report does not say how far moved items got.");
        check(LedgerSupportReport.Create(snapshot with { Capture = capture with { Explained = new ExplainedCounts() with { Currencies = (7, 5) } } }).Contains("Currencies Messages=7 Explained=5", StringComparison.Ordinal), "The report does not say how far currencies got.");
        check(LedgerSupportReport.Create(snapshot with { Capture = capture with { Explained = new ExplainedCounts() with { Trades = (9, 5, 3) } } }).Contains("Trades Offers=9 Found=5 Learned=3", StringComparison.Ordinal), "The report does not say how many exchanges were found.");
        check(LedgerSupportReport.Create(snapshot with { Capture = capture with { Explained = new ExplainedCounts() with { Opened = (800, 6, 4), Field = (2, 30, 7) } } }) is var openings && openings.Contains("Opened Known=800 Left=6 Found=4", StringComparison.Ordinal) && openings.Contains("Field Coffers=2 Kills=30 Items=7", StringComparison.Ordinal), "The report does not say how many items were opened or found outside duties.");
        check(LedgerSupportReport.Create(snapshot with { Capture = capture with { Explained = new ExplainedCounts() with { Quests = (6, 4) } } }).Contains("Quests Completed=6 Named=4", StringComparison.Ordinal), "The report does not say how far quests got.");
        var duty = LedgerSupportReport.Create(snapshot with { Capture = capture with { Explained = new(0, 0, 0, 0, 0, 0, 0, 0, null, "S@1.0 1254x2@61.5 1232@64.0") } });
        check(duty.Contains("DutySteps=S@1.0 1254x2@61.5 1232@64.0", StringComparison.Ordinal) && !report.Contains("DutySteps", StringComparison.Ordinal) && LedgerSupportReport.Create(snapshot with { Capture = capture with { Explained = new(0, 0, 0, 0, 0, 0, 0, 0, null, new string('9', 9000)) } }).Length < 6000, "The messages of a duty are missing or unbounded.");
        var boundedReadback = readback with { Wallets = Enumerable.Repeat(new CurrencyReadStatus(987654321, ReadbackIssue.GetterMismatch), 100).ToImmutableArray() };
        var boundedReport = LedgerSupportReport.Create(snapshot with { Capture = capture with { Readback = boundedReadback } });
        check(boundedReport.Length < 4096 && boundedReport.Contains("GetterMismatch:10", StringComparison.Ordinal) && boundedReport.Contains("Truncated=True", StringComparison.Ordinal),
            "Malformed readback DTO made support copy unbounded or implied complete counts.");
        check(report.StartsWith("DuckbillLedgerSupport/v1", StringComparison.Ordinal) && report.Length < 4096 && !File.Exists(path),
            "Support summary became unbounded or tried to create/open a database.");
        check(report.Contains("PendingGapSignals=1", StringComparison.Ordinal), "Pending control signals missing from diagnostic text.");
        check(report.Contains("MatchCharacter=same MatchSelectedFile=same", StringComparison.Ordinal) &&
            report.Contains("Pending=5 PendingBytes=123456", StringComparison.Ordinal) && report.Contains("CurrenciesObserved=9 CurrencyContracts=10", StringComparison.Ordinal),
            "Support report lost recording/view matching or actual managed queue counts.");
        check(report.Contains("Assets Total=334 Matched=3", StringComparison.Ordinal) && report.Contains("Searching=True", StringComparison.Ordinal) &&
            report.Contains("ItemSelected=True LocationSelected=True", StringComparison.Ordinal), "Support report lost filter/search flags.");
        check(!report.Contains(privateValue, StringComparison.Ordinal) && !report.Contains(path, StringComparison.Ordinal) &&
            !report.Contains(character.ContentId.ToString("x16"), StringComparison.OrdinalIgnoreCase) &&
            !report.Contains(character.ContentId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) &&
            !report.Contains("987654321", StringComparison.Ordinal) && !report.Contains("Item=12042", StringComparison.Ordinal),
            "Support copy exposed a path, owner ID, query text, item identity/value or raw error.");
        var staleAssets = LedgerSupportReport.Create(snapshot with { AssetsBelongToView = false });
        check(staleAssets.Contains("Assets=not-prepared-for-this-view", StringComparison.Ordinal) && !staleAssets.Contains("Assets Total=", StringComparison.Ordinal),
            "Old asset preparation was reported as the current query.");
        var stopped = LedgerSupportReport.Create(snapshot with { Recording = recording with { Phase = RecordingPhase.Stopped, Session = default, Path = null } });
        check(stopped.Contains("MatchCharacter=not-current MatchSelectedFile=not-current", StringComparison.Ordinal) && stopped.Contains("LastClosed=", StringComparison.Ordinal),
            "Stopped/last-closed status pretended to be a currently matched character.");
        var offline = LedgerSupportReport.Create(snapshot with { View = view with { Purpose = LedgerPurpose.Offline } });
        check(offline.Contains("View=Offline", StringComparison.Ordinal) && offline.Contains("MatchCharacter=different", StringComparison.Ordinal),
            "Synthetic purpose was reported as current live character data.");
        var other = LedgerSupportReport.Create(snapshot with { View = view with { Character = new(GameRegion.Korea, 987), Path = Path.Combine(root, "other.db") } });
        check(other.Contains("MatchCharacter=different MatchSelectedFile=different", StringComparison.Ordinal), "Foreign character/file mismatch was hidden.");
        var empty = LedgerSupportReport.Create(snapshot with { View = browser.State, Recording = recording with { Phase = RecordingPhase.Opening, Storage = null, LastClosed = null }, AssetsBelongToView = false });
        check(empty.Contains("View=none", StringComparison.Ordinal) && empty.Contains("Storage=unavailable", StringComparison.Ordinal) &&
            empty.Contains("Snapshot=unavailable", StringComparison.Ordinal) && empty.Contains("Scope=unavailable", StringComparison.Ordinal),
            "Unprepared state was converted into a complete/zero diagnostic snapshot.");
        var oldCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            check(LedgerSupportReport.Create(snapshot) == report, "Diagnostic field format depends on UI/machine culture.");
        }
        finally { CultureInfo.CurrentCulture = oldCulture; }
        var hostile = LedgerSupportReport.Create(snapshot with { PluginVersion = "0.0.22.0\nInjected=" + new string('x', 1000) });
        check(!hostile.Contains("\nInjected=", StringComparison.Ordinal) && hostile.Length < 4096, "Diagnostic version field injected fields or escaped length bounds.");
        await using var names = new AssetNameCache((_, _) => ValueTask.FromResult<string?>("name"));
        var assets = new SavedAssetBrowser(names);
        try
        {
            var input = assetPage.Items.Select(n => n.Holding).ToImmutableArray();
            assets.SetSource("view", input, true); await assets.PendingOperation;
            check(assets.HasSource("view", input, true) && !assets.HasSource("other-view", input, true) &&
                !assets.HasSource("view", input, false) && !assets.HasSource("view", [.. input], true),
                "Support source match ignored context/purpose or a newer immutable holdings snapshot.");
        }
        finally { await assets.StopAsync(); await browser.StopAsync(); }
        await File.WriteAllTextAsync(Path.Combine(root, "support-status.txt"), report);
        Console.WriteLine("Managed support status, source matching, unavailable states and content exclusion passed.");
    }
}
