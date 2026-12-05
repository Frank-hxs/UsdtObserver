using System.Security.Authentication;
using System.Security.Cryptography;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>Explicit connection setup. Inspection never publishes profiles, registers stores, or executes DML.</summary>
public sealed class MySqlConnectionSetupService
{
    public string ActiveProfilePath { get; }
    public string PendingProfilePath => MySqlStorageConfiguration.PendingPathFor(ActiveProfilePath);

    public MySqlConnectionSetupService(string activeProfilePath) => ActiveProfilePath = Path.GetFullPath(activeProfilePath);

    public MySqlStorageOptions? ReadSavedOptions()
    {
        if (File.Exists(PendingProfilePath))
        {
            try { return MySqlStorageConfiguration.ReadOptions(PendingProfilePath); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or ArgumentException or IOException) { }
        }
        return File.Exists(ActiveProfilePath) ? MySqlStorageConfiguration.ReadOptions(ActiveProfilePath) : null;
    }

    public async Task<MySqlConnectionInspection> InspectAsync(MySqlConnectionRequest request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var credentials = MySqlStorageConfiguration.CaptureCredentials(request, ActiveProfilePath);
            return await Task.Run(() => InspectResolvedAsync(credentials, token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Failure(MySqlStorageConfiguration.SafeConfigurationError(ex)); }
    }

    public async Task<MySqlConnectionInspection> PrepareEmptyTargetsAsync(MySqlConnectionRequest request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var credentials = MySqlStorageConfiguration.CaptureCredentials(request, ActiveProfilePath);
            return await Task.Run(async () =>
            {
                var inspection = await InspectResolvedAsync(credentials, token).ConfigureAwait(false);
                if (!inspection.Connected || inspection.Targets.Any(target => target.Status is MySqlTargetStatus.Rejected or MySqlTargetStatus.PermissionDenied or MySqlTargetStatus.Unreachable))
                    return inspection;
                // All targets were inspected before the first CREATE. Compatible existing targets are left untouched.
                try
                {
                    foreach (var target in inspection.Targets)
                    {
                        token.ThrowIfCancellationRequested();
                        if (target.Role == RelationalStoreRole.WalletTopology) continue;
                        if (target.Status == MySqlTargetStatus.ManagedReady) continue;
                        if (target.Status == MySqlTargetStatus.Missing)
                        {
                            await using var server = MySqlStorageConfiguration.CreateInspectionConnection(credentials.Options, credentials.Password);
                            await server.OpenAsync(token).ConfigureAwait(false);
                            EnsureSupportedServer(server);
                            await using var create = server.CreateCommand();
                            create.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(target.Database) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
                            try { await create.ExecuteNonQueryAsync(token).ConfigureAwait(false); }
                            catch (MySqlException ex) when (ex.Number == 1007) { /* A concurrent creator is still checked by Initialize. */ }
                        }
                        await using var connection = MySqlStorageConfiguration.CreateInspectionConnection(credentials.Options, credentials.Password, target.Database);
                        await connection.OpenAsync(token).ConfigureAwait(false);
                        EnsureSupportedServer(connection);
                        MySqlSchema.Initialize(connection, target.Role, token);
                    }
                    await MySqlWalletTopology.PrepareAsync(credentials.Options,
                        database => MySqlStorageConfiguration.CreateInspectionConnection(credentials.Options, credentials.Password, database), token).ConfigureAwait(false);
                    return await InspectResolvedAsync(credentials, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    var latest = await InspectResolvedAsync(credentials, token).ConfigureAwait(false);
                    return latest with { CanUse = false, ErrorCode = ErrorCode(ex) == "PermissionDenied" ? "PermissionDenied" : "PreparationIncomplete" };
                }
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Failure(MySqlStorageConfiguration.SafeConfigurationError(ex)); }
    }

    public async Task<MySqlConfigurationSaveResult> SavePendingAsync(MySqlConnectionRequest request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var credentials = MySqlStorageConfiguration.CaptureCredentials(request, ActiveProfilePath);
            var inspection = await Task.Run(() => InspectResolvedAsync(credentials, token), token).ConfigureAwait(false);
            if (!inspection.Connected || !inspection.CanUse)
                return new(false, PendingProfilePath, inspection, inspection.ErrorCode.Length > 0 ? inspection.ErrorCode : "TargetsNotReady");
            using var lease = await MySqlStorageConfiguration.AcquireProfileLeaseAsync(ActiveProfilePath, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            MySqlStorageConfiguration.SavePendingBytes(PendingProfilePath, credentials.Options, credentials.Password, token);
            return new(true, PendingProfilePath, inspection);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var error = MySqlStorageConfiguration.SafeConfigurationError(ex);
            return new(false, PendingProfilePath, Failure(error), error);
        }
    }

    internal static async Task<MySqlConnectionInspection> InspectStoredProfileAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return await InspectBytesAsync(MySqlStorageConfiguration.ReadBytes(path), token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Failure(MySqlStorageConfiguration.SafeConfigurationError(ex)); }
    }

    internal static async Task<MySqlConnectionInspection> InspectBytesAsync(byte[] bytes, CancellationToken token)
    {
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        try
        {
            using var credentials = MySqlStorageConfiguration.DecodeCredentials(bytes);
            var result = await Task.Run(() => InspectResolvedAsync(credentials, token), token).ConfigureAwait(false);
            return result with { ProfileSha256 = hash };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Failure(MySqlStorageConfiguration.SafeConfigurationError(ex)) with { ProfileSha256 = hash }; }
    }

    private static async Task<MySqlConnectionInspection> InspectResolvedAsync(OwnedMySqlCredentials credentials, CancellationToken token)
    {
        var options = credentials.Options;
        var targets = MySqlWalletLayout.EnumerateTargets(options);
        var connected = false;
        try
        {
            await using var server = MySqlStorageConfiguration.CreateInspectionConnection(options, credentials.Password);
            await server.OpenAsync(token).ConfigureAwait(false);
            connected = true; EnsureSupportedServer(server);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var error = ErrorCode(ex);
            return new(connected, false, targets.Select(target => new MySqlTargetInspection(target.Role, target.Database, MySqlTargetStatus.Unreachable, error)).ToArray(), error);
        }
        List<MySqlTargetInspection> results = [];
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            if (target.Role == RelationalStoreRole.WalletTopology) continue;
            results.Add(await InspectTargetAsync(credentials, target.Role, target.Database, token).ConfigureAwait(false));
        }
        try
        {
            var topology = await MySqlWalletTopology.InspectAsync(options,
                database => MySqlStorageConfiguration.CreateInspectionConnection(options, credentials.Password, database), token).ConfigureAwait(false);
            if (options.WalletShardCount > 1 || topology.Exists && !topology.Ready)
                results.Add(new(RelationalStoreRole.WalletTopology, MySqlWalletLayout.GetTopologyDatabase(options),
                    topology.Ready ? MySqlTargetStatus.ManagedReady : topology.Status, topology.ErrorCode.Length > 0 ? topology.ErrorCode : "Ready"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var error = ErrorCode(exception);
            results.Add(new(RelationalStoreRole.WalletTopology, MySqlWalletLayout.GetTopologyDatabase(options),
                exception is InvalidDataException ? MySqlTargetStatus.Rejected : error == "PermissionDenied" ? MySqlTargetStatus.PermissionDenied : MySqlTargetStatus.Unreachable,
                exception is InvalidDataException ? "WalletTopologyRejected" : error));
        }
        var ready = results.All(target => target.Status == MySqlTargetStatus.ManagedReady);
        return new(true, ready, results, ready ? "" : results.Any(target => target.Status == MySqlTargetStatus.PermissionDenied) ? "PermissionDenied" : "TargetsNotReady");
    }

    private static async Task<MySqlTargetInspection> InspectTargetAsync(OwnedMySqlCredentials credentials, RelationalStoreRole role, string database, CancellationToken token)
    {
        try
        {
            await using var connection = MySqlStorageConfiguration.CreateInspectionConnection(credentials.Options, credentials.Password, database);
            await connection.OpenAsync(token).ConfigureAwait(false);
            EnsureSupportedServer(connection);
            List<string> tables = [];
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT TABLE_NAME FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE()";
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false)) tables.Add(reader.GetString(0));
            }
            if (tables.Count == 0) return new(role, database, MySqlTargetStatus.Empty, "EmptyTarget");
            if (!tables.Contains(MySqlSchema.MetadataTable, StringComparer.OrdinalIgnoreCase)) return new(role, database, MySqlTargetStatus.Rejected, "ForeignTables");
            MySqlSchema.VerifyManagedStructure(connection, role, token);
            await VerifyCrudWithExplainAsync(connection, role, token).ConfigureAwait(false);
            return new(role, database, MySqlTargetStatus.ManagedReady, "Ready");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (MySqlException ex) when (ex.Number == 1049) { return new(role, database, MySqlTargetStatus.Missing, "MissingDatabase"); }
        catch (Exception ex)
        {
            var error = ErrorCode(ex);
            return new(role, database, error == "PermissionDenied" ? MySqlTargetStatus.PermissionDenied :
                ex is InvalidDataException ? MySqlTargetStatus.Rejected : MySqlTargetStatus.Unreachable, error);
        }
    }

    private static async Task VerifyCrudWithExplainAsync(MySqlConnection connection, RelationalStoreRole role, CancellationToken token)
    {
        List<string> statements = [];
        foreach (var table in MySqlSchema.GetLegacyTables(role))
        {
            var name = MySqlSchema.Quote(table.Name);
            var columns = string.Join(',', table.Columns.Select(column => MySqlSchema.Quote(column.Name)));
            var assignments = string.Join(',', table.Columns.Select(column => MySqlSchema.Quote(column.Name) + "=" + MySqlSchema.Quote(column.Name)));
            statements.Add($"EXPLAIN INSERT INTO {name} ({columns}) SELECT {columns} FROM {name} WHERE 0");
            statements.Add($"EXPLAIN UPDATE {name} SET {assignments} WHERE 0");
            statements.Add($"EXPLAIN DELETE FROM {name} WHERE 0");
        }
        // EXPLAIN (never EXPLAIN ANALYZE) checks the explained statement's privileges without executing its DML.
        await using var command = connection.CreateCommand(); command.CommandText = string.Join(';', statements);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        do { while (await reader.ReadAsync(token).ConfigureAwait(false)) { } }
        while (await reader.NextResultAsync(token).ConfigureAwait(false));
    }

    private static MySqlConnectionInspection Failure(string code) => new(false, false, [], code);
    internal static bool IsSupportedServerVersion(string version)
    {
        if (version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)) return false;
        var numeric = version.Split('-', 2)[0];
        return Version.TryParse(numeric, out var parsed) && parsed >= new Version(8, 0, 16);
    }
    private static void EnsureSupportedServer(MySqlConnection connection)
    { if (!IsSupportedServerVersion(connection.ServerVersion)) throw new UnsupportedMySqlServerException(); }
    private sealed class UnsupportedMySqlServerException : Exception { }
    private static string ErrorCode(Exception error) => error switch
    {
        UnsupportedMySqlServerException => "UnsupportedServer",
        MySqlException { Number: 1045 } => "AuthenticationFailed",
        MySqlException { Number: 1044 or 1142 or 1143 or 1227 } => "PermissionDenied",
        MySqlException => "ConnectionFailed",
        AuthenticationException => "TlsFailed",
        InvalidDataException => "SchemaRejected",
        _ => "InspectionFailed"
    };
}
