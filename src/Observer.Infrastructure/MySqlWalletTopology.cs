using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record MySqlWalletTopologyInspection(bool Exists, bool Ready, string ErrorCode, MySqlTargetStatus Status);

/// <summary>Server-owned immutable wallet layout. Factories return unopened connections and never publish credentials.</summary>
public static class MySqlWalletTopology
{
    private const string HeaderTable = "WalletTopology";
    private const string MemberTable = "WalletShardMembers";
    private const string HeaderDefinition = "`Singleton` BIGINT NOT NULL PRIMARY KEY,`FormatVersion` BIGINT NOT NULL,`TopologyId` CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,`ShardCount` BIGINT NOT NULL,`RoutingVersion` VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,`CatalogBase` VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,`VaultBase` VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,`Ready` BIGINT NOT NULL";
    private const string MemberDefinition = "`ShardIndex` BIGINT NOT NULL PRIMARY KEY,`CatalogDatabase` VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,`VaultDatabase` VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,`CatalogInstanceId` CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,`VaultInstanceId` CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,UNIQUE KEY `ux_catalog` (`CatalogDatabase`),UNIQUE KEY `ux_vault` (`VaultDatabase`)";
    private sealed record Header(string Identity, int Count, bool Ready);
    private sealed record Marker(int Count, string Identity);
    private sealed record Member(int Index, string Catalog, string Vault, string CatalogIdentity, string VaultIdentity);

    public static async Task<MySqlWalletTopologyInspection> InspectAsync(MySqlStorageOptions options,
        Func<string, MySqlConnection> connectionFactory, CancellationToken token = default)
    {
        MySqlWalletLayout.Validate(options);
        var marker = await ReadMarkerAsync(options, connectionFactory, token).ConfigureAwait(false);
        if (marker != null && marker.Count != options.WalletShardCount)
            throw new InvalidDataException("已建立的钱包分库数量不能直接修改");
        // A legacy restricted account need not have permission to a new database that does not exist yet.
        if (options.WalletShardCount == 1) return new(marker != null, true, "", MySqlTargetStatus.ManagedReady);
        var topology = MySqlWalletLayout.GetTopologyDatabase(options);
        await using var connection = connectionFactory(topology);
        try { await connection.OpenAsync(token).ConfigureAwait(false); }
        catch (MySqlException exception) when (exception.Number == 1049)
        { if (marker != null) throw Rejected(); return new(false, false, "WalletTopologyMissing", MySqlTargetStatus.Missing); }
        var header = await ReadHeaderAsync(connection, options, allowIncomplete: true, token).ConfigureAwait(false);
        if (header == null) { if (marker != null) throw Rejected(); return new(true, false, "WalletTopologyIncomplete", MySqlTargetStatus.Empty); }
        if (marker != null && (marker.Identity != header.Identity || !header.Ready)) throw Rejected();
        var members = await ReadMembersAsync(connection, header.Ready, token).ConfigureAwait(false);
        await VerifyMembersAsync(options, members, connectionFactory, requireComplete: header.Ready, token).ConfigureAwait(false);
        var ready = header.Ready && marker != null;
        return new(true, ready, ready ? "" : "WalletTopologyIncomplete", ready ? MySqlTargetStatus.ManagedReady : MySqlTargetStatus.Empty);
    }

    public static async Task VerifyAsync(MySqlStorageOptions options, Func<string, MySqlConnection> connectionFactory, CancellationToken token = default)
    {
        var inspection = await InspectAsync(options, connectionFactory, token).ConfigureAwait(false);
        if (!inspection.Ready) throw new InvalidDataException("钱包分库尚未准备完成");
    }

    public static Task VerifyRuntimeAsync(string baseVaultPath, CancellationToken token = default)
    {
        if (!WalletShardRegistry.TryGetByVault(baseVaultPath, out var registration) || !StorageRegistry.TryGet(baseVaultPath, out var target))
            return Task.CompletedTask;
        return VerifyAsync(registration.Options, database =>
        {
            var builder = new MySqlConnectionStringBuilder(target.ConnectionString) { Database = database, Pooling = false };
            return new(builder.ConnectionString);
        }, token);
    }

