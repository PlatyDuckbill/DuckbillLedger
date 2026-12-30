using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

internal static class LedgerEquipment
{
    internal static bool Exists(SqliteConnection db) => SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='EquipmentObservations'") != 0;
    private static void Ensure(SqliteConnection db) => SqliteRuntime.Execute(db, """
        CREATE TABLE IF NOT EXISTS EquipmentObservations(commit_id INTEGER PRIMARY KEY REFERENCES Observations(commit_id),
            domain TEXT NOT NULL,epoch INTEGER NOT NULL,baseline INTEGER NOT NULL,available INTEGER NOT NULL,applied INTEGER NOT NULL,reason TEXT NOT NULL) STRICT;
        CREATE INDEX IF NOT EXISTS ix_equipment_domain ON EquipmentObservations(domain,commit_id);
        CREATE TABLE IF NOT EXISTS EquipmentState(domain TEXT PRIMARY KEY,session TEXT NOT NULL,epoch INTEGER NOT NULL,sequence INTEGER NOT NULL,
            available INTEGER NOT NULL,block_ticket INTEGER NOT NULL,last_commit INTEGER NOT NULL) STRICT;
        """);

    internal static void Apply(SqliteConnection db, CaptureEnvelope envelope, long ticket, long commit)
    {
        Ensure(db); var update = envelope.Equipment!; var domain = update.Domain.ToString();
        string? oldSession = null; long epoch = -1, sequence = 0, blocked = -1; var available = false;
        using (var command = SqliteRuntime.Command(db, "SELECT session,epoch,sequence,available,block_ticket FROM EquipmentState WHERE domain=$d", ("$d", domain)))
        using (var row = command.ExecuteReader()) if (row.Read())
        { oldSession = row.GetString(0); epoch = row.GetInt64(1); sequence = row.GetInt64(2); available = row.GetInt32(3) != 0; blocked = row.GetInt64(4); }
        var same = oldSession == envelope.Id.Session.ToString("N");
        var reason = same && (ticket <= blocked || update.Epoch < epoch || envelope.Id.Sequence <= sequence) ? "late equipment snapshot; new baseline required" :
            update.Available && !update.IsBaseline && (!same || update.Epoch != epoch || !available) ? "missing equipment session/epoch baseline" : "applied";
        var applied = reason == "applied";
        if (applied)
            SqliteRuntime.Execute(db, """
                INSERT INTO EquipmentState VALUES($d,$s,$ep,$seq,$a,-1,$c)
                ON CONFLICT(domain) DO UPDATE SET session=$s,epoch=$ep,sequence=$seq,available=$a,block_ticket=-1,last_commit=$c
                """, ("$d", domain), ("$s", envelope.Id.Session.ToString("N")), ("$ep", update.Epoch), ("$seq", envelope.Id.Sequence), ("$a", update.Available ? 1 : 0), ("$c", commit));
        else SqliteRuntime.Execute(db, "UPDATE EquipmentState SET available=0,last_commit=$c WHERE domain=$d", ("$c", commit), ("$d", domain));
        SqliteRuntime.Execute(db, "INSERT INTO EquipmentObservations VALUES($c,$d,$ep,$b,$a,$ap,$r)", ("$c", commit), ("$d", domain), ("$ep", update.Epoch),
            ("$b", update.IsBaseline ? 1 : 0), ("$a", applied && update.Available ? 1 : 0), ("$ap", applied ? 1 : 0), ("$r", applied && !update.Available ? "equipment view unavailable" : reason));
        SqliteRuntime.Execute(db, "INSERT INTO Decisions VALUES($c,0,$d,$r)", ("$c", commit), ("$d", "equipment/" + domain), ("$r", reason));
        if (!applied || !update.Available) SqliteRuntime.Execute(db, "UPDATE Observations SET has_gap=1 WHERE commit_id=$c", ("$c", commit));
    }

    internal static void Gap(SqliteConnection db, LedgerSession session, string domain, long commit, long blockTicket, string reason)
    {
        Ensure(db);
        SqliteRuntime.Execute(db, """
            INSERT INTO EquipmentState VALUES($d,$s,0,0,0,$b,$c)
            ON CONFLICT(domain) DO UPDATE SET session=$s,
                epoch=CASE WHEN EquipmentState.session<>$s THEN 0 ELSE EquipmentState.epoch END,
                sequence=CASE WHEN EquipmentState.session<>$s THEN 0 ELSE EquipmentState.sequence END,
                available=0,block_ticket=CASE WHEN EquipmentState.session<>$s THEN $b ELSE max(EquipmentState.block_ticket,$b) END,last_commit=$c
            """, ("$d", domain), ("$s", session.Id.ToString("N")), ("$b", blockTicket), ("$c", commit));
        SqliteRuntime.Execute(db, "INSERT INTO EquipmentObservations SELECT $c,domain,epoch,0,0,0,$r FROM EquipmentState WHERE domain=$d",
            ("$c", commit), ("$r", reason), ("$d", domain));
    }

    internal static void GlobalGap(SqliteConnection db, LedgerSession session, long commit, long blockTicket, string reason)
        => InvalidateSession(db, session, blockTicket, reason);

    internal static void InvalidateSession(SqliteConnection db, LedgerSession session, long blockTicket, string reason)
    {
        if (!Exists(db)) return;
        var domains = new List<string>();
        using (var command = SqliteRuntime.Command(db, "SELECT domain FROM EquipmentState ORDER BY domain LIMIT 129"))
        using (var rows = command.ExecuteReader()) while (rows.Read()) domains.Add(rows.GetString(0));
        if (domains.Count > EquipmentObservation.Containers.Length) throw new InvalidDataException("Equipment domain limit exceeded.");
        foreach (var domain in domains)
        {
            var parsed = LedgerKeys.ParseDomain(domain);
            if (parsed.Kind != "character" || parsed.OwnerId != session.Character.ContentId || EquipmentObservation.MaximumSlotsFor(parsed.Container) == 0)
                throw new InvalidDataException("Equipment state belongs to an unsupported owner/container.");
            // Each marker owns an observation, preserving the legacy one-header-per-commit table.
            LedgerWriter.WriteGap(db, session, new(domain, blockTicket, 0, reason, true));
        }
    }
}
