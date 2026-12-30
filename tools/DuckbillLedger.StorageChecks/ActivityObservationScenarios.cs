using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class ActivityObservationScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "activity-observation"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "ledger.db"); var character = new CharacterKey(GameRegion.Korea, 9966);
        var session = new LedgerSession(Guid.NewGuid(), character); var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var gil = new AssetKey(AssetNamespace.Item, 1); var item = new AssetKey(AssetNamespace.Item, 2);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        LedgerDomain Bag(int index) => new("character", character.ContentId, index);
        CaptureEnvelope Original(long sequence, DomainUpdate[] updates, FlowLeg[]? flows = null) => new(character,
            new(session.Id, CharacterInventoryProjector.Source, sequence), at.AddSeconds(sequence), sequence * Stopwatch.Frequency,
            "offline-observation-meaning", "Synthetic observation presentation", [.. updates], flows is null ? [] : [.. flows]);
        FlowLeg Unknown(long amount) => new(wallet, gil, "Gil", true, FlowKind.Unknown, amount, Confidence.Unclassified, true, "Synthetic unknown change");
        var originals = new[]
        {
            Original(1, [new(wallet, 1, true, true, [new(gil,"Gil",true,null,100)]), new(Bag(0),1,true,true,[])]),
            Original(2, [new(wallet, 2, true, true, [new(gil,"Gil",true,null,200)])]),
            Original(3, [new(wallet, 2, false, true, [new(gil,"Gil",true,200,210)])], [Unknown(10)]),
            Original(4, [new(wallet, 2, false, true, [new(gil,"Gil",true,210,215)]),new(Bag(1),1,true,true,[new(item,"Item",false,null,3)])], [Unknown(5)]),
            Original(5, [new(Bag(2),1,true,true,[])]),
            Original(6, [new(Bag(3),1,true,false,[new(item,"Rejected baseline",false,null,2)])]),
        };
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        async Task Store(CaptureEnvelope value) { if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Observation fixture rejected."); await writer.FlushAsync(); }
        foreach (var original in originals) await Store(original);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline); var filter = new HistoryFilter(new(at.AddHours(-1), at.AddHours(2)));
        var page = await reader.ActivitiesAsync(filter); var raw = await reader.HistoryAsync(filter);
        LedgerActivity Activity(int sequence, ActivityPage current) => current.Items.Single(row => row.RootCommit == raw.Items.Single(record => record.Id == originals[sequence - 1].Id).Commit);
        var baseline = Activity(1, page); var recheck = Activity(2, page); var delta = Activity(3, page); var mixed = Activity(4, page);
        var empty = Activity(5, page); var rejected = Activity(6, page);
        check(baseline.Kind == "Baseline" && baseline.ObservationKind == QuantityObservationKind.Baseline && baseline.Confidence == Confidence.Unclassified,
            "Baseline presentation changed original kind/confidence or missed explicit baseline flags.");
        check(baseline.Amounts.Single().StartingQuantity == 100 && baseline.Amounts.Single().Change is null && baseline.Causes.IsEmpty,
            "Baseline holdings became a money change or automatic cause.");
        check(recheck.ObservationKind == QuantityObservationKind.Baseline && recheck.Amounts.Single().StartingQuantity == 200,
            "Later baseline was falsely treated as a period income/change.");
        check(delta.ObservationKind == QuantityObservationKind.Change && delta.Amounts.Single().Change == 10 && delta.Amounts.Single().StartingQuantity is null,
            "Actual incremental observation became a baseline.");
        check(mixed.Kind == "Baseline" && mixed.ObservationKind == QuantityObservationKind.Mixed && mixed.Amounts.Single(amount => amount.Asset == gil).Change == 5 &&
            mixed.Amounts.Single(amount => amount.Asset == item).StartingQuantity == 3, "Mixed baseline/change original lost independent numeric meanings.");
        check(empty.ObservationKind == QuantityObservationKind.Baseline && empty.Amounts.IsEmpty && !empty.HasGap,
            "Empty applied baseline lost its observation type or fabricated quantity zero.");
        check(rejected.ObservationKind == QuantityObservationKind.Baseline && rejected.HasGap &&
            rejected.Amounts.Single() is { Applied: false, StartingQuantity: null, Change: null }, "Rejected baseline became a known balance.");
        var money = await reader.MoneyFlowAsync(filter.Range);
        check(money.LastBalance == 215 && money.ObservedNet == 15 && money.Income(true) == 0 && money.UnresolvedIn == 15 && money.BaselineValues == 2,
            "Presentation fields changed income, baseline exclusion or observed wallet net.");
        var sameAsset = Original(7, [new(wallet,3,true,true,[new(gil,"Gil",true,null,300)]),
            new(Bag(0),1,false,true,[new(gil,"Physical item1",false,0,1)])]); await Store(sameAsset);
        var refreshed = await reader.ActivitiesAsync(filter); var latestRaw = await reader.HistoryAsync(filter);
        var same = refreshed.Items.Single(row => row.RootCommit == latestRaw.Items.Single(record => record.Id == sameAsset.Id).Commit);
        check(same.ObservationKind == QuantityObservationKind.Mixed && same.Amounts is
            [{IsCurrency:true, StartingQuantity:300, Change:null, Applied:true, MultipleUnits:true},
             {IsCurrency:false, StartingQuantity:null, Change:1, Applied:true, MultipleUnits:true}],
            "A currency baseline and simultaneous item change were merged or lost their original units.");
        var frozen = await reader.ActivitiesAsync(filter, fence: page.Fence, dataset: page.Dataset, revision: page.Revision);
        check(JsonSerializer.Serialize(frozen.Items, SqliteRuntime.Json) == JsonSerializer.Serialize(page.Items, SqliteRuntime.Json),
            "Later observations changed pinned presentation/causes.");
        var csvPath = Path.Combine(folder, "observation.csv");
        await LedgerDataManagement.ExportActivitiesCsvAsync(reader, filter, page, csvPath);
        var csv = Csv(csvPath);
        check(csv.All(row => row.Length == 24) && csv[0][21] == "amount_source" && csv[0][22] == "quantity_observation_kind" && csv[0][23] == "automatic_causes_json",
            "Grouped CSV changed existing column positions or omitted appended meaning fields.");
        var baselineCsv = csv.Skip(1).Single(row => row[3] == baseline.RootCommit.ToString());
        check(baselineCsv[5] == "Baseline" && baselineCsv[6] == "Unclassified" && baselineCsv[15] == "" && baselineCsv[16] == "100" &&
            baselineCsv[22] == "Baseline" && baselineCsv[23] == "[]", "CSV baseline became classified income or lost starting quantity.");
        check(csv.Skip(1).Where(row => row[3] == mixed.RootCommit.ToString()).All(row => row[22] == "Mixed"), "CSV mixed observation was labeled as a pure baseline.");
        check(typeof(LedgerActivity).GetConstructors().Any(constructor => constructor.GetParameters().Length == 10),
            "LedgerActivity constructor compatibility was broken by read-only presentation properties.");
        await writer.DisposeAsync(); var bytes = File.ReadAllBytes(path);
        await reader.ActivitiesAsync(filter); await LedgerDataManagement.ExportActivitiesCsvAsync(reader, filter, frozen, Path.Combine(folder, "readonly.csv"));
        check(bytes.SequenceEqual(File.ReadAllBytes(path)), "Observation presentation/export modified source database.");
        var deltaCommit = delta.RootCommit;
        using (var db = SqliteRuntime.Open(path, false))
        using (var change = SqliteRuntime.Command(db, "UPDATE Observations SET payload=json_remove(payload,'$.Updates[0].IsBaseline') WHERE commit_id=$c", ("$c", deltaCommit))) change.ExecuteNonQuery();
        var missing = (await reader.ActivitiesAsync(filter)).Items.Single(row => row.RootCommit == deltaCommit);
        check(missing.ObservationKind == QuantityObservationKind.Unknown && missing.Confidence == delta.Confidence && missing.Amounts.Single().Change == 10,
            "Missing old baseline flag became a known baseline or changed original delta.");
        using (var db = SqliteRuntime.Open(path, false))
        using (var change = SqliteRuntime.Command(db, "UPDATE Observations SET payload=json_set(payload,'$.Updates[0].IsBaseline','true') WHERE commit_id=$c", ("$c", deltaCommit))) change.ExecuteNonQuery();
        check((await reader.ActivitiesAsync(filter)).Items.Single(row => row.RootCommit == deltaCommit).ObservationKind == QuantityObservationKind.Unknown,
            "String baseline flag was accepted as a JSON boolean.");
        using (var db = SqliteRuntime.Open(path, false))
        using (var change = SqliteRuntime.Command(db, "UPDATE Observations SET payload=NULL WHERE commit_id=$c", ("$c", empty.RootCommit))) change.ExecuteNonQuery();
        check((await reader.ActivitiesAsync(filter)).Items.Single(row => row.RootCommit == empty.RootCommit).ObservationKind == QuantityObservationKind.Unknown,
            "Unavailable baseline original became confirmed empty holdings.");
        var unchangedMoney = await reader.MoneyFlowAsync(filter.Range);
        check(unchangedMoney.Income(true) == 0 && unchangedMoney.ObservedNet == 15 && unchangedMoney.LastBalance == 300,
            "Missing presentation-only flags changed wallet accounting.");
        Console.WriteLine("Observation meaning/CSV/compatibility checks passed; checking multiple causes.");
        await MultipleCausesAsync(Path.Combine(folder, "multiple"), check);
        Console.WriteLine("Baseline/change/mixed/empty/unknown presentation, immutable quantities/financial semantics and appended CSV fields passed.");
    }

    private static string[][] Csv(string path)
    {
        using var parser = new TextFieldParser(path); parser.TextFieldType = FieldType.Delimited; parser.SetDelimiters(",");
        var rows = new List<string[]>(); while (!parser.EndOfData) rows.Add(parser.ReadFields()!); return rows.ToArray();
    }

    private static async Task MultipleCausesAsync(string folder, Action<bool, string> check)
    {
        Directory.CreateDirectory(folder); var path = Path.Combine(folder, "ledger.db");
        var character = new CharacterKey(GameRegion.Korea, 9967); var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000); var gil = new AssetKey(AssetNamespace.Item, 1);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1); var mono = Stopwatch.Frequency * 100;
        var baseline = new CaptureEnvelope(character, new(session.Id, CharacterInventoryProjector.Source, 1), at.AddSeconds(-10), mono - Stopwatch.Frequency * 10,
            "offline", "Synthetic baseline", [new(wallet,1,true,true,[new(gil,"Gil",true,null,1000)])], []);
        var q = new CaptureEnvelope(character, new(session.Id, CharacterInventoryProjector.Source, 2), at, mono, "offline", "Synthetic combined quantity",
            [new(wallet,1,false,true,[new(gil,"Gil",true,1000,17320)])], [new(wallet,gil,"Gil",true,FlowKind.Unknown,16320,Confidence.Unclassified,true,"Synthetic unknown")]);
        var logs = new[] { new CauseLog(new(session.Id,CauseLogContracts.LogSource,1),Guid.NewGuid(),2246,CauseActor.Local,gil,12000,0,at,mono),
            new CauseLog(new(session.Id,CauseLogContracts.LogSource,2),Guid.NewGuid(),2244,CauseActor.Local,gil,4320,0,at,mono) };
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var values = new[] { baseline, q }.Concat(logs.Select(log => new CaptureEnvelope(character,log.Id,at,mono,"cause-log/v1",JsonSerializer.Serialize(log),[],[])))
            .Append(MoneyBonusSet.Build(q,logs,new(session.Id,CauseLogContracts.FlowSource,1)));
        foreach (var value in values) if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Multi-cause presentation fixture rejected.");
        await writer.FlushAsync();
        Console.WriteLine("Multi-cause presentation originals saved.");
        var reader = new LedgerReader(path,character,LedgerPurpose.Offline); var filter = new HistoryFilter(new(at.AddHours(-1),at.AddHours(1)));
        var page = await reader.ActivitiesAsync(filter); var raw = await reader.HistoryAsync(filter);
        var row = page.Items.Single(item => item.RootCommit == raw.Items.Single(item => item.Id == q.Id).Commit);
        check(row.Cause == FlowCause.Unspecified && row.ObservationKind == QuantityObservationKind.Change &&
            row.Causes.SequenceEqual(new[] { FlowCause.RouletteBonus, FlowCause.AdventurerBonus }) && row.Confidence == Confidence.Estimated && row.EvidenceCount == 4,
            "Verified multi-cause set lost source labels or altered legacy single-cause/confidence fields.");
        check(page.Items.Single(item => item.RootCommit == raw.Items.Single(item => item.Id == baseline.Id).Commit).Causes.IsEmpty,
            "Baseline inherited causes from a later observation.");
        var csvPath = Path.Combine(folder,"multiple.csv"); await LedgerDataManagement.ExportActivitiesCsvAsync(reader,filter,page,csvPath);
        var exported = Csv(csvPath).Skip(1).Single(item => item[3] == row.RootCommit.ToString());
        check(exported[8] == "Unspecified" && exported[22] == "Change" && JsonSerializer.Deserialize<string[]>(exported[23])!
            .SequenceEqual(new[] { "RouletteBonus", "AdventurerBonus" }), "CSV multi-cause set changed previous fields or omitted verified causes.");
        var money = await reader.MoneyFlowAsync(filter.Range);
        check(money.Income(true) == 16320 && money.Income(false) == 0 && money.UnresolvedIn == 0 && money.LastBalance == 17320,
            "Multi-cause presentation changed estimated/confirmed/unresolved financial amounts.");
    }
}
