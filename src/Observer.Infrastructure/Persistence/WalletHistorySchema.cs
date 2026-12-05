namespace Observer.Infrastructure;

internal static class WalletHistorySchema
{
    private static MySqlLegacyColumn Integer(string name, int key = 0) => new(name, "INTEGER", false, key, null);
    private static MySqlLegacyColumn Text(string name, int length, int key = 0) => new(name, "TEXT", false, key, length);

    internal static IReadOnlyList<MySqlTableDefinition> Tables { get; } = [
        new("WalletOutgoings", """
            CREATE TABLE WalletOutgoings(Id INTEGER PRIMARY KEY AUTOINCREMENT,OwnerAddress TEXT NOT NULL,
                Recipient TEXT NOT NULL,TxHash TEXT NOT NULL,LogIndex INTEGER NOT NULL,RawAmount TEXT NOT NULL,
                Height INTEGER NOT NULL,BlockHash TEXT NOT NULL,TimeUtc INTEGER NOT NULL)
            """, """
            CREATE TABLE WalletOutgoings(`Id` BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,OwnerAddress VARCHAR(34) NOT NULL,
                Recipient VARCHAR(34) NOT NULL,TxHash VARCHAR(64) NOT NULL,LogIndex BIGINT NOT NULL,RawAmount VARCHAR(78) NOT NULL,
                Height BIGINT NOT NULL,BlockHash VARCHAR(64) NOT NULL,TimeUtc BIGINT NOT NULL,
                UNIQUE KEY ux_outgoing_event(TxHash,LogIndex), KEY ix_outgoing_time(TimeUtc,Id))
                ENGINE=InnoDB DEFAULT CHARACTER SET=utf8mb4 COLLATE=utf8mb4_bin
            """,
            [Integer("Id", 1), Text("OwnerAddress", 34), Text("Recipient", 34), Text("TxHash", 64), Integer("LogIndex"),
             Text("RawAmount", 78), Integer("Height"), Text("BlockHash", 64), Integer("TimeUtc")],
            [new("ux_outgoing_event", ["TxHash","LogIndex"], true, false, "CREATE UNIQUE INDEX ux_outgoing_event ON WalletOutgoings(TxHash,LogIndex)"),
             new("ix_outgoing_time", ["TimeUtc","Id"], false, false, "CREATE INDEX ix_outgoing_time ON WalletOutgoings(TimeUtc,Id)")], [], []),
        new("WalletHistoryCursors", """
            CREATE TABLE WalletHistoryCursors(OwnerAddress TEXT NOT NULL PRIMARY KEY,FromUtc INTEGER NOT NULL,
                ToUtc INTEGER NOT NULL,Fingerprint TEXT NOT NULL,SourceStamp TEXT NOT NULL,Revision INTEGER NOT NULL)
            """, """
            CREATE TABLE WalletHistoryCursors(OwnerAddress VARCHAR(34) NOT NULL PRIMARY KEY,FromUtc BIGINT NOT NULL,
                ToUtc BIGINT NOT NULL,Fingerprint VARCHAR(4096) NOT NULL,SourceStamp VARCHAR(128) NOT NULL,Revision BIGINT NOT NULL)
                ENGINE=InnoDB DEFAULT CHARACTER SET=utf8mb4 COLLATE=utf8mb4_bin
            """,
            [Text("OwnerAddress", 34, 1), Integer("FromUtc"), Integer("ToUtc"), Text("Fingerprint", 4096), Text("SourceStamp", 128), Integer("Revision")], [], [], [])
    ];

    internal static MySqlTableDefinition Payments { get; } = new("DirectPayments", """
        CREATE TABLE DirectPayments(Id INTEGER PRIMARY KEY AUTOINCREMENT,RequestId TEXT NOT NULL,CreatedUtc INTEGER NOT NULL,
            OwnerAddress TEXT NOT NULL,Recipient TEXT NOT NULL,AmountSun INTEGER NOT NULL,FeeLimitSun INTEGER NOT NULL,
            TxHash TEXT NOT NULL,State INTEGER NOT NULL,Detail TEXT NOT NULL)
        """, """
        CREATE TABLE DirectPayments(`Id` BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,RequestId VARCHAR(32) NOT NULL,CreatedUtc BIGINT NOT NULL,
            OwnerAddress VARCHAR(34) NOT NULL,Recipient VARCHAR(34) NOT NULL,AmountSun BIGINT NOT NULL,FeeLimitSun BIGINT NOT NULL,
            TxHash VARCHAR(64) NOT NULL,State BIGINT NOT NULL,Detail VARCHAR(160) NOT NULL,
            UNIQUE KEY ux_direct_request(RequestId), UNIQUE KEY ux_direct_hash(TxHash))
            ENGINE=InnoDB DEFAULT CHARACTER SET=utf8mb4 COLLATE=utf8mb4_bin
        """, [Integer("Id", 1), Text("RequestId",32), Integer("CreatedUtc"), Text("OwnerAddress",34), Text("Recipient",34),
            Integer("AmountSun"), Integer("FeeLimitSun"), Text("TxHash",64), Integer("State"), Text("Detail",160)],
        [new("ux_direct_request",["RequestId"],true,false,"CREATE UNIQUE INDEX ux_direct_request ON DirectPayments(RequestId)"),
         new("ux_direct_hash",["TxHash"],true,false,"CREATE UNIQUE INDEX ux_direct_hash ON DirectPayments(TxHash)")], [], []);

}