    /// <summary>Only explicit GUI preparation calls this method. No application startup or runtime read creates schemas.</summary>
    public static async Task PrepareAsync(MySqlStorageOptions options, Func<string, MySqlConnection> connectionFactory, CancellationToken token = default)
    {
        MySqlWalletLayout.Validate(options);
        var inspection = await InspectAsync(options, connectionFactory, token).ConfigureAwait(false);
        if (options.WalletShardCount == 1 || inspection.Ready) return;
        // This is the same lease used by the original single-wallet writer, so an active legacy worker prevents activation.
        await using var source = connectionFactory(options.VaultDatabase);
        await source.OpenAsync(token).ConfigureAwait(false);
        var leaseName = "observer:vault:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.Database)))[..40];
        await using var lease = source.CreateCommand();
        lease.CommandText = "SELECT GET_LOCK(@name,0)"; lease.Parameters.AddWithValue("@name", leaseName);
        if (Convert.ToInt64(await lease.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) != 1)
            throw new InvalidOperationException("请先停止钱包生成再建立分库布局");
        try
        {
            var identities = new List<Member>();
            for (var index = 0; index < options.WalletShardCount; index++)
            {
                var catalog = MySqlWalletLayout.GetCatalogDatabase(options, index);
                var vault = MySqlWalletLayout.GetVaultDatabase(options, index);
                identities.Add(new(index, catalog, vault,
                    await ReadIdentityAsync(catalog, RelationalStoreRole.Catalog, connectionFactory, token).ConfigureAwait(false),
                    await ReadIdentityAsync(vault, RelationalStoreRole.PlainVault, connectionFactory, token).ConfigureAwait(false)));
            }
            var database = MySqlWalletLayout.GetTopologyDatabase(options);
            await using (var server = connectionFactory(""))
            {
                await server.OpenAsync(token).ConfigureAwait(false);
                await using var create = server.CreateCommand();
                create.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(database) + " CHARACTER SET ascii COLLATE ascii_bin";
                try { await create.ExecuteNonQueryAsync(token).ConfigureAwait(false); }
                catch (MySqlException exception) when (exception.Number == 1007) { }
            }
            await using var connection = connectionFactory(database);
            await connection.OpenAsync(token).ConfigureAwait(false);
            var header = await ReadHeaderAsync(connection, options, allowIncomplete: true, token).ConfigureAwait(false);
            if (header == null)
            {
                await using var create = connection.CreateCommand();
                // CREATE ... SELECT publishes the root table and identity row together, avoiding an unidentifiable empty root after a crash.
                create.CommandText = "CREATE TABLE `WalletTopology` (" + HeaderDefinition + ") ENGINE=InnoDB AS SELECT 1 AS Singleton,1 AS FormatVersion,@id AS TopologyId,@count AS ShardCount,@route AS RoutingVersion,@catalog AS CatalogBase,@vault AS VaultBase,0 AS Ready";
                create.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("N")); create.Parameters.AddWithValue("@count", options.WalletShardCount);
                create.Parameters.AddWithValue("@route", MySqlWalletLayout.RoutingVersion); create.Parameters.AddWithValue("@catalog", options.CatalogDatabase); create.Parameters.AddWithValue("@vault", options.VaultDatabase);
                await create.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                header = await ReadHeaderAsync(connection, options, allowIncomplete: false, token).ConfigureAwait(false);
            }
            var existing = await ReadMembersAsync(connection, requireTable: header?.Ready == true, token).ConfigureAwait(false);
            foreach (var row in existing)
                if (row.Index < 0 || row.Index >= identities.Count || row != identities[row.Index]) throw new InvalidDataException("钱包分库成员身份不匹配");
            if (!await HasMemberTableAsync(connection, token).ConfigureAwait(false))
            {
                await using var create = connection.CreateCommand(); create.CommandText = "CREATE TABLE `WalletShardMembers` (" + MemberDefinition + ") ENGINE=InnoDB";
                await create.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            foreach (var row in identities.Where(row => existing.All(saved => saved.Index != row.Index)))
            {
                await using var insert = connection.CreateCommand(); insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO WalletShardMembers(ShardIndex,CatalogDatabase,VaultDatabase,CatalogInstanceId,VaultInstanceId) VALUES(@index,@catalog,@vault,@catalogId,@vaultId)";
                insert.Parameters.AddWithValue("@index", row.Index); insert.Parameters.AddWithValue("@catalog", row.Catalog); insert.Parameters.AddWithValue("@vault", row.Vault);
                insert.Parameters.AddWithValue("@catalogId", row.CatalogIdentity); insert.Parameters.AddWithValue("@vaultId", row.VaultIdentity);
                await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            await using (var ready = connection.CreateCommand())
            {
                ready.Transaction = transaction; ready.CommandText = "UPDATE WalletTopology SET Ready=1 WHERE Singleton=1 AND ShardCount=@count AND RoutingVersion=@route";
                ready.Parameters.AddWithValue("@count", options.WalletShardCount); ready.Parameters.AddWithValue("@route", MySqlWalletLayout.RoutingVersion);
                await ready.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            await using (var verifyLease = source.CreateCommand())
            {
                verifyLease.CommandText = "SELECT IS_USED_LOCK(@name)=CONNECTION_ID()"; verifyLease.Parameters.AddWithValue("@name", leaseName);
                if (Convert.ToInt64(await verifyLease.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) != 1) throw new InvalidOperationException("钱包分库准备租约已失效");
            }
            await transaction.CommitAsync(token).ConfigureAwait(false);
            await PublishMarkerAsync(source, options.WalletShardCount, header!.Identity, token).ConfigureAwait(false);
        }
        finally
        {
            lease.CommandText = "SELECT RELEASE_LOCK(@name)";
            try { await lease.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false); } catch (MySqlException) { }
        }
    }

    private static async Task<Header?> ReadHeaderAsync(MySqlConnection connection, MySqlStorageOptions options, bool allowIncomplete, CancellationToken token)
    {
        var tables = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT TABLE_NAME,TABLE_TYPE,ENGINE FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE()";
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (reader.GetString(1) != "BASE TABLE" || reader.IsDBNull(2) || reader.GetString(2) != "InnoDB") throw Rejected();
                tables.Add(reader.GetString(0));
            }
        }
        if (tables.Count == 0 && allowIncomplete) return null;
        if (!tables.Contains(HeaderTable, StringComparer.OrdinalIgnoreCase) ||
            tables.Any(name => !name.Equals(HeaderTable, StringComparison.OrdinalIgnoreCase) && !name.Equals(MemberTable, StringComparison.OrdinalIgnoreCase))) throw Rejected();
        await VerifyColumnsAsync(connection, HeaderTable,
            [("Singleton", "bigint", null), ("FormatVersion", "bigint", null), ("TopologyId", "char", 32), ("ShardCount", "bigint", null),
             ("RoutingVersion", "varchar", 32), ("CatalogBase", "varchar", 64), ("VaultBase", "varchar", 64), ("Ready", "bigint", null)], token).ConfigureAwait(false);
        await VerifyIndexesAsync(connection, HeaderTable, ["PRIMARY:0:Singleton"], token).ConfigureAwait(false);
        await using var read = connection.CreateCommand(); read.CommandText = "SELECT Singleton,FormatVersion,TopologyId,ShardCount,RoutingVersion,CatalogBase,VaultBase,Ready FROM WalletTopology";
        await using var rows = await read.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await rows.ReadAsync(token).ConfigureAwait(false) || rows.GetInt64(0) != 1 || rows.GetInt64(1) != 1 ||
            !Guid.TryParseExact(rows.GetString(2), "N", out var groupId) || groupId == Guid.Empty || rows.GetInt64(7) is < 0 or > 1) throw Rejected();
        if (rows.GetInt64(3) != options.WalletShardCount || rows.GetString(4) != MySqlWalletLayout.RoutingVersion ||
            rows.GetString(5) != options.CatalogDatabase || rows.GetString(6) != options.VaultDatabase)
            throw new InvalidDataException("已建立的钱包分库数量、路由规则或库名不能直接修改");
        var header = new Header(rows.GetString(2), checked((int)rows.GetInt64(3)), rows.GetInt64(7) == 1);
        if (await rows.ReadAsync(token).ConfigureAwait(false)) throw Rejected();
        return header;
    }

    private static async Task<bool> HasMemberTableAsync(MySqlConnection connection, CancellationToken token)
    {
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='WalletShardMembers'";
        return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<IReadOnlyList<Member>> ReadMembersAsync(MySqlConnection connection, bool requireTable, CancellationToken token)
    {
        if (!await HasMemberTableAsync(connection, token).ConfigureAwait(false))
        { if (requireTable) throw Rejected(); return Array.Empty<Member>(); }
        await VerifyColumnsAsync(connection, MemberTable,
            [("ShardIndex", "bigint", null), ("CatalogDatabase", "varchar", 64), ("VaultDatabase", "varchar", 64), ("CatalogInstanceId", "char", 32), ("VaultInstanceId", "char", 32)], token).ConfigureAwait(false);
        await VerifyIndexesAsync(connection, MemberTable, ["PRIMARY:0:ShardIndex", "ux_catalog:0:CatalogDatabase", "ux_vault:0:VaultDatabase"], token).ConfigureAwait(false);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT ShardIndex,CatalogDatabase,VaultDatabase,CatalogInstanceId,VaultInstanceId FROM WalletShardMembers ORDER BY ShardIndex";
        await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false); var result = new List<Member>();
        while (await rows.ReadAsync(token).ConfigureAwait(false))
        {
            var index = rows.GetInt64(0); if (index is < 0 or >= 64) throw Rejected();
            result.Add(new((int)index, rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4)));
        }
        return result;
    }

    private static async Task VerifyMembersAsync(MySqlStorageOptions options, IReadOnlyList<Member> members, Func<string, MySqlConnection> factory, bool requireComplete, CancellationToken token)
    {
        if ((requireComplete && members.Count != options.WalletShardCount) || members.Count > options.WalletShardCount) throw Rejected();
        foreach (var row in members)
        {
            if (row.Index >= options.WalletShardCount || row.Catalog != MySqlWalletLayout.GetCatalogDatabase(options, row.Index) || row.Vault != MySqlWalletLayout.GetVaultDatabase(options, row.Index)) throw Rejected();
            if (row.CatalogIdentity != await ReadIdentityAsync(row.Catalog, RelationalStoreRole.Catalog, factory, token).ConfigureAwait(false) ||
                row.VaultIdentity != await ReadIdentityAsync(row.Vault, RelationalStoreRole.PlainVault, factory, token).ConfigureAwait(false))
                throw new InvalidDataException("钱包分库身份已改变，已拒绝使用不完整的布局");
        }
    }

    private static async Task<string> ReadIdentityAsync(string database, RelationalStoreRole role, Func<string, MySqlConnection> factory, CancellationToken token)
    {
        await using var connection = factory(database); await connection.OpenAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!MySqlSchema.IsManaged(connection, role)) throw Rejected();
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT InstanceId FROM ObserverStorageMetadata WHERE Singleton=1";
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) as string ?? throw Rejected();
    }

    private static async Task<Marker?> ReadMarkerAsync(MySqlStorageOptions options, Func<string, MySqlConnection> factory, CancellationToken token)
    {
        await using var connection = factory(options.VaultDatabase);
        try { await connection.OpenAsync(token).ConfigureAwait(false); }
        catch (MySqlException exception) when (exception.Number == 1049) { return null; }
        return await ReadMarkerAsync(connection, token).ConfigureAwait(false);
    }

    private static async Task<Marker?> ReadMarkerAsync(MySqlConnection connection, CancellationToken token)
    {
        if (!await HasMarkerColumnsAsync(connection, token).ConfigureAwait(false)) return null;
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT WalletShardCount,WalletTopologyId FROM ObserverStorageMetadata WHERE Singleton=1";
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) throw Rejected();
        if (reader.IsDBNull(0) && reader.IsDBNull(1)) return null;
        if (reader.IsDBNull(0) || reader.IsDBNull(1)) throw Rejected();
        var count = reader.GetInt64(0); var identity = reader.GetString(1);
        if (count is < 2 or > 64 || !MySqlWalletLayout.AllowedShardCounts.Contains((int)count) ||
            !Guid.TryParseExact(identity, "N", out var id) || id == Guid.Empty || id.ToString("N") != identity) throw Rejected();
        return new((int)count, identity);
    }

    private static async Task<bool> HasMarkerColumnsAsync(MySqlConnection connection, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COLUMN_NAME,DATA_TYPE,IS_NULLABLE,CHARACTER_MAXIMUM_LENGTH,COLLATION_NAME,EXTRA FROM information_schema.columns WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='ObserverStorageMetadata' AND COLUMN_NAME IN ('WalletShardCount','WalletTopologyId') ORDER BY COLUMN_NAME";
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return false;
        if (reader.GetString(0) != "WalletShardCount" || reader.GetString(1) != "bigint" || reader.GetString(2) != "YES" || reader.GetString(5) != "") throw Rejected();
        if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.GetString(0) != "WalletTopologyId" || reader.GetString(1) != "char" ||
            reader.GetString(2) != "YES" || reader.GetInt64(3) != 32 || reader.GetString(4) != "ascii_bin" || reader.GetString(5) != "") throw Rejected();
        if (await reader.ReadAsync(token).ConfigureAwait(false)) throw Rejected();
        return true;
    }

    private static async Task PublishMarkerAsync(MySqlConnection connection, int count, string identity, CancellationToken token)
    {
        if (!await HasMarkerColumnsAsync(connection, token).ConfigureAwait(false))
        {
            await using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE ObserverStorageMetadata ADD COLUMN WalletShardCount BIGINT NULL, ADD COLUMN WalletTopologyId CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NULL";
            await alter.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        var existing = await ReadMarkerAsync(connection, token).ConfigureAwait(false);
        if (existing != null)
        { if (existing.Count != count || existing.Identity != identity) throw Rejected(); return; }
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE ObserverStorageMetadata SET WalletShardCount=@count,WalletTopologyId=@id WHERE Singleton=1 AND WalletShardCount IS NULL AND WalletTopologyId IS NULL";
        command.Parameters.AddWithValue("@count", count); command.Parameters.AddWithValue("@id", identity);
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw Rejected();
    }

    private static async Task VerifyColumnsAsync(MySqlConnection connection, string table, (string Name, string Type, int? Length)[] expected, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COLUMN_NAME,DATA_TYPE,IS_NULLABLE,CHARACTER_MAXIMUM_LENGTH,COLLATION_NAME,EXTRA FROM information_schema.columns WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@table ORDER BY ORDINAL_POSITION";
        command.Parameters.AddWithValue("@table", table); await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        foreach (var column in expected)
        {
            if (!await rows.ReadAsync(token).ConfigureAwait(false) || rows.GetString(0) != column.Name || rows.GetString(1) != column.Type ||
                rows.GetString(2) != "NO" || rows.GetString(5) != "" || column.Length.HasValue && (rows.GetInt64(3) != column.Length || rows.GetString(4) != "ascii_bin")) throw Rejected();
        }
        if (await rows.ReadAsync(token).ConfigureAwait(false)) throw Rejected();
    }

    private static async Task VerifyIndexesAsync(MySqlConnection connection, string table, string[] expected, CancellationToken token)
    {
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT INDEX_NAME,NON_UNIQUE,COLUMN_NAME FROM information_schema.statistics WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@table ORDER BY INDEX_NAME,SEQ_IN_INDEX";
        command.Parameters.AddWithValue("@table", table); await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false); var actual = new List<string>();
        while (await rows.ReadAsync(token).ConfigureAwait(false)) actual.Add(rows.GetString(0) + ":" + rows.GetInt64(1).ToString(CultureInfo.InvariantCulture) + ":" + rows.GetString(2));
        if (!actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal)) throw Rejected();
    }

    private static InvalidDataException Rejected() => new("钱包分库拓扑结构或身份不兼容，已拒绝采用或覆盖");
}
