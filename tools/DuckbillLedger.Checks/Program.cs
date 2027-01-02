using System.Globalization;
using DuckbillLedger.Core.Diagnostics;

var passed = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    passed++;
}

// Sustained bursts must not grow retained samples, reorder them, or remove repeated events.
var ring = new BoundedBuffer<int>(512);
for (var i = 0; i < 100_000; i++) ring.Add(i);
Check(ring.Count == 512 && ring.Overwritten == 99_488, "Ring did not remain bounded under burst.");
var copy = ring.Copy();
Check(copy.SequenceEqual(Enumerable.Range(99_488, 512)), "Recent samples lost chronological ordering.");
copy[0] = -1;
Check(ring.Copy()[0] == 99_488, "Snapshot exposed mutable live storage.");
ring.Clear();
ring.Add(7); ring.Add(7);
Check(ring.Count == 2 && ring.Copy().SequenceEqual([7, 7]), "Identical events were deduplicated.");
ring.Clear();
Check(ring.Count == 0 && ring.Overwritten == 0 && ring.Copy().Length == 0, "Reset retained previous samples/counters.");

var timings = Enumerable.Range(1, 100).Reverse().Select(i => (double)i).ToArray();
var statistics = new ProbeSeries(timings).Statistics();
Check(statistics.Count == 100 && statistics.Mean == 50.5 && statistics.P95 == 95 && statistics.P99 == 99 && statistics.Max == 100,
    "Rolling percentile or mean is incorrect.");
Check(timings[0] == 100 && new ProbeSeries([]).Statistics() == default, "Statistics changed its input or mishandled empty data.");

var records = new List<ProbeRecord>();
long sequence = 0;
var at = DateTimeOffset.Parse("2026-12-16T00:00:00Z", CultureInfo.InvariantCulture);
for (var i = 0; i < 80; i++) records.Add(new(++sequence, at, 1, ProbeRecordKind.Inventory, After: new(1, 3, false, false, 0)));
for (var i = 0; i < 40; i++) records.Add(new(++sequence, at, 1, ProbeRecordKind.Log, LogId: 745));
for (var i = 0; i < 40; i++) records.Add(new(++sequence, at, 1, ProbeRecordKind.ContainerState));
for (var i = 0; i < 12; i++) records.Add(new(++sequence, at, 1, ProbeRecordKind.RetainerCandidate));
for (var i = 0; i < 4; i++) records.Add(new(++sequence, at, 1, ProbeRecordKind.Session));
var empty = new ProbeMetrics(new([]), new([]), new([]), new([]), 0, 0);
var snapshot = new ProbeSnapshot(ProbeMode.Stopped, ProbeFault.None, true, true, true, 1,
    0, 0, 0, 0, 0, 0, 0, 0, 0, 0, empty, empty, records.ToArray());
var report = ProbeReport.Create(snapshot);
var lines = report.Split('\n').Where(line => line.Length > 0 && char.IsDigit(line[0])).ToArray();
Check(lines.Length == 60 && lines.Count(line => line.Contains(" Inventory ", StringComparison.Ordinal)) == 32 &&
    lines.Count(line => line.Contains(" Log ", StringComparison.Ordinal)) == 16 &&
    lines.Count(line => line.Contains(" RetainerCandidate ", StringComparison.Ordinal)) == 4,
    "Report exceeded its per-kind limits or lost retainer context behind container noise.");
Check(lines.Select(line => long.Parse(line.Split(' ')[0], CultureInfo.InvariantCulture)).SequenceEqual(
    lines.Select(line => long.Parse(line.Split(' ')[0], CultureInfo.InvariantCulture)).Order()), "Report reordered its evidence.");
Check(report.Contains("OwnerAttribution=unverified", StringComparison.Ordinal) &&
    report.Contains("not-inventory-service-duration", StringComparison.Ordinal) &&
    report.Contains("unknown parameters are not zero evidence", StringComparison.Ordinal), "Report omitted interpretation safeguards.");
Check(report.Length < 24_000, "Default diagnostic report is unexpectedly large.");
var guardReport = ProbeReport.Create(snapshot with
{
    Guard = new(1, 1, 0, 1, 0, 0),
    Records = [new(1, at, 1, ProbeRecordKind.Inventory, Area: ProbeArea.RetainerContainers,
        Guard: DuckbillLedger.Core.Inventory.InventoryAdmission.AwaitingSnapshot)],
});
Check(guardReport.Contains("ReceiptAdapter=unavailable", StringComparison.Ordinal) &&
    guardReport.Contains("VerifiedDomains=0", StringComparison.Ordinal) &&
    guardReport.Contains("Guard=AwaitingSnapshot", StringComparison.Ordinal),
    "Diagnostic output hid unverified staging behind a confirmed result.");

