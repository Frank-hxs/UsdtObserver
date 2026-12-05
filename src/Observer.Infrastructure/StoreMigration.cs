using System.Data.Common;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion2(DbConnection connection, int previousVersion)
    {
        if (previousVersion >= 2) return;
        // OnlineBackup runs before any schema change, including on an existing v1 database.
        if (previousVersion == 1)
        {
            var backupPath = connection.DataSource + $".before-v2-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db";
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath }.ToString());
            backup.Open(); connection.BackupDatabase(backup);
        }
        using var transaction = connection.BeginTransaction();
        using var cmd = connection.CreateCommand(); cmd.Transaction = transaction;
        cmd.CommandText = """
            ALTER TABLE Events ADD COLUMN TxIndex INTEGER NOT NULL DEFAULT -1;
            CREATE TABLE ScannedBlocks(MonitorId TEXT NOT NULL REFERENCES Monitors(Id),Height INTEGER NOT NULL,Hash TEXT NOT NULL,ParentHash TEXT NOT NULL,TimeUtc INTEGER NOT NULL,AnchorUtc INTEGER NOT NULL,PRIMARY KEY(MonitorId,Height));
            INSERT INTO ScannedBlocks SELECT Id,Height,Hash,'',TimeUtc,AnchorUtc FROM Monitors WHERE Height>=0;
            CREATE TABLE OrphanedEvents(ArchiveId INTEGER PRIMARY KEY,ReorgId INTEGER NOT NULL,OriginalId INTEGER NOT NULL,EventKey TEXT NOT NULL,MonitorId TEXT NOT NULL,Height INTEGER NOT NULL,BlockHash TEXT NOT NULL,TxHash TEXT NOT NULL,Ordinal INTEGER NOT NULL,Sender TEXT NOT NULL,Recipient TEXT NOT NULL,Amount TEXT NOT NULL,TimeUtc INTEGER NOT NULL,TxIndex INTEGER NOT NULL);
            CREATE INDEX ix_orphan_monitor ON OrphanedEvents(MonitorId,ReorgId);
            CREATE TABLE NotificationHistory(Id INTEGER PRIMARY KEY AUTOINCREMENT,MonitorId TEXT NOT NULL REFERENCES Monitors(Id),Kind TEXT NOT NULL,AnchorUtc INTEGER NOT NULL,DeadlineUtc INTEGER NOT NULL,CoveredHeight INTEGER NOT NULL,Message TEXT NOT NULL,State TEXT NOT NULL,CreatedUtc INTEGER NOT NULL);
            CREATE UNIQUE INDEX ux_notice_active ON NotificationHistory(MonitorId,Kind,AnchorUtc,DeadlineUtc) WHERE State='Active';
            CREATE TABLE RiskEvidence(Id INTEGER PRIMARY KEY AUTOINCREMENT,MonitorId TEXT NOT NULL REFERENCES Monitors(Id),ReferenceAddress TEXT NOT NULL,ObservedAddress TEXT NOT NULL,RuleVersion TEXT NOT NULL,SuffixLength INTEGER NOT NULL,Level TEXT NOT NULL,Explanation TEXT NOT NULL,EvidenceJson TEXT NOT NULL,CoveredHeight INTEGER NOT NULL,State TEXT NOT NULL,UpdatedUtc INTEGER NOT NULL);
            CREATE UNIQUE INDEX ux_risk_active ON RiskEvidence(MonitorId,ReferenceAddress,ObservedAddress,RuleVersion) WHERE State='Active';
            CREATE INDEX ix_risk_page ON RiskEvidence(State,Id DESC);
            CREATE TABLE AnalysisStatus(MonitorId TEXT PRIMARY KEY,Height INTEGER NOT NULL,Hash TEXT NOT NULL,State TEXT NOT NULL,Detail TEXT NOT NULL);
            INSERT OR IGNORE INTO Settings VALUES('CanonicalRevision','0');
            PRAGMA user_version=2;
            """;
        cmd.ExecuteNonQuery(); transaction.Commit();
    }

    private static void VerifyDuplicate(DbConnection c, DbTransaction tx, Transfer e, string amount)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM Events WHERE EventKey=$k AND MonitorId=$m AND Height=$h AND BlockHash=$b AND TxHash=$tx AND Ordinal=$i AND Sender=$s AND Recipient=$r AND Amount=$a AND TimeUtc=$t AND TxIndex=$o";
        object[] values = [e.Key, e.MonitorId, e.Height, e.BlockHash, e.TxHash, e.Ordinal, e.From, e.To, amount, e.TimeUtc, e.TxIndex];
        var names = new[] { "$k", "$m", "$h", "$b", "$tx", "$i", "$s", "$r", "$a", "$t", "$o" };
        for (var i = 0; i < names.Length; i++) cmd.Parameters.AddWithValue(names[i], values[i]);
        if ((long)cmd.ExecuteScalar()! != 1) throw new InvalidDataException("事件唯一标识发生内容冲突，整批回滚");
    }
}
