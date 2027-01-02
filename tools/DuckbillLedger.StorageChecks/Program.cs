using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

if (args.Length == 3 && args[0] == "--lease-holder-child")
{
    var artifactsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts")) + Path.DirectorySeparatorChar;
    var leasePath = Path.GetFullPath(args[1]); var markerPath = Path.GetFullPath(args[2]);
    if (!leasePath.StartsWith(artifactsRoot, StringComparison.OrdinalIgnoreCase) || !markerPath.StartsWith(artifactsRoot, StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("Lease child accepts explicit offline artifact paths only.");
    Directory.CreateDirectory(Path.GetDirectoryName(leasePath)!);
    using var lease = LedgerWorkspace.AcquireLease(leasePath);
    await File.WriteAllTextAsync(markerPath, "ready");
    await Task.Delay(Timeout.Infinite);
    return;
}

if (args.Length == 3 && args[0] == "--filtered-review")
{
    await FilteredHistoryReview.RunAsync(args[1], args[2]);
    return;
}

if (args.Length == 3 && args[0] == "--activity-benchmark")
{
    var output = Path.Combine(Path.GetFullPath(args[1]), "linked-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
    Directory.CreateDirectory(output);
    await ActivityScenarios.BenchmarkAsync(output, (ok, message) => { if (!ok) throw new InvalidOperationException(message); }, int.Parse(args[2]));
    Console.WriteLine("Synthetic Offline linked benchmark: " + output);
    return;
}

if (args.Length == 2 && args[0] is "--activity-read" or "--activity-indexes" or "--activity-plan")
{
    using var db = SqliteRuntime.Open(Path.GetFullPath(args[1]), true);
    if (SqliteRuntime.Long(db, "SELECT purpose FROM Metadata WHERE id=1") != (int)LedgerPurpose.Offline)
        throw new InvalidDataException("Read benchmark accepts synthetic Offline databases only.");
    var key = new CharacterKey(GameRegion.Korea, ulong.Parse(SqliteRuntime.String(db, "SELECT character_id FROM Metadata WHERE id=1"), System.Globalization.NumberStyles.HexNumber));
    if (args[0] == "--activity-indexes")
    {
        using var writable = SqliteRuntime.Open(Path.GetFullPath(args[1]), false);
        var indexTimer = Stopwatch.StartNew();
        LedgerSchema.Initialize(writable, key, LedgerPurpose.Offline, existed: true);
        Console.WriteLine(JsonSerializer.Serialize(new { OptionalIndexMs = indexTimer.Elapsed.TotalMilliseconds, Scope = "Synthetic Offline database only; schema version unchanged" }));
        return;
    }
    var reader = new LedgerReader(args[1], key, LedgerPurpose.Offline);
    var filter = new HistoryFilter(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
    ActivityPage? page = null;
    if (args[0] != "--activity-plan")
    {
        var memory = GC.GetTotalMemory(true);
        var readTimer = Stopwatch.StartNew(); page = await reader.ActivitiesAsync(filter); var first = readTimer.Elapsed.TotalMilliseconds;
        readTimer.Restart(); var next = await reader.ActivitiesAsync(filter, cursor: page.Next, fence: page.Fence, dataset: page.Dataset, revision: page.Revision); var nextMs = readTimer.Elapsed.TotalMilliseconds;
        readTimer.Restart(); var detail = await reader.ActivityDetailAsync(page.Items[0].RootCommit, page.Fence, page.Dataset, page.Revision); var detailMs = readTimer.Elapsed.TotalMilliseconds;
        readTimer.Restart(); var changed = await reader.ChangedAssetsAsync(); var namesMs = readTimer.Elapsed.TotalMilliseconds;
        var one = LedgerKeys.Asset(changed[^1].Asset); readTimer.Restart(); var named = await reader.ActivitiesAsync(filter with { Named = new("name", one, 1) }); var namedMs = readTimer.Elapsed.TotalMilliseconds;
        readTimer.Restart(); await reader.ActivitiesAsync(filter with { Largest = true }); var largestMs = readTimer.Elapsed.TotalMilliseconds;
        readTimer.Restart(); await reader.ActivitiesAsync((await reader.MoneyFlowAsync(filter.Range)).History(true) with { Largest = true }); var largestIncomeMs = readTimer.Elapsed.TotalMilliseconds;
        readTimer.Restart(); var amounts = await reader.AssetChangesAsync(filter.Range); var amountsMs = readTimer.Elapsed.TotalMilliseconds;
        var wallet = (await reader.MoneyFlowAsync(filter.Range)).History(true); readTimer.Restart(); var income = await reader.ActivitiesAsync(wallet); var incomeMs = readTimer.Elapsed.TotalMilliseconds;
        // What the server info bar asks for after a new record: one day, and everything as the worst case.
        var last = page.Items[0].ObservedAt; readTimer.Restart(); for (var i = 0; i < 20; i++) await reader.MoneyFlowAsync(new(last.AddDays(-1), last.AddTicks(1))); var dayMs = readTimer.Elapsed.TotalMilliseconds / 20;
        readTimer.Restart(); await reader.MoneyFlowAsync(filter.Range); var allMs = readTimer.Elapsed.TotalMilliseconds;
        Console.WriteLine(JsonSerializer.Serialize(new { OneDayTotalsMs = dayMs, AllTotalsMs = allMs, First200Ms = first, LargestMs = largestMs, LargestIncomeWithTotalsMs = largestIncomeMs, Next200Ms = nextMs, DetailMs = detailMs, AssetChangesMs = amountsMs, AssetChangeRecords = amounts.Rows.Sum(r => r.Records), ChangedAssetsMs = namesMs, Assets = changed.Length, NamedMs = namedMs, NamedRows = named.Items.Length, IncomeMs = incomeMs, IncomeRows = income.Items.Length, Rows = page.Items.Length, Evidence = detail.Records.Length,
            page.Fence, page.Dataset, page.Revision, Observations = SqliteRuntime.Long(db, "SELECT count(*) FROM Observations"),
            ManagedMemoryDeltaBytes = GC.GetTotalMemory(true) - memory, WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64,
            PeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64, DatabaseBytes = new FileInfo(args[1]).Length,
            Runtime = Environment.Version.ToString(), OS = Environment.OSVersion.ToString(), Processors = Environment.ProcessorCount,
            Sqlite = SqliteRuntime.Version, Scope = "Synthetic Offline linked history; not game performance" }));
    }
    var query = LedgerReader.ActivityQuery(db);
    foreach (var sql in new[] { $"{query.Cte} SELECT o.commit_id FROM Observations o WHERE o.observed>=$from AND o.observed<$to AND o.commit_id<=$fence AND ({query.Root}) ORDER BY o.observed DESC,o.commit_id DESC LIMIT 201",
        LedgerReader.ActivityMembersSql(db) })
    {
        using var cmd = SqliteRuntime.Command(db, "EXPLAIN QUERY PLAN " + sql, ("$from", DateTimeOffset.UnixEpoch.UtcTicks), ("$to", DateTimeOffset.UtcNow.AddYears(1).UtcTicks),
            ("$fence", page?.Fence ?? LedgerWriter.MaximumCommit(db)), ("$roots", JsonSerializer.Serialize(page?.Items.Select(r => r.RootCommit) ?? [2L])));
        using var rows = cmd.ExecuteReader(); while (rows.Read()) Console.WriteLine(rows.GetString(3));
    }
    return;
}

if (args.Length > 0 && args[0] == "--fixture")
{
    Console.WriteLine(await OfflineFixture.CreateAsync(Path.GetFullPath(args[1])));
    return;
}
if (args.Length > 0 && args[0] == "--crash-child")
{
    await StorageScenarios.CrashChildAsync(args[1], args[2], args[3]);
    return;
}
var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/storage-checks", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]));
Directory.CreateDirectory(root);
var passed = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    passed++;
}
var timer = Stopwatch.StartNew();
if (args.Length == 2 && args[0] is "--calendar-benchmark" or "--calendar-rare")
{
    await CalendarReadScenarios.BenchmarkAsync(root, args[1], args[0] == "--calendar-rare");
    return;
}
if (args.Length == 1 && args[0] == "--calendar-reads")
{
    await CalendarReadScenarios.RunAsync(root, Check);
    Console.WriteLine($"Calendar read checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--mixed-units")
{
    await MixedUnitScenarios.RunAsync(root, Check);
    Console.WriteLine($"Mixed unit checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--related-history")
{
    await RelatedHistoryScenarios.RunAsync(root, Check);
    Console.WriteLine($"Related history checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--money-history")
{
    await MoneyHistoryScenarios.RunAsync(root, Check);
    Console.WriteLine($"Money history checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--exact-asset")
{
    await ExactAssetScenarios.RunAsync(root, Check);
    Console.WriteLine($"Exact asset checks: {passed}; artifacts: {root}"); return;
}
if(args.Length==1&&args[0]=="--statistics-admission")
{
    await StatisticsAdmissionScenarios.RunAsync(root,Check);
    Console.WriteLine($"Statistics admission checks: {passed}; artifacts: {root}");return;
}
if (args.Length == 1 && args[0] == "--cause-log-window")
{
    await CauseLogWindowScenarios.RunAsync(root, Check);
    Console.WriteLine($"Saved cause-log window checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--original-lookup")
{
    await OriginalLookupScenarios.RunAsync(root, Check);
    Console.WriteLine($"Original lookup checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--money-bonus-set")
{
    await MoneyBonusSetScenarios.RunAsync(root, Check);
    Console.WriteLine($"Money bonus-set checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--money-group")
{
    await MoneyGroupScenarios.RunAsync(root, Check);
    Console.WriteLine($"Money group checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--history-conditions")
{
    await HistoryConditionScenarios.RunAsync(root, Check);
    Console.WriteLine($"History condition checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--analysis")
{
    await AnalysisScenarios.RunAsync(root, Check);
    Console.WriteLine($"Analysis checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--money-index")
{
    await MoneyIndexScenarios.RunAsync(root, Check);
    Console.WriteLine($"Money index checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--retainer-file")
{
    await RetainerFileScenarios.RunAsync(root, Check);
    await BozjaFileScenarios.RunAsync(root, Check);
    Console.WriteLine($"Retainer file checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--retainer-moves")
{
    await RetainerMoveScenarios.RunAsync(root, Check);
    Console.WriteLine($"Retainer move checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--explained-costs")
{
    await ExplainedCostScenarios.RunAsync(root, Check);
    await PaidServiceScenarios.RunAsync(Check);
    Console.WriteLine($"Explained cost checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--duty-rows")
{
    await DutyRowScenarios.RunAsync(root, Check);
    Console.WriteLine($"Duty row checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--market")
{
    await MarketScenarios.RunAsync(root, Check);
    Console.WriteLine($"Market checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--area-and-move")
{
    await AreaAndMoveScenarios.RunAsync(root, Check);
    Console.WriteLine($"Area and move checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--duty-income")
{
    await DutyIncomeScenarios.RunAsync(root, Check);
    Console.WriteLine($"Duty income checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--follow-recording")
{
    await FollowRecordingScenarios.RunAsync(root, Check);
    Console.WriteLine($"Follow recording checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--activity-observations")
{
    await ActivityObservationScenarios.RunAsync(root, Check);
    Console.WriteLine($"Activity observation checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 2 && args[0] == "--money-bonus-benchmark")
{
    await MoneyBonusSetScenarios.BenchmarkAsync(root, int.Parse(args[1]), Check);
    Console.WriteLine("Artifacts: " + root); return;
}
if (args.Length == 1 && args[0] == "--money-selective")
{
    await MoneySelectiveReadScenarios.RunAsync(root, Check);
    Console.WriteLine($"Selective money original checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 2 && args[0] == "--money-selective-benchmark")
{
    await MoneySelectiveReadScenarios.BenchmarkAsync(root, int.Parse(args[1])); return;
}
if (args.Length == 3 && args[0] == "--money-selective-read")
{
    await MoneySelectiveReadScenarios.ReadBenchmarkAsync(args[1], args[2]); return;
}
if (args.Length == 1 && args[0] == "--money-periods")
{
    await MoneyPeriodScenarios.RunAsync(root, Check);
    Console.WriteLine($"Money period checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--duty-reward")
{
    await DutyRewardScenarios.RunAsync(root, Check);
    Console.WriteLine($"Duty reward checks: {passed}; artifacts: {root}");
    return;
}

if (args.Length == 1 && args[0] == "--money-glance")
{
    await MoneyGlanceScenarios.RunAsync(root, Check);
    Console.WriteLine($"Money glance checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--money-live")
{
    await MoneyLiveScenarios.RunAsync(root, Check);
    Console.WriteLine($"Live money dashboard checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--unresolved-trend")
{
    await UnresolvedTrendScenarios.RunAsync(root, Check);
    Console.WriteLine($"Unresolved trend checks {passed}. Artifacts: {root}");
    return;
}

if (args.Length == 1 && args[0] == "--calendar-navigation")
{
    await CalendarNavigationScenarios.RunAsync(root, Check);
    Console.WriteLine($"Calendar navigation checks {passed}. Artifacts: {root}");
    return;
}

if (args.Length == 1 && args[0] == "--source-review")
{
    await SourceReviewScenarios.RunAsync(root, Check);
    Console.WriteLine($"Source review checks {passed}. Artifacts: {root}");
    return;
}

if (args.Length == 1 && args[0] == "--unresolved-review")
{
    await UnresolvedReviewScenarios.RunAsync(root, Check);
    Console.WriteLine($"Unresolved review checks {passed}. Artifacts: {root}");
    return;
}

if (args.Length == 1 && args[0] == "--unresolved-money")
{
    await UnresolvedMoneyScenarios.RunAsync(root, Check);
    Console.WriteLine($"Unresolved money checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 2 && args[0] == "--money-trend-benchmark")
{
    await MoneyTrendScenarios.BenchmarkAsync(root, int.Parse(args[1]), Check);
    Console.WriteLine($"Money trend benchmark checks: {passed}; artifacts: {root}");
    return;
}
if(args.Length == 1 && args[0] == "--period-comparison")
{
    await MoneyComparisonScenarios.RunAsync(root,Check);
    Console.WriteLine($"Period comparison checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--source-trend")
{
    await MoneySourceTrendScenarios.RunAsync(root,Check);
    Console.WriteLine($"Source trend checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--money-trend")
{
    await MoneyTrendScenarios.RunAsync(root, Check);
    Console.WriteLine($"Money trend checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--money-trend-admission")
{
    await MoneyTrendAdmissionScenarios.RunAsync(root, Check);
    Console.WriteLine($"Money trend admission checks: {passed}; artifacts: {root}");
    return;
}
if(args.Length==1 && args[0]=="--money-unit-proof")
{
    await MoneyQuantityUnitScenarios.ReproduceAsync(root);
    Console.WriteLine("Artifacts: "+root); return;
}
if(args.Length==1 && args[0]=="--money-quantity-units")
{
    await MoneyQuantityUnitScenarios.RunAsync(root,Check);
    Console.WriteLine($"Money quantity unit checks: {passed}; artifacts: {root}");return;
}
if(args.Length==2 && args[0]=="--money-unit-benchmark")
{
    await MoneyQuantityUnitScenarios.BenchmarkAsync(root,int.Parse(args[1]),Check);
    Console.WriteLine("Artifacts: "+root); return;
}
if (args.Length == 1 && args[0] == "--money-flow")
{
    await MoneyFlowScenarios.RunAsync(root, Check);
    Console.WriteLine($"Money flow checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--equipment-projection")
{
    await EquipmentProjectionScenarios.RunAsync(root, Check);
    Console.WriteLine($"Equipment projection checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--armoury-causes")
{
    await ArmouryCauseScenarios.RunAsync(root, Check);
    Console.WriteLine($"Armoury cause checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--cause-claims")
{
    await CauseClaimScenarios.RunAsync(root, Check);
    Console.WriteLine($"Cause claim checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--transformation-batches")
{
    await TransformationBatchScenarios.RunAsync(root, Check);
    Console.WriteLine($"Transformation batch checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--transformation-results")
{
    await TransformationResultScenarios.RunAsync(root, Check);
    Console.WriteLine($"Transformation result checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--craft-channels")
{
    await CraftChannelScenarios.RunAsync(root, Check);
    Console.WriteLine($"Craft channel checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--action-causes")
{
    await ActionCauseScenarios.RunAsync(root, Check);
    Console.WriteLine($"Action cause checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--craft-recipes")
{
    await CraftRecipeScenarios.RunAsync(root, Check);
    Console.WriteLine($"Craft recipe checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--dresser")
{
    await DresserScenarios.RunAsync(root, Check);
    Console.WriteLine($"Dresser checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--cabinet")
{
    await CabinetScenarios.RunAsync(root, Check);
    Console.WriteLine($"Armoire checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 1 && args[0] == "--expanded-causes")
{
    await ExpandedCauseScenarios.RunAsync(root, Check);
    await PairedCauseScenarios.RunAsync(root, Check);
    Console.WriteLine($"Expanded cause checks: {passed}; artifacts: {root}");
    return;
}
if (args.Length == 2 && args[0] == "--balance-measure")
{
    await HistoricalIntegrityScenarios.MeasureAsync(root, args[1]); return;
}
if (args.Length == 1 && args[0] == "--wallet-records")
{
    await WalletRecordScenarios.RunAsync(root, Check);
    Console.WriteLine($"Wallet record checks {passed}. Artifacts: {root}");
    return;
}

if (args.Length == 1 && args[0] == "--wallet-boundaries")
{
    await WalletReadScenarios.RunAsync(root,Check);
    Console.WriteLine($"Wallet boundary checks {passed}. Artifacts: {root}");
    return;
}

if (args.Length == 2 && args[0] is "--wallet-read-measure" or "--unresolved-review-measure" or "--source-review-measure")
{
    await WalletReadScenarios.BenchmarkAsync(root,args[1],args[0]);
    Console.WriteLine("Synthetic wallet read measurement: " + root);
    return;
}

if (args.Length == 2 && args[0] == "--money-continuity-measure")
{
    await MoneyContinuityMeasurement.RunAsync(root, int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture), Check);
    Console.WriteLine($"Money continuity measurement {passed} checks {root}");
    return;
}

if (args.Length == 1 && args[0] == "--money-continuity")
{
    await MoneyContinuityScenarios.RunAsync(root, Check);
    Console.WriteLine($"Continuity checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--money-csv")
{
    await MoneyExportScenarios.RunAsync(root, Check);
    Console.WriteLine($"Money report export checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--live-interval")
{
    await LiveIntervalScenarios.RunAsync(root, Check);
    Console.WriteLine($"Live interval checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--saved-causes")
{
    await MoneyBonusSetScenarios.SavedCausesAsync(root, Check);
    Console.WriteLine($"Saved original connections: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--original-evidence")
{
    await OriginalEvidenceScenarios.RunAsync(root, Check);
    Console.WriteLine($"Original evidence checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--wallet-balances")
{
    await WalletBalanceScenarios.RunAsync(root, Check);
    Console.WriteLine($"Wallet balance checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--balance-integrity")
{
    await HistoricalIntegrityScenarios.RunAsync(root, Check);
    Console.WriteLine($"Balance integrity checks: {passed}; artifacts: {root}"); return;
}
if (args.Length == 1 && args[0] == "--historical-balances")
{
    await HistoricalBalanceScenarios.RunAsync(root, Check);
    Console.WriteLine($"Historical balance checks: {passed}; artifacts: {root}");
    return;
}
// Scenarios share nothing but the folder they write under, each in its own part. Four processes run them
// together and the parent adds the counts. The speed measurement below runs alone, after all of them.
(string Name, Func<Task> Run)[] scenarios =
[
    ("StorageScenarios", () => StorageScenarios.RunAsync(root, Check)),
    ("CaptureScenarios", () => CaptureScenarios.RunAsync(root, Check)),
    ("CharacterDomainScenarios", () => CharacterDomainScenarios.RunAsync(root, Check)),
    ("EquipmentScenarios", () => EquipmentScenarios.RunAsync(root, Check)),
    ("EquipmentDomainScenarios", () => EquipmentDomainScenarios.RunAsync(root, Check)),
    ("EquipmentProjectionScenarios", () => EquipmentProjectionScenarios.RunAsync(root, Check)),
    ("ArmouryScenarios", () => ArmouryScenarios.RunAsync(root, Check)),
    ("CurrencyScenarios", () => CurrencyScenarios.RunAsync(root, Check)),
    ("ReadbackDiagnosticScenarios", () => ReadbackDiagnosticScenarios.RunAsync(root, Check)),
    ("TomestoneScenarios", () => TomestoneScenarios.RunAsync(root, Check)),
    ("KeyItemScenarios", () => KeyItemScenarios.RunAsync(root, Check)),
    ("CaptureScopeScenarios", () => CaptureScopeScenarios.RunAsync(root, Check)),
    ("RecorderFailureScenarios", () => RecorderFailureScenarios.RunAsync(root, Check)),
    ("RecorderReloadScenarios", () => RecorderReloadScenarios.RunAsync(root, Check)),
    ("BackupWorkflowScenarios", () => BackupWorkflowScenarios.RunAsync(root, Check)),
    ("RestoreCancellationScenarios", () => RestoreCancellationScenarios.RunAsync(root, Check)),
    ("RestoreSourceSwitchScenarios", () => RestoreSourceSwitchScenarios.RunAsync(root, Check)),
    ("AnnotationScenarios", () => AnnotationScenarios.RunAsync(root, Check)),
    ("AnnotationQueryScenarios", () => AnnotationQueryScenarios.RunAsync(root, Check)),
    ("StatisticsScenarios", () => StatisticsScenarios.RunAsync(root, Check)),
    ("CalendarReadScenarios", () => CalendarReadScenarios.RunAsync(root, Check)),
    ("MoneyFlowScenarios", () => MoneyFlowScenarios.RunAsync(root, Check)),
    ("MoneyQuantityUnitScenarios", () => MoneyQuantityUnitScenarios.RunAsync(root, Check)),
    ("MoneySelectiveReadScenarios", () => MoneySelectiveReadScenarios.RunAsync(root, Check)),
    ("MoneyTrendScenarios", () => MoneyTrendScenarios.RunAsync(root, Check)),
    ("MoneySourceTrendScenarios", () => MoneySourceTrendScenarios.RunAsync(root, Check)),
    ("MoneyComparisonScenarios", () => MoneyComparisonScenarios.RunAsync(root, Check)),
    ("MoneyHistoryScenarios", () => MoneyHistoryScenarios.RunAsync(root, Check)),
    ("RelatedHistoryScenarios", () => RelatedHistoryScenarios.RunAsync(root, Check)),
    ("MixedUnitScenarios", () => MixedUnitScenarios.RunAsync(root, Check)),
    ("MoneyTrendAdmissionScenarios", () => MoneyTrendAdmissionScenarios.RunAsync(root, Check)),
    ("StatisticsAdmissionScenarios", () => StatisticsAdmissionScenarios.RunAsync(root, Check)),
    ("CauseLogWindowScenarios", () => CauseLogWindowScenarios.RunAsync(root, Check)),
    ("OriginalLookupScenarios", () => OriginalLookupScenarios.RunAsync(root, Check)),
    ("MoneyBonusSetScenarios", () => MoneyBonusSetScenarios.RunAsync(root, Check)),
    ("DutyIncomeScenarios", () => DutyIncomeScenarios.RunAsync(root, Check)),
    ("DutyRewardScenarios", () => DutyRewardScenarios.RunAsync(root, Check)),
    ("MoneyGroupScenarios", () => MoneyGroupScenarios.RunAsync(root, Check)),
    ("HistoryConditionScenarios", () => HistoryConditionScenarios.RunAsync(root, Check)),
    ("MoneyIndexScenarios", () => MoneyIndexScenarios.RunAsync(root, Check)),
    ("AreaAndMoveScenarios", () => AreaAndMoveScenarios.RunAsync(root, Check)),
    ("RetainerFileScenarios", () => RetainerFileScenarios.RunAsync(root, Check)),
    ("BozjaFileScenarios", () => BozjaFileScenarios.RunAsync(root, Check)),
    ("RetainerMoveScenarios", () => RetainerMoveScenarios.RunAsync(root, Check)),
    ("MarketScenarios", () => MarketScenarios.RunAsync(root, Check)),
    ("ExplainedCostScenarios", () => ExplainedCostScenarios.RunAsync(root, Check)),
    ("PaidServiceScenarios", () => PaidServiceScenarios.RunAsync(Check)),
    ("DutyRowScenarios", () => DutyRowScenarios.RunAsync(root, Check)),
    ("AnalysisScenarios", () => AnalysisScenarios.RunAsync(root, Check)),
    ("ActivityObservationScenarios", () => ActivityObservationScenarios.RunAsync(root, Check)),
    ("UnresolvedMoneyScenarios", () => UnresolvedMoneyScenarios.RunAsync(root, Check)),
    ("UnresolvedReviewScenarios", () => UnresolvedReviewScenarios.RunAsync(root, Check)),
    ("CalendarNavigationScenarios", () => CalendarNavigationScenarios.RunAsync(root, Check)),
    ("SourceReviewScenarios", () => SourceReviewScenarios.RunAsync(root, Check)),
    ("UnresolvedTrendScenarios", () => UnresolvedTrendScenarios.RunAsync(root, Check)),
    ("MoneyLiveScenarios", () => MoneyLiveScenarios.RunAsync(root, Check)),
    ("MoneyGlanceScenarios", () => MoneyGlanceScenarios.RunAsync(root, Check)),
    ("LiveIntervalScenarios", () => LiveIntervalScenarios.RunAsync(root, Check)),
    ("FollowRecordingScenarios", () => FollowRecordingScenarios.RunAsync(root, Check)),
    ("MoneyPeriodScenarios", () => MoneyPeriodScenarios.RunAsync(root, Check)),
    ("FlowTrendScenarios", () => FlowTrendScenarios.RunAsync(root, Check)),
    ("StatisticsExportScenarios", () => StatisticsExportScenarios.RunAsync(root, Check)),
    ("QuantityStatisticsScenarios", () => QuantityStatisticsScenarios.RunAsync(root, Check)),
    ("HistoricalBalanceScenarios", () => HistoricalBalanceScenarios.RunAsync(root, Check)),
    ("HistoricalIntegrityScenarios", () => HistoricalIntegrityScenarios.RunAsync(root, Check)),
    ("WalletBalanceScenarios", () => WalletBalanceScenarios.RunAsync(root, Check)),
    ("OriginalEvidenceScenarios", () => OriginalEvidenceScenarios.RunAsync(root, Check)),
    ("MoneyBonusSetScenarios.SavedCausesAsync", () => MoneyBonusSetScenarios.SavedCausesAsync(root, Check)),
    ("MoneyExportScenarios", () => MoneyExportScenarios.RunAsync(root, Check)),
    ("MoneyContinuityScenarios", () => MoneyContinuityScenarios.RunAsync(root, Check)),
    ("WalletReadScenarios", () => WalletReadScenarios.RunAsync(root, Check)),
    ("WalletRecordScenarios", () => WalletRecordScenarios.RunAsync(root, Check)),
    ("UserLinkScenarios", () => UserLinkScenarios.RunAsync(root, Check)),
    ("AnnotationComparisonScenarios", () => AnnotationComparisonScenarios.RunAsync(root, Check)),
    ("ActivityExportScenarios", () => ActivityExportScenarios.RunAsync(root, Check)),
    ("NameScenarios", () => NameScenarios.RunAsync(Check)),
    ("AssetBrowsingScenarios", () => AssetBrowsingScenarios.RunAsync(root, Check)),
    ("ExactAssetScenarios", () => ExactAssetScenarios.RunAsync(root, Check)),
    ("SupportReportScenarios", () => SupportReportScenarios.RunAsync(root, Check)),
    ("StoredLedgerCatalogScenarios", () => StoredLedgerCatalogScenarios.RunAsync(root, Check)),
    ("CauseScenarios", () => CauseScenarios.RunAsync(root, Check)),
    ("ExpandedCauseScenarios", () => ExpandedCauseScenarios.RunAsync(root, Check)),
    ("PairedCauseScenarios", () => PairedCauseScenarios.RunAsync(root, Check)),
    ("CraftRecipeScenarios", () => CraftRecipeScenarios.RunAsync(root, Check)),
    ("CraftChannelScenarios", () => CraftChannelScenarios.RunAsync(root, Check)),
    ("ActionCauseScenarios", () => ActionCauseScenarios.RunAsync(root, Check)),
    ("TransformationResultScenarios", () => TransformationResultScenarios.RunAsync(root, Check)),
    ("TransformationBatchScenarios", () => TransformationBatchScenarios.RunAsync(root, Check)),
    ("CauseClaimScenarios", () => CauseClaimScenarios.RunAsync(root, Check)),
    ("ArmouryCauseScenarios", () => ArmouryCauseScenarios.RunAsync(root, Check)),
    ("CabinetScenarios", () => CabinetScenarios.RunAsync(root, Check)),
    ("DresserScenarios", () => DresserScenarios.RunAsync(root, Check)),
    ("ActivityScenarios", () => ActivityScenarios.RunAsync(root, Check)),
    ("LiveViewScenarios", () => LiveViewScenarios.RunAsync(root, Check)),
    ("RetainerReceiveScenarios", () => RetainerReceiveScenarios.RunAsync(Check)),
];
// One scenario alone, while it is being written. The whole program still runs all of them.
if (args.Length == 2 && args[0] == "--scenario") { await scenarios.Single(row => row.Item1 == args[1]).Item2(); Console.WriteLine($"{args[1]}: {passed} checks in {timer.Elapsed.TotalSeconds:0.0}s"); return; }
if (args.Length == 4 && args[0] == "--group")
{
    root = args[3]; var group = int.Parse(args[1]); var groups = int.Parse(args[2]); var times = new List<string>();
    for (var i = 0; i < scenarios.Length; i++)
    {
        if (ScenarioGroups.Of(scenarios[i].Name, i, groups) != group) continue;
        var started = timer.Elapsed.TotalSeconds; await scenarios[i].Run(); times.Add($"{scenarios[i].Name}={timer.Elapsed.TotalSeconds - started:0.0}");
    }
    await File.WriteAllTextAsync(Path.Combine(root, $"group-{group}.json"), JsonSerializer.Serialize(new { Passed = passed, Scenarios = times.Count, Times = times }));
    return;
}
var grouped = await ScenarioGroups.RunAsync(root, scenarios.Length); passed += grouped.Passed;
var performance = await StorageScenarios.BenchmarkAsync(root, args.Length > 0 && args[0] == "--benchmark" ? int.Parse(args[1]) : 100_000, Check);
var report = new { Passed = passed, Scenarios = scenarios.Length, Groups = ScenarioGroups.Count, ElapsedSeconds = timer.Elapsed.TotalSeconds, Runtime = Environment.Version.ToString(), Sqlite = SqliteRuntime.Version,
    Native = SqliteRuntime.NativePath, Machine = Environment.MachineName, OS = Environment.OSVersion.ToString(), Processors = Environment.ProcessorCount, Performance = performance };
await File.WriteAllTextAsync(Path.Combine(root, "results.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine("Artifacts: " + root);
