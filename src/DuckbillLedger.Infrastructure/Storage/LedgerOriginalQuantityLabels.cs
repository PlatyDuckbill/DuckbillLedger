namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    // Calendar reads can span hundreds of thousands of originals. Only distinct
    // commit keys need a temporary set. Stream payloads from the PK lookup into
    // jsonb_each instead of copying every original into another temporary table.
    private const string CalendarQuantityParentsSql = """
        parents AS NOT MATERIALIZED (
            SELECT o.commit_id,o.payload FROM (SELECT DISTINCT commit_id FROM qbase) p
            CROSS JOIN Observations o ON o.commit_id=p.commit_id)
        """;

    // The first ordinal can only be the first value in update zero. If this update is
    // empty the writer consumes the ordinal without storing a value. Only JSON booleans
    // are unit evidence. An absent field, 0/1, an item, and a currency stay distinct.
    // For later ordinals limit the window to the current original. Do not copy payloads
    // for the entire range into a temp table to locate one wallet value per commit.
    internal const string OriginalQuantityUnit = """
        CASE WHEN q.ordinal=0 THEN
            CASE json_type(o.payload,'$.Updates[0].Values[0].IsCurrency') WHEN 'true' THEN 1 WHEN 'false' THEN 0 END
        ELSE (
            SELECT CASE json_type(u.content,'$.Values['||(q.ordinal-u.base_ordinal)||'].IsCurrency')
                WHEN 'true' THEN 1 WHEN 'false' THEN 0 END
            FROM (
                SELECT v.value content,json_array_length(v.value,'$.Values') value_count,
                    coalesce(sum(max(json_array_length(v.value,'$.Values'),1)) OVER(
                        ORDER BY CAST(v.key AS INTEGER) ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING),0) base_ordinal
                FROM jsonb_each(o.payload,'$.Updates') v
            ) u WHERE q.ordinal>=u.base_ordinal AND q.ordinal<u.base_ordinal+u.value_count
        ) END
        """;

    // Caller supplies a bounded parents(commit_id,payload) CTE. An empty update consumes one
    // writer ordinal. Historical presentation must never consult mutable current Holdings.
    internal const string OriginalQuantityLabelsCte = """
        updates AS (
            SELECT p.commit_id,u.value content,
                coalesce(sum(max(json_array_length(u.value,'$.Values'),1)) OVER(
                    PARTITION BY p.commit_id ORDER BY CAST(u.key AS INTEGER)
                    ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING),0) base_ordinal
            FROM parents p,jsonb_each(p.payload,'$.Updates') u
        ), labels AS MATERIALIZED (
            SELECT u.commit_id,u.base_ordinal+CAST(v.key AS INTEGER) ordinal,
                json_extract(v.value,'$.Name') name,
                CASE WHEN json_type(v.value,'$.IsCurrency') IN('true','false') THEN json_extract(v.value,'$.IsCurrency') END currency
            FROM updates u,jsonb_each(u.content,'$.Values') v
        )
        """;
}
