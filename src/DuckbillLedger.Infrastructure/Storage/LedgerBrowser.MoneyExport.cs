using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public enum MoneyCsvKind { Sources, Trend, Comparison }

/// <summary>The displayed chart interval and optional source are captured at click time.</summary>
public sealed record MoneyCsvRequest(MoneyCsvKind Kind, bool IncludeEstimates,
    StatisticsPeriod? Period = null, FlowCause? Source = null);

internal sealed record MoneyCsvSnapshot(MoneyCsvRequest Request, MoneyFlowSnapshot Current,
    TimeZoneInfo Zone, MoneyTrendSnapshot? Trend, MoneyComparison? Comparison)
{
    internal static MoneyCsvSnapshot? From(LedgerBrowserState s, MoneyCsvRequest request, TimeZoneInfo zone)
    {
        if (request is null || s.Busy || s.Restore is not null || s.WalletBalances is not null ||
            s.Dashboard is not { } view || s.MoneyFlow is not { } money ||
            money.Wallet != new LedgerDomain("character",s.Character.ContentId,2000) ||
            money.Dataset != view.Dataset || money.Revision != view.Revision ||
            money.Fence != view.Fence || money.Range != s.Filter.Range) return null;
        var plain = request.Source is null && request.Period is null;
        return request.Kind switch
        {
            MoneyCsvKind.Sources when plain && s.PeriodComparison is null => new(request,money,zone,null,null),
            MoneyCsvKind.Comparison when plain && s.PeriodComparison is { } pair && ReferenceEquals(pair.Current,money) =>
                new(request,money,pair.Periods.Calendar,null,pair),
            MoneyCsvKind.Trend when s.PeriodComparison is null && s.MoneyTrend is { SelectedSource: null } trend &&
                trend.Matches(money) && trend.Period == request.Period &&
                (request.Source is null || money.Sources.Any(row => row.Cause == request.Source)) =>
                new(request,money,zone,trend,null),
            _ => null
        };
    }
}

public sealed partial class LedgerBrowser
{
    /// <summary>A stale click may not switch sources, replace pending work or use a
    /// different calendar. No file is created until the worker validates the source.</summary>
    public bool TryExportMoneyCsv(LedgerBrowserState expected, MoneyCsvRequest request, string destination)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || string.IsNullOrWhiteSpace(destination) ||
                MoneyCsvSnapshot.From(expected,request,timeProvider.LocalTimeZone) is not { } selection) return false;
            Start(async (s, token) =>
            {
                var currentGeneration = Volatile.Read(ref generation);
                var progress = new InlineProgress<StatisticsExportProgress>(p =>
                {
                    lock (gate)
                        if (!token.IsCancellationRequested && currentGeneration == generation)
                            state = state with { CsvProgress = p };
                });
                var count = await LedgerDataManagement.ExportMoneyCsvAsync(Reader(s),selection,destination,progress,token)
                    .ConfigureAwait(false);
                return s with
                {
                    CsvProgress = null, Result = $"{count} · {destination}",
                    Artifact = new(DataArtifactKind.Csv,Path.GetFullPath(destination),timeProvider.GetUtcNow(),selection.Current.Dataset)
                };
            });
            return true;
        }
    }
}
