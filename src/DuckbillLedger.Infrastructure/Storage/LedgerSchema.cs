using System.Globalization;
using DuckbillLedger.Core;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public enum LedgerPurpose { Offline, Character }

internal static class LedgerSchema
{
    public const int Version = 1;
    public const int ApplicationId = 0x44424c44;
    public static string CharacterId(CharacterKey key) => key.ContentId.ToString("x16", CultureInfo.InvariantCulture);

    public static Guid Validate(SqliteConnection db, CharacterKey character, LedgerPurpose? purpose = null)
    {
        if (SqliteRuntime.Long(db, "PRAGMA application_id") != ApplicationId ||
            SqliteRuntime.Long(db, "PRAGMA user_version") != Version)
            throw new NotSupportedException("Unknown or newer ledger schema; the file was preserved.");
        using var command = SqliteRuntime.Command(db, "SELECT dataset,character_id,region,purpose FROM Metadata WHERE id=1");
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(1) != CharacterId(character) || reader.GetInt32(2) != (int)character.Region ||
            purpose is not null && reader.GetInt32(3) != (int)purpose)
            throw new InvalidDataException("Ledger character or data purpose does not match.");
        return Guid.Parse(reader.GetString(0));
    }

    public static Guid Initialize(SqliteConnection db, CharacterKey character, LedgerPurpose purpose, bool existed)
    {
        if (existed)
        {
            var existing = Validate(db, character, purpose);
            // Optional derived-data index only; the format-1 tables and old payloads stay valid.
            SqliteRuntime.Execute(db, CauseIndex);
            // Totals are only slower without this one. An old record that is not readable
            // JSON, or a full disk, must not stop the ledger from opening.
            try { SqliteRuntime.Execute(db, MoneyIndex); }
            catch (SqliteException error) when (error.SqliteErrorCode is 1 or 13) { }
            return existing;
        }
        if (SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master") != 0)
            throw new InvalidDataException("Existing non-ledger file was preserved.");
        using var transaction = new SqliteUnitOfWork(db);
        SqliteRuntime.Execute(db, Ddl);
        SqliteRuntime.Execute(db, CauseIndex + MoneyIndex);
        var dataset = Guid.NewGuid();
        SqliteRuntime.Execute(db, "INSERT INTO Metadata VALUES(1,$dataset,$character,$region,$purpose,$created,$revision)",
            ("$dataset", dataset.ToString("N")), ("$character", CharacterId(character)),
            ("$region", (int)character.Region), ("$purpose", (int)purpose), ("$created", DateTimeOffset.UtcNow.UtcTicks), ("$revision", Guid.NewGuid().ToString("N")));
        SqliteRuntime.Execute(db, $"PRAGMA application_id={ApplicationId}; PRAGMA user_version={Version};");
        transaction.Commit();
        return dataset;
    }

    // The source and the unit of the first value, in time order. Long totals read these
    // two values here instead of decoding every original again.
    private const string MoneyIndex = """

        CREATE INDEX IF NOT EXISTS ix_money ON Observations(observed,commit_id,
            json_extract(payload,'$.Flows[0].Cause'),json_type(payload,'$.Updates[0].Values[0].IsCurrency'));
        """;

    private const string CauseIndex = """
        CREATE INDEX IF NOT EXISTS ix_cause_parent ON Observations(json_extract(payload,'$.Flows[0].QuantityObservation'))
        WHERE source='character-causes/v1';
        CREATE INDEX IF NOT EXISTS ix_cause_log ON Observations(json_extract(payload,'$.Flows[0].CauseObservation'))
        WHERE source='character-causes/v1';
        CREATE INDEX IF NOT EXISTS ix_cause_log1 ON Observations(json_extract(payload,'$.Flows[1].CauseObservation'))
        WHERE source='character-causes/v1';
        CREATE INDEX IF NOT EXISTS ix_cause_log2 ON Observations(json_extract(payload,'$.Flows[2].CauseObservation'))
        WHERE source='character-causes/v1';
        CREATE INDEX IF NOT EXISTS ix_cause_log3 ON Observations(json_extract(payload,'$.Flows[3].CauseObservation'))
        WHERE source='character-causes/v1';
        CREATE INDEX IF NOT EXISTS ix_cause_window ON Observations(session,monotonic,commit_id)
        WHERE source IN('character-current-view/v1','character-keyitems-view/v1','character-armoury-view/v1','character-cause/log/v1');
        CREATE INDEX IF NOT EXISTS ix_cause_receipt0 ON Observations(json_extract(payload,'$.Flows[0].ReceiptId'))
        WHERE source='character-causes/v1';
        CREATE INDEX IF NOT EXISTS ix_cause_receipt1 ON Observations(json_extract(payload,'$.Flows[1].ReceiptId'))
        WHERE source='character-causes/v1';
        CREATE INDEX IF NOT EXISTS ix_cause_receipt2 ON Observations(json_extract(payload,'$.Flows[2].ReceiptId'))
        WHERE source='character-causes/v1';
        CREATE INDEX IF NOT EXISTS ix_cause_receipt3 ON Observations(json_extract(payload,'$.Flows[3].ReceiptId'))
        WHERE source='character-causes/v1';
        CREATE INDEX IF NOT EXISTS ix_history_confidence ON Observations(confidence,commit_id);
        CREATE INDEX IF NOT EXISTS ix_history_gap ON Observations(commit_id) WHERE has_gap=1;
        CREATE INDEX IF NOT EXISTS ix_decisions_domain ON Decisions(domain,commit_id);
        """;

    private const string Ddl = """
        CREATE TABLE Metadata(id INTEGER PRIMARY KEY CHECK(id=1),dataset TEXT NOT NULL,character_id TEXT NOT NULL,region INTEGER NOT NULL,purpose INTEGER NOT NULL,created INTEGER NOT NULL,revision TEXT NOT NULL) STRICT;
        CREATE TABLE Sessions(id TEXT PRIMARY KEY,started INTEGER NOT NULL,ended INTEGER,clean INTEGER NOT NULL CHECK(clean IN(0,1))) STRICT;
        CREATE TABLE Observations(
            commit_id INTEGER PRIMARY KEY AUTOINCREMENT,stable_id TEXT NOT NULL UNIQUE,
            session TEXT NOT NULL REFERENCES Sessions(id),source TEXT NOT NULL,sequence INTEGER NOT NULL,
            observed INTEGER NOT NULL,occurred INTEGER,monotonic INTEGER NOT NULL,
            kind TEXT NOT NULL,evidence TEXT NOT NULL,confidence INTEGER NOT NULL,
            has_gap INTEGER NOT NULL,quantity_count INTEGER NOT NULL,flow_count INTEGER NOT NULL,
            payload TEXT,hash TEXT NOT NULL,committed INTEGER NOT NULL) STRICT;
        CREATE INDEX ix_observed ON Observations(observed DESC,commit_id DESC);
        CREATE TABLE Domains(domain TEXT PRIMARY KEY,session TEXT NOT NULL,source TEXT NOT NULL,
            epoch INTEGER NOT NULL,sequence INTEGER NOT NULL,coverage INTEGER NOT NULL,reason TEXT NOT NULL,
            last_commit INTEGER NOT NULL,block_ticket INTEGER NOT NULL) STRICT;
        CREATE TABLE Holdings(domain TEXT NOT NULL REFERENCES Domains(domain),asset TEXT NOT NULL,item_id INTEGER NOT NULL,
            name TEXT NOT NULL,currency INTEGER NOT NULL,quantity INTEGER NOT NULL CHECK(quantity>=0),
            observed INTEGER NOT NULL,last_commit INTEGER NOT NULL,PRIMARY KEY(domain,asset)) STRICT;
        CREATE TABLE QuantityChanges(commit_id INTEGER NOT NULL REFERENCES Observations(commit_id),ordinal INTEGER NOT NULL,
            domain TEXT NOT NULL,asset TEXT NOT NULL,item_id INTEGER NOT NULL,before_qty INTEGER,after_qty INTEGER NOT NULL,
            applied INTEGER NOT NULL,decision TEXT NOT NULL,PRIMARY KEY(commit_id,ordinal)) STRICT;
        CREATE INDEX ix_quantity_item ON QuantityChanges(item_id,commit_id);
        CREATE INDEX ix_quantity_domain ON QuantityChanges(domain,commit_id);
        CREATE TABLE Flows(commit_id INTEGER NOT NULL REFERENCES Observations(commit_id),ordinal INTEGER NOT NULL,
            domain TEXT NOT NULL,asset TEXT NOT NULL,item_id INTEGER NOT NULL,name TEXT NOT NULL,currency INTEGER NOT NULL,
            kind INTEGER NOT NULL,quantity INTEGER NOT NULL CHECK(quantity>0),confidence INTEGER NOT NULL,
            verified INTEGER NOT NULL,evidence TEXT NOT NULL,outflow INTEGER NOT NULL,PRIMARY KEY(commit_id,ordinal)) STRICT;
        CREATE INDEX ix_flow_item ON Flows(item_id,commit_id);
        CREATE INDEX ix_flow_domain ON Flows(domain,commit_id);
        CREATE TABLE FlowReceipts(session TEXT NOT NULL,receipt TEXT NOT NULL,leg INTEGER NOT NULL,hash TEXT NOT NULL,
            PRIMARY KEY(session,receipt,leg)) STRICT;
        CREATE TABLE Decisions(commit_id INTEGER NOT NULL REFERENCES Observations(commit_id),ordinal INTEGER NOT NULL,
            domain TEXT NOT NULL,message TEXT NOT NULL,PRIMARY KEY(commit_id,ordinal)) STRICT;
        """;
}
