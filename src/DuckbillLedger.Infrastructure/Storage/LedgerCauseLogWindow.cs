using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed record StoredCauseLog(long Commit, DateTimeOffset ObservedAt, long MonotonicTicks,
    CauseLog? Log, bool OriginalConsistent);

/// <summary>Independent originals selected by recorded time, never inferred parent links or flows.</summary>
public sealed record CauseLogWindow(Guid Dataset, Guid Revision, long Fence, long AnchorCommit,
    ObservationId Anchor, DateTimeOffset AnchorObservedAt, DateTimeOffset FromUtc, DateTimeOffset ToUtc,
    long? WalletBefore, long? WalletAfter, ImmutableArray<StoredCauseLog> Logs, bool HasMore, long? AnchorMonotonicTicks = null)
{
    public const int MaximumLogs = 64;
    public const int RadiusSeconds = 3;

    public string SupportText()
    {
        // Deliberately omit character/session/receipt IDs, paths, chat and arbitrary evidence strings.
        var text = new StringBuilder("DuckbillLedgerCauseWindow/v1\nSelection=recorded-time-only; not-linked; not-a-server-receipt\n");
        text.Append(CultureInfo.InvariantCulture, $"AnchorCommit={AnchorCommit} At={AnchorObservedAt:O} Fence={Fence}\n");
        if (AnchorMonotonicTicks is { } mono) text.Append(CultureInfo.InvariantCulture, $"AnchorMono={mono}\n");
        text.Append(CultureInfo.InvariantCulture, $"From={FromUtc:O} Through={ToUtc:O} Rows={Logs.Length} Truncated={HasMore}\n");
        if (WalletBefore is { } before && WalletAfter is { } after)
            text.Append(CultureInfo.InvariantCulture, $"WalletBefore={before} WalletAfter={after}\n");
        foreach (var row in Logs)
        {
            text.Append(CultureInfo.InvariantCulture, $"Commit={row.Commit} At={row.ObservedAt:O} Mono={row.MonotonicTicks} Consistent={row.OriginalConsistent}");
            if (row.Log is { } log)
                text.Append(CultureInfo.InvariantCulture, $" LogId={log.LogId} Actor={(int)log.Actor} Asset={LedgerKeys.Asset(log.Asset)} Quantity={log.Quantity} Gil={log.Gil}");
            text.AppendLine();
        }
        return text.ToString();
    }
}

public sealed partial class LedgerReader
{
    public static bool CanInspectCauseLogs(ObservationDetail detail) => detail.Original is { } original &&
        original.Id.Source == CharacterInventoryProjector.Source && !original.Updates.IsDefaultOrEmpty &&
        original.Updates.Any(update => update.Domain.Kind == "character" && update.Domain.OwnerId == original.Character.ContentId &&
            update.Domain.Container == 2000 && !update.Values.IsDefaultOrEmpty && update.Values.Any(value =>
                value.Asset == new AssetKey(AssetNamespace.Item, 1) && value.IsCurrency && value.Before is { } before && before != value.After));

