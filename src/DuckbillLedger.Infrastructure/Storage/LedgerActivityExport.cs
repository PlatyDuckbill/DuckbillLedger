using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

internal sealed record ActivityEvidenceReference(long Commit, string Observation);

public sealed partial class LedgerReader
{
    internal Task<Dictionary<long, ImmutableArray<ActivityEvidenceReference>>> ActivityExportEvidenceAsync(ActivityPage page, CancellationToken token) => ReadAsync(db =>
    {
        ValidateActivitySnapshot(db, page.Dataset, page.Revision);
        var members = ActivityMembers(db, page.Items.Select(row => row.RootCommit).ToArray(), page.Fence);
        var commits = members.Values.SelectMany(x => x).Distinct().ToArray();
        using var query = SqliteRuntime.Command(db, "SELECT commit_id,stable_id FROM Observations WHERE commit_id IN(SELECT value FROM json_each($ids)) AND commit_id<=$fence",
            ("$ids", JsonSerializer.Serialize(commits)), ("$fence", page.Fence));
        var ids = new Dictionary<long, string>();
        using (var rows = query.ExecuteReader()) while (rows.Read()) ids.Add(rows.GetInt64(0), rows.GetString(1));
        if (ids.Count != commits.Length) throw new InvalidDataException("Grouped history evidence is missing.");
        return members.ToDictionary(kv => kv.Key, kv => kv.Value.Select(commit => new ActivityEvidenceReference(commit, ids[commit])).ToImmutableArray());
    }, token);
}

public static partial class LedgerDataManagement
{
    /// <summary>One row per original activity amount; evidence-only groups get one empty-amount row.
    /// Exports the complete frozen query, independent of the UI's 2000-row retained window.</summary>
    public static async Task<long> ExportActivitiesCsvAsync(LedgerReader reader, HistoryFilter filter, ActivityPage snapshot,
        string destination, IProgress<StatisticsExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        destination = Path.GetFullPath(destination); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            long count = 0; var pages = 0;
            var page = await reader.ActivitiesAsync(filter, fence: snapshot.Fence, dataset: snapshot.Dataset, revision: snapshot.Revision, cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await using (var csv = new StreamWriter(stream, new UTF8Encoding(true)))
            {
                await csv.WriteLineAsync("dataset,revision,fence,root_commit,observed_utc,kind,automatic_confidence,has_gap,automatic_cause,flow_kind,evidence_count,has_additional_changes,asset_key,asset_name,is_currency,signed_change_or_flow,starting_quantity,applied,labels_complete,evidence_commits_json,evidence_observations_json,amount_source,quantity_observation_kind,automatic_causes_json").ConfigureAwait(false);
                while (true)
                {
                    var evidence = await reader.ActivityExportEvidenceAsync(page, cancellationToken).ConfigureAwait(false);
                    foreach (var activity in page.Items)
                    {
                        var references = evidence[activity.RootCommit];
                        var prefix = new[] { Text(page.Dataset.ToString("N")), Text(page.Revision.ToString("N")), Number(page.Fence), Number(activity.RootCommit),
                            Text(activity.ObservedAt.ToString("O")), Text(activity.Kind), Text(activity.Confidence.ToString()), Number(activity.HasGap ? 1 : 0), Text(activity.Cause.ToString()),
                            Text(activity.FlowKind?.ToString() ?? ""), Number(activity.EvidenceCount), Number(activity.HasAdditionalChanges ? 1 : 0) };
                        var suffix = new[] { Text(JsonSerializer.Serialize(references.Select(row => row.Commit))), Text(JsonSerializer.Serialize(references.Select(row => row.Observation))) };
                        async Task Row(ActivityAmount? amount)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var values = amount is null ? new[] { "", "", "", "", "", "", "" } :
                                new[] { Text(LedgerKeys.Asset(amount.Asset)), Text(amount.Name), amount.IsCurrency is { } currency ? Number(currency ? 1 : 0) : "",
                                    NullableNumber(amount.Change), NullableNumber(amount.StartingQuantity), Number(amount.Applied ? 1 : 0), Number(amount.LabelsComplete ? 1 : 0) };
                            await csv.WriteLineAsync(string.Join(',', prefix.Concat(values).Concat(suffix)
                                .Append(Text(amount is null ? "" : amount.FromQuantity ? "quantity" : "flow"))
                                .Append(Text(activity.ObservationKind.ToString()))
                                .Append(Text(JsonSerializer.Serialize(activity.Causes.IsDefaultOrEmpty ? Array.Empty<string>() : activity.Causes.Select(cause => cause.ToString()).ToArray()))))).ConfigureAwait(false); count++;
                        }
                        if (activity.Amounts.IsEmpty) await Row(null).ConfigureAwait(false);
                        else foreach (var amount in activity.Amounts) await Row(amount).ConfigureAwait(false);
                    }
                    progress?.Report(new(count, ++pages, filter.Range.FromUtc, filter.Range.ToUtc));
                    if (page.Next is null) break;
                    page = await reader.ActivitiesAsync(filter, cursor: page.Next, fence: snapshot.Fence, dataset: snapshot.Dataset, revision: snapshot.Revision,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                await csv.FlushAsync(cancellationToken).ConfigureAwait(false); stream.Flush(true);
            }
            await reader.ReadAsync(db =>
            {
                if (LedgerSchema.Validate(db, reader.Character, reader.Purpose) != snapshot.Dataset || LedgerReader.Revision(db) != snapshot.Revision)
                    throw new InvalidOperationException("Grouped history source changed during export.");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested(); File.Move(temporary, destination, false); return count;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
