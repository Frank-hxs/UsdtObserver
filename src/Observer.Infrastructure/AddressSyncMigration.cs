using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion4(DbConnection c, int previousVersion)
    {
        if (previousVersion >= 4) return;
        if (previousVersion > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = c.DataSource + $".before-v4-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db" }.ToString());
            backup.Open(); c.BackupDatabase(backup);
        }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE AddressScopes(Id TEXT PRIMARY KEY,DataId TEXT NOT NULL REFERENCES CaptureStreams(Id),Address TEXT NOT NULL,StartBlock INTEGER NOT NULL,StartUtc INTEGER NOT NULL DEFAULT 0,CoveredUtc INTEGER NOT NULL DEFAULT 0,BoundaryHeight INTEGER NOT NULL DEFAULT -1,BoundaryHash TEXT NOT NULL DEFAULT '',LastSuccessUtc INTEGER NOT NULL DEFAULT 0,LastPageUtc INTEGER NOT NULL DEFAULT 0,State TEXT NOT NULL DEFAULT 'AwaitingCoverage',LastError TEXT NOT NULL DEFAULT '',NextAttemptUtc INTEGER NOT NULL DEFAULT 0,ConnectionStamp TEXT NOT NULL DEFAULT '',UNIQUE(DataId,Address));
            CREATE TABLE AddressBindings(WatchId TEXT PRIMARY KEY REFERENCES Monitors(Id),ScopeId TEXT NOT NULL REFERENCES AddressScopes(Id),StartUtc INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX ix_address_bindings ON AddressBindings(ScopeId,WatchId);
            CREATE TABLE AddressJobs(ScopeId TEXT PRIMARY KEY REFERENCES AddressScopes(Id),FromUtc INTEGER NOT NULL,ToUtc INTEGER NOT NULL,BoundaryHeight INTEGER NOT NULL,BoundaryHash TEXT NOT NULL,ConnectionStamp TEXT NOT NULL,Fingerprint TEXT,SeenJson TEXT NOT NULL DEFAULT '[]',PageCount INTEGER NOT NULL DEFAULT 0,RowCount INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE AddressStaging(ScopeId TEXT NOT NULL REFERENCES AddressScopes(Id),EventKey TEXT NOT NULL,Height INTEGER NOT NULL,BlockHash TEXT NOT NULL,TxHash TEXT NOT NULL,Ordinal INTEGER NOT NULL,Sender TEXT NOT NULL,Recipient TEXT NOT NULL,Amount TEXT NOT NULL,TimeUtc INTEGER NOT NULL,TxIndex INTEGER NOT NULL,PRIMARY KEY(ScopeId,EventKey));
            CREATE TABLE AddressWindows(Id INTEGER PRIMARY KEY AUTOINCREMENT,ScopeId TEXT NOT NULL,FromUtc INTEGER NOT NULL,ToUtc INTEGER NOT NULL,BoundaryHeight INTEGER NOT NULL,BoundaryHash TEXT NOT NULL,CompletedUtc INTEGER NOT NULL);
            CREATE INDEX ix_address_windows ON AddressWindows(ScopeId,Id DESC);
            ALTER TABLE NotificationHistory ADD COLUMN InvalidationReason TEXT NOT NULL DEFAULT '';
            PRAGMA user_version=4;
            """;
        cmd.ExecuteNonQuery(); tx.Commit();
    }
}