    public Task<CauseLogWindow?> CauseLogWindowAsync(long anchorCommit, long fence, Guid dataset, Guid revision,
        CancellationToken cancellationToken = default) => ReadAsync(db =>
    {
        if (LedgerSchema.Validate(db, Character, Purpose) != dataset || Revision(db) != revision)
            throw new InvalidOperationException("Database changed; refresh before inspecting saved logs.");
        if (fence < 0 || fence > LedgerWriter.MaximumCommit(db)) throw new ArgumentOutOfRangeException(nameof(fence));
        var detail = Detail(db, anchorCommit, fence);
        if (!CanInspectCauseLogs(detail)) return null;
        var anchor = detail.Original!;
        if (!anchor.IsValid || anchor.Character != Character || anchor.Id != detail.Item.Id || anchor.ObservedAt != detail.Item.ObservedAt ||
            anchor.MonotonicTicks != SqliteRuntime.Long(db, "SELECT monotonic FROM Observations WHERE commit_id=$c", ("$c", anchorCommit)))
            throw new InvalidDataException("Quantity original does not agree with its saved metadata.");
        var radius = TimeSpan.FromSeconds(CauseLogWindow.RadiusSeconds).Ticks;
        var ticks = detail.Item.ObservedAt.UtcTicks;
        var from = new DateTimeOffset(Math.Max(DateTimeOffset.MinValue.UtcTicks, ticks - radius), TimeSpan.Zero);
        var through = new DateTimeOffset(Math.Min(DateTimeOffset.MaxValue.UtcTicks, ticks + radius), TimeSpan.Zero);
        var rows = ImmutableArray.CreateBuilder<StoredCauseLog>();
        using var command = SqliteRuntime.Command(db, """
            SELECT o.commit_id,o.session,o.source,o.sequence,o.observed,o.monotonic,
              CASE WHEN length(o.evidence)<=65536 THEN o.evidence ELSE NULL END,
              CASE WHEN length(o.payload)<=131072 THEN o.payload ELSE NULL END
            FROM Observations o
            WHERE o.observed>=$from AND o.observed<=$through AND o.commit_id<=$fence
              AND o.session=$session AND o.source=$source
              AND CASE WHEN json_valid(o.payload) THEN coalesce(json_extract(o.payload,'$.ContractVersion'),'') NOT IN('retainer-gil/v1','gil-payment/v1','market-listing/v1') ELSE 1 END
            ORDER BY o.observed,o.commit_id LIMIT $limit
            """, ("$from", from.UtcTicks), ("$through", through.UtcTicks), ("$fence", fence),
            ("$session", anchor.Id.Session.ToString("N")), ("$source", CauseLogContracts.LogSource), ("$limit", CauseLogWindow.MaximumLogs + 1));
        using (var reader = command.ExecuteReader()) while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var commit = reader.GetInt64(0);
            var id = new ObservationId(Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetInt64(3));
            var observed = new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero);
            var mono = reader.GetInt64(5);
            CauseLog? log = null;
            var consistent = false;
            if (!reader.IsDBNull(6) && !reader.IsDBNull(7))
            {
                try
                {
                    var evidence = reader.GetString(6);
                    log = JsonSerializer.Deserialize<CauseLog>(evidence, SqliteRuntime.Json);
                    var original = JsonSerializer.Deserialize<CaptureEnvelope>(reader.GetString(7), SqliteRuntime.Json);
                    consistent = log is not null && CauseLogContracts.Expected.ContainsKey(log.LogId) && CauseLogContracts.IsValid(log) &&
                        log.Id == id && log.ObservedAt == observed && log.MonotonicTicks == mono && original is not null &&
                        original.Character == Character && original.Id == id && original.ObservedAt == observed && original.MonotonicTicks == mono &&
                        original.ContractVersion == "cause-log/v1" && original.Evidence == evidence && original.Updates.IsDefaultOrEmpty && original.Flows.IsDefaultOrEmpty;
                }
                catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException or OverflowException)
                { log = null; }
            }
            rows.Add(new(commit, observed, mono, log, consistent));
        }
        var more = rows.Count > CauseLogWindow.MaximumLogs;
        if (more) rows.RemoveAt(rows.Count - 1);
        var wallet = anchor.Updates.Where(update => update.Domain.Kind == "character" && update.Domain.OwnerId == Character.ContentId &&
            update.Domain.Container == 2000 && update.Verified && !update.IsBaseline)
            .SelectMany(update => update.Values).Where(value => value.Asset == new AssetKey(AssetNamespace.Item, 1) && value.IsCurrency && value.Before is not null).ToArray();
        return new CauseLogWindow(dataset, revision, fence, anchorCommit, anchor.Id, detail.Item.ObservedAt, from, through,
            wallet.Length == 1 ? wallet[0].Before : null, wallet.Length == 1 ? wallet[0].After : null, rows.ToImmutable(), more, anchor.MonotonicTicks);
    }, cancellationToken);
}
