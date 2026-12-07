using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.MySqlAdmin;

/// <summary>Imports recognized local databases into fresh schemas. Does not publish a live connection profile.</summary>
internal static class LocalSqliteImport
{
    private sealed record Source(string Path, string Kind, RelationalStoreRole? Role = null);
    private sealed record ImportJob(Source Source, string Snapshot, string Database);

    public static async Task<int> RunAsync(string programDirectory, string sourcePath, string mode)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (mode is not ("plan" or "apply")) return 2;

        try
        {
            var candidates = FindSources(Path.GetFullPath(sourcePath)).Select(Inspect).ToArray();
            if (candidates.Length == 0)
                return Fail("所选路径下没有 SQLite 数据库文件。请用 -Source 指定旧程序的 data 文件夹、备份文件夹或具体 .db 文件。");

            Console.WriteLine("本地库检查");
            foreach (var candidate in candidates)
                Console.WriteLine($"  {candidate.Kind}　{candidate.Path}");

            var config = new ApplicationPaths(programDirectory).MySqlConfigurationPath;
            if (mode == "plan")
            {
                if (File.Exists(config))
                {
                    try
                    {
                        var options = MySqlStorageConfiguration.ReadOptions(config);
                        Console.WriteLine($"MySQL 目标实例　{options.Server}:{options.Port}");
                    }
                    catch (Exception)
                    {
                        Console.WriteLine("当前 MySQL 配置无法读取。执行前请在软件中核对连接。");
                    }
                }
                Console.WriteLine("本次仅检查文件。确认来源后，加 -Apply 写入同一 MySQL 实例的新库。");
                return 0;
            }

            var sources = candidates.Where(source => source.Role.HasValue || source.Kind == "代付历史凭据").ToArray();
            if (sources.Length == 0) return Fail("当前来源里没有可迁的数据。请查看上面识别的文件类型。");
            if (sources.GroupBy(source => source.Kind, StringComparer.Ordinal).Any(group => group.Count() > 1))
                return Fail("同一类型有多份文件。请用 -Source 指定一个备份文件夹或具体 .db 文件。");

            using var applicationGate = new Mutex(false, @"Local\UsdtObserver.Desktop", out var appWasClosed);
            if (!appWasClosed || IsRunning("Observer.Desktop") || IsRunning("Observer.WalletWorker"))
                return Fail("请先退出服务器上的澄镜和钱包生成后台，再执行迁移。");
            if (!File.Exists(config))
                return Fail("找不到当前程序的 config\\mysql-storage.json。请在软件界面保存 MySQL 连接后退出，再运行脚本。");

            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; cancellation.Cancel(); };
            Console.CancelKeyPress += cancel;
            var scratch = Directory.CreateTempSubdirectory("observer-local-db-migration-");
            try
            {
                var result = await ApplyAsync(sources, scratch.FullName, config, cancellation.Token).ConfigureAwait(false);
                if (candidates.Length > sources.Length)
                    Console.WriteLine("检查结果中标为保留或未识别的文件未导入。");
                return result;
            }
            finally
            {
                Console.CancelKeyPress -= cancel;
                try { scratch.Delete(recursive: true); }
                catch (IOException) { Console.Error.WriteLine($"临时快照目录请在核对后处理　{scratch.FullName}"); }
                catch (UnauthorizedAccessException) { Console.Error.WriteLine($"临时快照目录请在核对后处理　{scratch.FullName}"); }
            }
        }
        catch (OperationCanceledException)
        {
            return Fail("迁移已取消。已创建的新库请核对后处理，原 SQLite 文件仍可使用。");
        }
        catch (MySqlException exception)
        {
            return Fail($"MySQL 操作失败，错误号 {exception.Number}，SQLSTATE {exception.SqlState ?? "未提供"}。请核对连接及新建数据库权限。");
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return Fail("当前 Windows 用户无法解开软件的 MySQL 配置。请用保存该配置的服务器账号运行。");
        }
        catch (SqliteException exception)
        {
            return Fail($"SQLite 读取失败，错误号 {exception.SqliteErrorCode}。请确认来源是完整的数据库或有效快照。");
        }
        catch (InvalidDataException exception)
        {
            return Fail(exception.Message);
        }
        catch (Exception exception)
        {
            return Fail($"迁移未完成（{exception.GetType().Name}）。请核对路径、磁盘空间和软件配置。");
        }
    }

    private static async Task<int> ApplyAsync(Source[] sources, string scratch, string config, CancellationToken token)
    {
        var monitor = Path.Combine(scratch, "connection-monitor");
        var options = MySqlStorageConfiguration.Load(config, monitor, Path.Combine(scratch, "connection-catalog"), Path.Combine(scratch, "connection-wallet"));
        Console.WriteLine($"MySQL 目标实例　{options.Server}:{options.Port}");
        if (!StorageRegistry.TryGet(monitor, out var target))
            throw new InvalidDataException("未读到有效的 MySQL 配置。");
        var connection = new MySqlConnectionStringBuilder(target.ConnectionString)
        {
            Database = "", Pooling = false, DefaultCommandTimeout = 120
        };
        await using var server = new MySqlConnection(connection.ConnectionString);
        await server.OpenAsync(token).ConfigureAwait(false);

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var id = Guid.NewGuid().ToString("N")[..8];
        var prefix = $"observer_import_{stamp}_{id}";
        var jobs = sources.Select((item, i) => new ImportJob(item, Path.Combine(scratch, $"{i}.db"), prefix + "_" + TargetSuffix(item))).ToArray();

        foreach (var job in jobs)
        {
            token.ThrowIfCancellationRequested();
            Console.WriteLine($"备份快照　{job.Source.Path}");
            MakeSnapshot(job.Source.Path, job.Snapshot);
            if (job.Source.Role == RelationalStoreRole.Monitor)
            {
                var store = new ObserverStore(job.Snapshot);
                store.ValidateIntegrity();
                store.Initialize();
            }
            if (job.Source.Role == RelationalStoreRole.Catalog)
                await new OwnWalletCatalogStore(job.Snapshot, monitor).InitializeAsync(token).ConfigureAwait(false);
        }

        foreach (var job in jobs)
        {
            token.ThrowIfCancellationRequested();
            Console.WriteLine($"新库　{job.Database}");
            await using (var create = server.CreateCommand())
            {
                // No IF NOT EXISTS. Existing data can never become an import destination.
                create.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(job.Database) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
                await create.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            connection.Database = job.Database;
            await using var database = new MySqlConnection(connection.ConnectionString);
            await database.OpenAsync(token).ConfigureAwait(false);
            if (job.Source.Role is not { } role)
            {
                var rows = await WalletEvidenceImport.CopyAsync(job.Snapshot, database, token).ConfigureAwait(false);
                Console.WriteLine($"已校验　WalletTransferEvidence　{rows:N0} 行");
                continue;
            }

            MySqlSchema.Initialize(database, role, token);
            var report = await MySqlMigrationService.ImportSqliteAsync(job.Snapshot, database, role, token).ConfigureAwait(false);
            foreach (var table in report.Tables) Console.WriteLine($"已校验　{table.Table}　{table.Rows:N0} 行");
        }

        Console.WriteLine("迁移完成。新库保存在当前 MySQL 实例。软件连接继续由原配置决定。");
        return 0;
    }

    private static Source Inspect(string path)
    {
        try
        {
            using var connection = OpenSqlite(path);
            using var query = connection.CreateCommand();
            query.CommandText = "PRAGMA application_id";
            var id = Convert.ToInt32(query.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (id == MySqlSchema.GetLegacyApplicationId(RelationalStoreRole.Vault))
                return new(path, "自有加密钱包", RelationalStoreRole.Vault);
            if (id == MySqlSchema.GetLegacyApplicationId(RelationalStoreRole.MainWallet))
                return new(path, "主钱包备份", RelationalStoreRole.MainWallet);
            if (id == MySqlSchema.GetLegacyApplicationId(RelationalStoreRole.Catalog))
                return new(path, "公开地址目录", RelationalStoreRole.Catalog);
            if (id == MySqlSchema.GetLegacyApplicationId(RelationalStoreRole.WalletHistory))
                return new(path, "主钱包交易历史", RelationalStoreRole.WalletHistory);
            if (id == MySqlSchema.GetLegacyApplicationId(RelationalStoreRole.DirectPayments))
                return new(path, "普通转账台账", RelationalStoreRole.DirectPayments);
            if (id == MySqlSchema.GetLegacyApplicationId(RelationalStoreRole.PlainVault))
                return new(path, "生成地址明文备份（保留为原文件）");

            query.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' AND name IN ('Monitors','Disbursements')";
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetString(0) == "Monitors") return new(path, "监控主库", RelationalStoreRole.Monitor);
                if (reader.GetString(0) == "Disbursements") return new(path, "代付历史凭据");
            }
        }
        catch (SqliteException) { return new(path, "SQLite 无法读取"); }
        return new(path, "未识别的本地库（保留为原文件）");
    }

    private static string[] FindSources(string source)
    {
        if (File.Exists(source)) return [source];
        if (!Directory.Exists(source)) return [];
        return new[] { source, Path.Combine(source, "data"), Path.Combine(source, "Wallets"), Path.Combine(source, "data", "Wallets") }
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.db"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string TargetSuffix(Source item) => item.Role switch
    {
        RelationalStoreRole.Monitor => "monitor",
        RelationalStoreRole.Catalog => "catalog",
        RelationalStoreRole.Vault => "wallet",
        RelationalStoreRole.MainWallet => "main",
        RelationalStoreRole.WalletHistory => "history",
        RelationalStoreRole.DirectPayments => "payments",
        _ => "evidence"
    };

    private static bool IsRunning(string executable)
    {
        var processes = Process.GetProcessesByName(executable);
        foreach (var process in processes) process.Dispose();
        return processes.Length != 0;
    }

    internal static SqliteConnection OpenSqlite(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 10
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static void MakeSnapshot(string path, string snapshot)
    {
        using var source = OpenSqlite(path);
        using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = snapshot, Pooling = false, Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString());
        copy.Open();
        source.BackupDatabase(copy);
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
