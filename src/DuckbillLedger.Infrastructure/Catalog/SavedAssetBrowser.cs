using System.Collections.Immutable;
using System.Globalization;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Catalog;

public sealed record NamedHolding(AssetHoldingTotal Holding, string Name);
public sealed record SavedAssetPage(ImmutableArray<NamedHolding> Items, int Total, int Matched, int Page,
    string Search, bool Busy, string? Error)
{
    /// <summary>Everything that matches, for a list that draws only the rows in sight.</summary>
    public ImmutableArray<NamedHolding> Matches { get; init; } = [];
}

/// <summary>Prepares local saved holdings and static display names off Draw/Framework. The source
/// never contains game pointers. One joined job and generation checks isolate replaced datasets.</summary>
public sealed class SavedAssetBrowser(AssetNameCache names)
{
    public const int PageSize = 200, MaximumAssets = 16384;
    private readonly object gate = new();
    private SavedAssetPage state = new([], 0, 0, 0, "", false, null);
    private ImmutableArray<AssetHoldingTotal> source = [];
    private ImmutableArray<NamedHolding> prepared;
    private ImmutableArray<AssetHoldingTotal> preparedSource;
    private string sourceKey = "";
    private bool synthetic, stopped;
    private CancellationTokenSource? cancellation;
    private Task operation = Task.CompletedTask;
    private int generation;
    public SavedAssetPage State { get { lock (gate) return state; } }
    public Task PendingOperation { get { lock (gate) return operation; } }

    public bool HasSource(string key, ImmutableArray<AssetHoldingTotal> holdings, bool isSynthetic)
    {
        if (holdings.IsDefault) holdings = [];
        lock (gate) return !stopped && key == sourceKey && holdings == source && isSynthetic == synthetic;
    }

    public void SetSource(string key, ImmutableArray<AssetHoldingTotal> holdings, bool isSynthetic)
    {
        if (holdings.IsDefault) holdings = [];
        if (holdings.Length > MaximumAssets) throw new ArgumentException("Saved asset display capacity exceeded.");
        lock (gate)
        {
            if (stopped || key == sourceKey && holdings == source && isSynthetic == synthetic) return;
            var changedContext = key != sourceKey || isSynthetic != synthetic;
            source = holdings; sourceKey = key; synthetic = isSynthetic;
            prepared = default; preparedSource = default;
            // The same ledger keeps its last complete page until the new one is ready.
            // Another ledger never shows rows of the previous one.
            if (changedContext) state = state with { Items = [], Matches = [], Total = holdings.Length, Matched = 0, Search = "", Page = 0 };
            Start(state.Search, state.Page);
        }
    }

    public void Search(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 256) throw new ArgumentException("Search length exceeded.");
        lock (gate) { if (!stopped) Start(value.Trim(), 0); }
    }

    public void Move(int delta)
    {
        if (delta is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(delta));
        lock (gate)
        {
            if (stopped || state.Busy || state.Error is not null) return;
            var page = Math.Clamp(state.Page + delta, 0, Math.Max(0, (state.Matched - 1) / PageSize));
            if (page != state.Page) Start(state.Search, page);
        }
    }

    private void Start(string search, int page)
    {
        cancellation?.Cancel();
        var tokenSource = new CancellationTokenSource(); cancellation = tokenSource;
        var version = ++generation;
        var holdings = source; var fake = synthetic;
        var ready = source == preparedSource ? prepared : default;
        var previous = operation;
        state = state with { Busy = true, Search = search, Error = null };
        operation = Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                var token = tokenSource.Token; token.ThrowIfCancellationRequested();
                if (ready.IsDefault)
                {
                    var items = ImmutableArray.CreateBuilder<NamedHolding>(holdings.Length);
                    foreach (var holding in holdings)
                    {
                        token.ThrowIfCancellationRequested();
                        items.Add(new(holding, await names.ResolveAsync(holding.Asset, holding.Name, fake, token).ConfigureAwait(false)));
                    }
                    ready = items.MoveToImmutable();
                }
                var numeric = uint.TryParse(search, NumberStyles.None, CultureInfo.InvariantCulture, out var itemId);
                var matches = ready.Where(h => search.Length == 0 || (numeric ? h.Holding.Asset.Id == itemId :
                    h.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || h.Holding.Name.Contains(search, StringComparison.OrdinalIgnoreCase))).ToImmutableArray();
                token.ThrowIfCancellationRequested();
                page = Math.Clamp(page, 0, Math.Max(0, (matches.Length - 1) / PageSize));
                var result = new SavedAssetPage(matches.Skip(page * PageSize).Take(PageSize).ToImmutableArray(), holdings.Length, matches.Length, page, search, false, null) { Matches = matches };
                lock (gate) if (generation == version)
                { prepared = ready; preparedSource = holdings; state = result; }
            }
            catch (OperationCanceledException) when (tokenSource.IsCancellationRequested) { }
            catch (Exception exception)
            { lock (gate) if (generation == version) state = state with { Items = [], Matches = [], Busy = false, Error = exception.Message }; }
            finally
            {
                lock (gate) if (ReferenceEquals(cancellation, tokenSource)) cancellation = null;
                tokenSource.Dispose();
            }
        });
    }

    public async Task StopAsync()
    {
        Task pending;
        lock (gate) { stopped = true; cancellation?.Cancel(); generation++; pending = operation; state = state with { Items = [], Matches = [], Busy = false }; }
        await pending.ConfigureAwait(false);
    }
}