// Loading an existing retainer must not evict all evidence of earlier body movement from the report.
var burst = new List<ProbeRecord>
{
    new(1, at, 1, ProbeRecordKind.Inventory, Before: new(4220, 1, false, false, 0),
        Area: ProbeArea.CharacterContainers, InventoryKind: ProbeInventoryKind.Removed),
};
for (var i = 2; i < 124; i++)
    burst.Add(new(i, at, 1, ProbeRecordKind.Inventory, After: new((uint)i, 999, false, false, 0),
        Area: ProbeArea.RetainerContainers, InventoryKind: ProbeInventoryKind.Added));
burst.Add(new(124, at, 1, ProbeRecordKind.Inventory, After: new(1, 92075, false, false, 0),
    Area: ProbeArea.CharacterContainers, InventoryKind: ProbeInventoryKind.Changed,
    Wallet: new(ProbeWalletState.Present, 92075, ProbeWalletSource.InventoryManagerGil)));
var protectedReport = ProbeReport.Create(snapshot with { Records = burst.ToArray() });
var protectedRows = protectedReport.Split('\n').Where(line => line.Length > 0 && char.IsDigit(line[0])).ToArray();
Check(protectedRows.Length == 32 && protectedRows.Any(line => line.StartsWith("1 ", StringComparison.Ordinal)) &&
    protectedRows.Any(line => line.StartsWith("124 ", StringComparison.Ordinal)), "Retainer loading hid a body transfer or gil cross-check.");
Check(protectedReport.Contains("Via=InventoryManagerGil", StringComparison.Ordinal), "Wallet reader provenance is missing.");

var worst = new ProbeWorstCosts();
worst.Consider(new(1, at, 1, 1, ProbeCostKind.Tick, 3.0595, null, Phase: ProbeCostPhase.Start));
worst.Consider(new(2, at, 2, 1, ProbeCostKind.Inventory, 1.2578, 1784, Batch: 1, Input: 124));
for (var i = 3; i < 10_000; i++) worst.Consider(new(i, at, i, 1, ProbeCostKind.Log, .001, 0));
Check(worst.Copy().Length == 8 && worst.Copy().Any(cost => cost.Ordinal == 1) && worst.Copy().Any(cost => cost.Ordinal == 2),
    "A quiet tail evicted the run's early expensive scopes.");
worst.Consider(new(10_001, at, 10_001, 1, ProbeCostKind.Log, double.NaN, 0));
Check(worst.Copy().All(cost => double.IsFinite(cost.Milliseconds)), "Nonfinite cost entered the bounded peaks.");
var peakReport = ProbeReport.Create(snapshot with { WorstCosts = worst.Copy() });
Check(peakReport.Contains("Peak Scope=Tick Phase=Start", StringComparison.Ordinal) &&
    peakReport.Contains("Input=124", StringComparison.Ordinal), "Peak scope phase/batch evidence was lost.");
worst.Clear();
Check(worst.Copy().Length == 0, "Peaks survived a new observation run.");

var measurements = new ProbeMeasurements { PendingOwnMilliseconds = 1.2578 };
measurements.FlushFrame();
for (var i = 0; i < 5000; i++) { measurements.PendingOwnMilliseconds = .001; measurements.FlushFrame(); }
var measured = measurements.Copy();
Check(measured.TotalFrames == 5001 && measured.RunMaxOwnFrame == 1.2578 && measured.OwnFrame.Statistics().Max == .001,
    "Whole-run maximum was confused with a rolling timing window.");
measurements.Clear();
Check(measurements.Copy().TotalFrames == 0 && measurements.Copy().RunMaxOwnFrame == 0,
    "Whole-run maxima leaked into the next measurement.");

InventoryChecks.Run(Check);
MoneyPeriodChecks.Run(Check);
LoginTimeChecks.Run(Check);
MoneySourceChecks.Run(Check);
RetainerEvidenceChecks.Run(Check);
RetainerBookChecks.Run(Check);
RetainerGilChecks.Run(Check);
ExplainedCostChecks.Run(Check);
DutyVisitChecks.Run(Check);
DutyLootChecks.Run(Check);
ItemMoveChecks.Run(Check);
ItemNoticeChecks.Run(Check);
GilSourceChecks.Run(Check);
NamedItemChecks.Run(Check);
KeptCurrencyChecks.Run(Check);
BozjaChecks.Run(Check); RehearsalChecks.Run(Check);
RecordingRetryChecks.Run(Check);
ShopTradeChecks.Run(Check);
ServicePaymentChecks.Run(Check);
ItemOpenedChecks.Run(Check);
MarketChecks.Run(Check);
Console.WriteLine($"PASS: {passed} offline checks (capture/report bounds, timing, owner/session isolation, retainer switch/reopen, zero balances, reconciliation, receipt-bound transfer matching).");
