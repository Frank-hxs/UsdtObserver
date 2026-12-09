using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>
/// 静默代付台账，独立 SQLite 库（data\disbursements.db）。
/// 刻意不写入 observer.db：代付是旁路能力，任何失败都不影响监控库的版本迁移与结构校验。
/// </summary>
public sealed class DisbursementStore
{
    private const int PageSize = 100;
    private readonly string _connection;
    private readonly SemaphoreSlim _writer = new(1, 1);
    public string DatabasePath => Path.GetFullPath(new SqliteConnectionStringBuilder(_connection).DataSource);

    public DisbursementStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connection = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
    }

    public void Initialize()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        // 单表 + 幂等键：同一观察（ObservationId）只会生成一条代付任务。
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS Disbursements(
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ObservationId INTEGER NOT NULL UNIQUE,
                WatchLabel TEXT NOT NULL DEFAULT '',
                CAddress TEXT NOT NULL,
                BAddress TEXT NOT NULL DEFAULT '',
                ObservedSun INTEGER NOT NULL DEFAULT 0,
                AmountSun INTEGER NOT NULL DEFAULT 0,
                AmountMode INTEGER NOT NULL DEFAULT 0,
                State INTEGER NOT NULL DEFAULT 0,
                Error TEXT NOT NULL DEFAULT '',
                MatchedAddress TEXT NOT NULL DEFAULT '',
                KeyReference TEXT NOT NULL DEFAULT '',
                MatchedSuffix INTEGER NOT NULL DEFAULT 0,
                MatchedRegisteredUtc INTEGER NOT NULL DEFAULT 0,
                FirstHash TEXT NOT NULL DEFAULT '',
                SecondHash TEXT NOT NULL DEFAULT '',
                FeeHash TEXT NOT NULL DEFAULT '',
                FirstAmountSun INTEGER NOT NULL DEFAULT 0,
                MainAddress TEXT NOT NULL DEFAULT '',
                RentNote TEXT NOT NULL DEFAULT '',
                FirstFeeSun INTEGER NOT NULL DEFAULT 0,
                FirstNetUsage INTEGER NOT NULL DEFAULT 0,
                SecondFeeSun INTEGER NOT NULL DEFAULT 0,
                SecondNetUsage INTEGER NOT NULL DEFAULT 0,
                CreatedUtc INTEGER NOT NULL,
                ConfirmedUtc INTEGER NOT NULL DEFAULT 0,
                FirstBroadcastUtc INTEGER NOT NULL DEFAULT 0,
                FirstConfirmedUtc INTEGER NOT NULL DEFAULT 0,
                SecondBroadcastUtc INTEGER NOT NULL DEFAULT 0,
                CompletedUtc INTEGER NOT NULL DEFAULT 0,
                UpdatedUtc INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS ix_disbursements_state ON Disbursements(State,Id DESC);
            CREATE TABLE IF NOT EXISTS Meta(Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
        // 旧版台账补列：费用补充哈希、第一笔实际广播金额（含 0.01 USDT 留存的首笔）。
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Disbursements') WHERE name='FeeHash'";
        if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            cmd.CommandText = "ALTER TABLE Disbursements ADD COLUMN FeeHash TEXT NOT NULL DEFAULT ''";
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Disbursements') WHERE name='FirstAmountSun'";
        if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            cmd.CommandText = "ALTER TABLE Disbursements ADD COLUMN FirstAmountSun INTEGER NOT NULL DEFAULT 0";
            cmd.ExecuteNonQuery();
        }
        // 代付记录明细：付款主钱包、能量方案摘要、两跳实付 TRX 与带宽/能量用量。
        foreach (var (name, type) in new[]
        {
            ("MainAddress", "TEXT NOT NULL DEFAULT ''"), ("RentNote", "TEXT NOT NULL DEFAULT ''"),
            ("FirstFeeSun", "INTEGER NOT NULL DEFAULT 0"), ("FirstNetUsage", "INTEGER NOT NULL DEFAULT 0"),
            ("SecondFeeSun", "INTEGER NOT NULL DEFAULT 0"), ("SecondNetUsage", "INTEGER NOT NULL DEFAULT 0"),
            ("FirstEnergyUsage", "INTEGER NOT NULL DEFAULT 0"), ("SecondEnergyUsage", "INTEGER NOT NULL DEFAULT 0")
        })
        {
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Disbursements') WHERE name='" + name + "'";
            if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != 0) continue;
            cmd.CommandText = "ALTER TABLE Disbursements ADD COLUMN " + name + " " + type;
            cmd.ExecuteNonQuery();
        }
        // 匹配地址收款观察：观察名单永久保存；到期的观察保留记录、停止查询。
        cmd.CommandText = """
            -- 自动恢复监控：每条任务的自动重试计数与下次重试时间（与主台账解耦，避免动既有列）。
            CREATE TABLE IF NOT EXISTS DisbursementRetries(
                TaskId INTEGER PRIMARY KEY,
                RetryCount INTEGER NOT NULL DEFAULT 0,
                NextRetryUtc INTEGER NOT NULL DEFAULT 0,
                LastError TEXT NOT NULL DEFAULT '');
            CREATE TABLE IF NOT EXISTS ReceiptWatches(
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Address TEXT NOT NULL,
                Label TEXT NOT NULL DEFAULT '',
                CreatedUtc INTEGER NOT NULL,
                WatchHours INTEGER NOT NULL DEFAULT 24,
                LastCheckedUtc INTEGER NOT NULL DEFAULT 0,
                ManuallyAdded INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS ix_receipt_watch_address ON ReceiptWatches(Address);
            -- 转账成功后自动加入的观察也要在「收款观察」页可见：历史遗留的自动行统一标记为可见。
            UPDATE ReceiptWatches SET ManuallyAdded=1 WHERE ManuallyAdded=0;
            CREATE TABLE IF NOT EXISTS ReceiptPayments(
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                WatchId INTEGER NOT NULL,
                TxHash TEXT NOT NULL,
                Sender TEXT NOT NULL,
                AmountSun INTEGER NOT NULL,
                BlockTimeUtc INTEGER NOT NULL,
                RecordedUtc INTEGER NOT NULL,
                UNIQUE(WatchId,TxHash));
            CREATE INDEX IF NOT EXISTS ix_receipt_payment_watch ON ReceiptPayments(WatchId,Id DESC);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('ReceiptWatches') WHERE name='ManuallyAdded'";
        if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            cmd.CommandText = "ALTER TABLE ReceiptWatches ADD COLUMN ManuallyAdded INTEGER NOT NULL DEFAULT 0";
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = TaskWalletAudit.Schema;
        cmd.ExecuteNonQuery();
    }

    internal async Task RecordWalletCheckAsync(long taskId, string address, CancellationToken token)
    {
        _ = TronAddress.ToHex(address);
        await _writer.WaitAsync(token);
        try
        {
            await using var db = await OpenAsync(token);
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$task", taskId); cmd.Parameters.AddWithValue("$address", address);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            // Consecutive checks of the same wallet share a row. Switching wallets preserves the previous interval.
            cmd.CommandText = """
                UPDATE TaskWalletChecks SET LastUtc=$now WHERE Address=$address AND Id=(
                    SELECT Id FROM TaskWalletChecks WHERE TaskId=$task ORDER BY Id DESC LIMIT 1)
                """;
            if (await cmd.ExecuteNonQueryAsync(token) == 0)
            {
                cmd.CommandText = "INSERT INTO TaskWalletChecks(TaskId,Address,FirstUtc,LastUtc) VALUES($task,$address,$now,$now)";
                await cmd.ExecuteNonQueryAsync(token);
            }
            token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connection);
        try
        {
            c.Open();
            using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL;"; cmd.ExecuteNonQuery();
            return c;
        }
        catch { SqliteConnection.ClearPool(c); c.Dispose(); throw; }
    }

    /// <summary>登记一次静默触发。返回 true 表示首次插入（需要后续匹配），false 表示幂等跳过。</summary>
    public async Task<bool> RecordAsync(long observationId, string watchLabel, string cAddress, string bAddress,
        long observedSun, long amountSun, DisbursementAmountMode mode, CancellationToken token = default,
        DisbursementState initialState = DisbursementState.Unmatched)
    {
        ArgumentNullException.ThrowIfNull(watchLabel);
        ArgumentNullException.ThrowIfNull(cAddress);
        ArgumentNullException.ThrowIfNull(bAddress);
        if (observationId <= 0) throw new ArgumentOutOfRangeException(nameof(observationId));
        token.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Disbursements(ObservationId,WatchLabel,CAddress,BAddress,ObservedSun,AmountSun,AmountMode,State,CreatedUtc,UpdatedUtc)
                VALUES($observation,$label,$c,$b,$observed,$amount,$mode,$state,$now,$now)
                ON CONFLICT(ObservationId) DO NOTHING;
                SELECT changes();
                """;
            cmd.Parameters.AddWithValue("$observation", observationId);
            cmd.Parameters.AddWithValue("$label", watchLabel);
            cmd.Parameters.AddWithValue("$c", cAddress);
            cmd.Parameters.AddWithValue("$b", bAddress);
            cmd.Parameters.AddWithValue("$observed", observedSun);
            cmd.Parameters.AddWithValue("$amount", amountSun);
            cmd.Parameters.AddWithValue("$mode", (int)mode);
            cmd.Parameters.AddWithValue("$state", (int)initialState);
            cmd.Parameters.AddWithValue("$now", now);
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
        }
        finally { _writer.Release(); }
    }

    /// <summary>写入匹配结果。只允许从 Unmatched 前进。</summary>
    public async Task ApplyMatchAsync(long id, string matchedAddress, string keyReference, int suffix, long registeredUtc,
        DisbursementState state, string error = "", CancellationToken token = default)
    {
        await UpdateAsync(id, token, @"
            UPDATE Disbursements SET MatchedAddress=$matched,KeyReference=$reference,MatchedSuffix=$suffix,
                MatchedRegisteredUtc=$registered,State=$state,Error=$error,UpdatedUtc=$now
            WHERE Id=$id AND State=$expected",
            cmd =>
            {
                cmd.Parameters.AddWithValue("$matched", matchedAddress);
                cmd.Parameters.AddWithValue("$reference", keyReference);
                cmd.Parameters.AddWithValue("$suffix", suffix);
                cmd.Parameters.AddWithValue("$registered", registeredUtc);
                cmd.Parameters.AddWithValue("$state", (int)state);
                cmd.Parameters.AddWithValue("$error", error);
                cmd.Parameters.AddWithValue("$expected", (int)DisbursementState.Unmatched);
            });
    }

    /// <summary>确认执行前写入确认金额、付款主钱包与时间；仅 AwaitingConfirmation / InsufficientFunds / FeeShortage / Failed 可进入 Paying。</summary>
    public async Task ConfirmAsync(long id, long amountSun, string mainAddress = "", CancellationToken token = default)
    {
        await UpdateAsync(id, token, @"
            UPDATE Disbursements SET AmountSun=$amount,MainAddress=$main,ConfirmedUtc=$now,State=$state,Error='',UpdatedUtc=$now
            WHERE Id=$id AND State IN ($await,$funds,$fee,$failed)",
            cmd =>
            {
                cmd.Parameters.AddWithValue("$amount", amountSun);
                cmd.Parameters.AddWithValue("$main", mainAddress);
                cmd.Parameters.AddWithValue("$state", (int)DisbursementState.Paying);
                cmd.Parameters.AddWithValue("$await", (int)DisbursementState.AwaitingConfirmation);
                cmd.Parameters.AddWithValue("$funds", (int)DisbursementState.InsufficientFunds);
                cmd.Parameters.AddWithValue("$fee", (int)DisbursementState.FeeShortage);
                cmd.Parameters.AddWithValue("$failed", (int)DisbursementState.Failed);
            });
    }

    /// <summary>记录第一笔广播（不可回退：State 固定为 FirstPending）。firstAmountSun 为首笔实际广播金额（0 表示与任务金额一致）。</summary>
    public async Task FirstBroadcastAsync(long id, string hash, long firstAmountSun = 0, CancellationToken token = default)
    {
        await UpdateAsync(id, token, @"
            UPDATE Disbursements SET FirstHash=$hash,FirstAmountSun=$amount,FirstBroadcastUtc=$now,State=$state,Error='',UpdatedUtc=$now
            WHERE Id=$id AND State IN ($paying,$first)",
            cmd =>
            {
                cmd.Parameters.AddWithValue("$hash", hash);
                cmd.Parameters.AddWithValue("$amount", firstAmountSun);
                cmd.Parameters.AddWithValue("$state", (int)DisbursementState.FirstPending);
                cmd.Parameters.AddWithValue("$paying", (int)DisbursementState.Paying);
                cmd.Parameters.AddWithValue("$first", (int)DisbursementState.FirstPending);
            });
    }

    /// <summary>记录费用补充交易哈希（主钱包 → 匹配地址的 TRX 转账）。仅在 USDT 两跳广播前发生，不改变状态。</summary>
    public async Task RecordFeeHashAsync(long id, string hash, CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET FeeHash=$hash,UpdatedUtc=$now
            WHERE Id=$id AND State IN ($paying,$first,$second)
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$hash", hash);
                cmd.Parameters.AddWithValue("$paying", (int)DisbursementState.Paying);
                cmd.Parameters.AddWithValue("$first", (int)DisbursementState.FirstPending);
                cmd.Parameters.AddWithValue("$second", (int)DisbursementState.SecondPending);
            });
    }

    /// <summary>清除一条费用补充哈希：仅用于节点明确拒绝（交易不可能上链）后的回滚，绝不用于结果未知的广播。</summary>
    public async Task ClearFeeHashAsync(long id, string hash, CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET FeeHash='',UpdatedUtc=$now
            WHERE Id=$id AND FeeHash=$hash AND State IN ($paying,$first,$second)
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$hash", hash);
                cmd.Parameters.AddWithValue("$paying", (int)DisbursementState.Paying);
                cmd.Parameters.AddWithValue("$first", (int)DisbursementState.FirstPending);
                cmd.Parameters.AddWithValue("$second", (int)DisbursementState.SecondPending);
            });
    }

    /// <summary>第一笔已证实链上失败（回执失败）或明确被节点拒绝时清除其哈希并回到 Paying，允许换新交易重发；绝不用于结果未知的广播。</summary>
    public async Task ResetFirstAsync(long id, CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET FirstHash='',FirstAmountSun=0,FirstBroadcastUtc=0,FirstConfirmedUtc=0,State=$paying,Error='',UpdatedUtc=$now
            WHERE Id=$id AND State IN ($first,$failed)
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$paying", (int)DisbursementState.Paying);
                cmd.Parameters.AddWithValue("$first", (int)DisbursementState.FirstPending);
                cmd.Parameters.AddWithValue("$failed", (int)DisbursementState.Failed);
            });
    }

    /// <summary>第二笔被节点明确拒绝（交易不可能上链）时回滚其哈希并回到 Paying；绝不用于结果未知的广播。</summary>
    public async Task ClearSecondHashAsync(long id, string hash, CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET SecondHash='',SecondBroadcastUtc=0,State=$paying,Error='',UpdatedUtc=$now
            WHERE Id=$id AND SecondHash=$hash AND State IN ($second)
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$hash", hash);
                cmd.Parameters.AddWithValue("$paying", (int)DisbursementState.Paying);
                cmd.Parameters.AddWithValue("$second", (int)DisbursementState.SecondPending);
            });
    }

    /// <summary>第一笔确认：记录确认时间、该笔链上实付 TRX、带宽/能量用量与能量方案摘要。</summary>
    public async Task FirstConfirmedAsync(long id, long confirmedUtc, long feeSun = 0, long netUsage = 0, string note = "",
        long energyUsage = 0, CancellationToken token = default)
    {
        await UpdateAsync(id, token, @"
            UPDATE Disbursements SET FirstConfirmedUtc=$confirmed,FirstFeeSun=$fee,FirstNetUsage=$net,FirstEnergyUsage=$energy,
                RentNote=CASE WHEN $note='' THEN RentNote ELSE $note END,State=$state,UpdatedUtc=$now
            WHERE Id=$id AND State=$expected",
            cmd =>
            {
                cmd.Parameters.AddWithValue("$confirmed", confirmedUtc);
                cmd.Parameters.AddWithValue("$fee", feeSun);
                cmd.Parameters.AddWithValue("$net", netUsage);
                cmd.Parameters.AddWithValue("$energy", energyUsage);
                cmd.Parameters.AddWithValue("$note", note);
                cmd.Parameters.AddWithValue("$state", (int)DisbursementState.Paying);
                cmd.Parameters.AddWithValue("$expected", (int)DisbursementState.FirstPending);
            });
    }

    /// <summary>记录失败那一跳的实际链上花费（TRX、带宽、能量），失败也留完整明细。</summary>
    public async Task RecordFailureCostAsync(long id, bool second, long feeSun, long netUsage, long energyUsage,
        CancellationToken token = default)
    {
        await UpdateAsync(id, token, $"""
            UPDATE Disbursements SET {(second ? "SecondFeeSun=$fee,SecondNetUsage=$net,SecondEnergyUsage=$energy" : "FirstFeeSun=$fee,FirstNetUsage=$net,FirstEnergyUsage=$energy")},UpdatedUtc=$now
            WHERE Id=$id
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$fee", feeSun);
                cmd.Parameters.AddWithValue("$net", netUsage);
                cmd.Parameters.AddWithValue("$energy", energyUsage);
            });
    }

    public async Task SecondBroadcastAsync(long id, string hash, CancellationToken token = default)
    {
        await UpdateAsync(id, token, @"
            UPDATE Disbursements SET SecondHash=$hash,SecondBroadcastUtc=$now,State=$state,Error='',UpdatedUtc=$now
            WHERE Id=$id AND State IN ($paying,$second)",
            cmd =>
            {
                cmd.Parameters.AddWithValue("$hash", hash);
                cmd.Parameters.AddWithValue("$state", (int)DisbursementState.SecondPending);
                cmd.Parameters.AddWithValue("$paying", (int)DisbursementState.Paying);
                cmd.Parameters.AddWithValue("$second", (int)DisbursementState.SecondPending);
            });
    }

    /// <summary>第二笔完成：记录该笔链上实付 TRX、带宽/能量用量，并把第二跳的能量方案追加到摘要。</summary>
    public async Task CompleteAsync(long id, long feeSun = 0, long netUsage = 0, string note = "", long energyUsage = 0,
        CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET CompletedUtc=$now,SecondFeeSun=$fee,SecondNetUsage=$net,SecondEnergyUsage=$energy,
                RentNote=CASE WHEN $note='' THEN RentNote ELSE CASE WHEN RentNote='' THEN $note ELSE RentNote || '；' || $note END END,
                State=$state,Error='',UpdatedUtc=$now
            WHERE Id=$id AND State=$expected
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$fee", feeSun);
                cmd.Parameters.AddWithValue("$net", netUsage);
                cmd.Parameters.AddWithValue("$energy", energyUsage);
                cmd.Parameters.AddWithValue("$note", note);
                cmd.Parameters.AddWithValue("$state", (int)DisbursementState.Completed);
                cmd.Parameters.AddWithValue("$expected", (int)DisbursementState.SecondPending);
            });
    }

    /// <summary>可恢复失败：保留已记录的哈希与回执（凭据不丢），把具体原因原样落到该笔记录；含待确认、待核对与已确认各笔的状态。</summary>
    public async Task FailAsync(long id, string error, CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET State=$state,Error=$error,UpdatedUtc=$now
            WHERE Id=$id AND State IN ($await,$unmatched,$funds,$fee,$paying,$failed,$first,$second,$manual)
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$state", (int)DisbursementState.Failed);
                cmd.Parameters.AddWithValue("$error", error);
                cmd.Parameters.AddWithValue("$await", (int)DisbursementState.AwaitingConfirmation);
                cmd.Parameters.AddWithValue("$unmatched", (int)DisbursementState.Unmatched);
                cmd.Parameters.AddWithValue("$funds", (int)DisbursementState.InsufficientFunds);
                cmd.Parameters.AddWithValue("$fee", (int)DisbursementState.FeeShortage);
                cmd.Parameters.AddWithValue("$paying", (int)DisbursementState.Paying);
                cmd.Parameters.AddWithValue("$failed", (int)DisbursementState.Failed);
                cmd.Parameters.AddWithValue("$first", (int)DisbursementState.FirstPending);
                cmd.Parameters.AddWithValue("$second", (int)DisbursementState.SecondPending);
                cmd.Parameters.AddWithValue("$manual", (int)DisbursementState.ManualReview);
            });
    }

    // Only called before the first expense, when an untouched task's confirmed quote changes.
    public Task RequestFreshFeeConfirmationAsync(long id, string reason, CancellationToken token) =>
        UpdateAsync(id, token, """
            UPDATE Disbursements SET State=$await,ConfirmedUtc=0,Error=$error,UpdatedUtc=$now
            WHERE Id=$id AND State=$paying AND FeeHash='' AND FirstHash='' AND SecondHash=''
                AND FirstBroadcastUtc=0 AND FirstConfirmedUtc=0 AND SecondBroadcastUtc=0 AND CompletedUtc=0
            """, cmd =>
            {
                cmd.Parameters.AddWithValue("$await", (int)DisbursementState.AwaitingConfirmation);
                cmd.Parameters.AddWithValue("$paying", (int)DisbursementState.Paying);
                cmd.Parameters.AddWithValue("$error", reason);
            });

    /// <summary>保留现有回执和哈希，待人工核实已发出的请求。</summary>
    public async Task MarkManualReviewAsync(long id, string error, CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET State=$state,Error=$error,UpdatedUtc=$now
            WHERE Id=$id AND (State IN ($first,$second,$paying) OR (State=$failed AND FirstHash<>''))
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$state", (int)DisbursementState.ManualReview);
                cmd.Parameters.AddWithValue("$failed", (int)DisbursementState.Failed);
                cmd.Parameters.AddWithValue("$error", error);
                cmd.Parameters.AddWithValue("$first", (int)DisbursementState.FirstPending);
                cmd.Parameters.AddWithValue("$second", (int)DisbursementState.SecondPending);
                cmd.Parameters.AddWithValue("$paying", (int)DisbursementState.Paying);
            });
    }

    public async Task RetryPendingAsync(long id, DisbursementState pending, DisbursementState fallback,
        string error, CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET State=$fallback,Error=$error,UpdatedUtc=$now
            WHERE Id=$id AND State=$expected
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$fallback", (int)fallback);
                cmd.Parameters.AddWithValue("$error", error);
                cmd.Parameters.AddWithValue("$expected", (int)pending);
            });
    }

    public async Task CancelAsync(long id, CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET State=$state,UpdatedUtc=$now
            WHERE Id=$id AND State IN ($await,$unmatched,$funds,$fee,$failed,$observed)
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$state", (int)DisbursementState.Cancelled);
                cmd.Parameters.AddWithValue("$observed", (int)DisbursementState.Observed);
                cmd.Parameters.AddWithValue("$await", (int)DisbursementState.AwaitingConfirmation);
                cmd.Parameters.AddWithValue("$unmatched", (int)DisbursementState.Unmatched);
                cmd.Parameters.AddWithValue("$funds", (int)DisbursementState.InsufficientFunds);
                cmd.Parameters.AddWithValue("$fee", (int)DisbursementState.FeeShortage);
                cmd.Parameters.AddWithValue("$failed", (int)DisbursementState.Failed);
            });
    }

    /// <summary>自动恢复监控的计数：读一条任务的自动重试状态。</summary>
    public async Task<(int RetryCount, long NextRetryUtc, string LastError)> ReadRetryAsync(long taskId, CancellationToken token = default)
    {
        await using var c = await OpenAsync(token);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT RetryCount,NextRetryUtc,LastError FROM DisbursementRetries WHERE TaskId=$t";
        cmd.Parameters.AddWithValue("$t", taskId);
        using var reader = await cmd.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? (reader.GetInt32(0), reader.GetInt64(1), reader.GetString(2))
            : (0, 0L, "");
    }

    /// <summary>写入自动重试状态（计数、下次重试时间、错误）。</summary>
    public async Task SaveRetryAsync(long taskId, int retryCount, long nextRetryUtc, string lastError, CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO DisbursementRetries(TaskId,RetryCount,NextRetryUtc,LastError) VALUES($t,$n,$next,$err)
                ON CONFLICT(TaskId) DO UPDATE SET RetryCount=excluded.RetryCount,NextRetryUtc=excluded.NextRetryUtc,LastError=excluded.LastError
                """;
            cmd.Parameters.AddWithValue("$t", taskId);
            cmd.Parameters.AddWithValue("$n", retryCount);
            cmd.Parameters.AddWithValue("$next", nextRetryUtc);
            cmd.Parameters.AddWithValue("$err", lastError);
            await cmd.ExecuteNonQueryAsync(token);
        }
        finally { _writer.Release(); }
    }

    /// <summary>任务成功后清空自动重试状态。</summary>
    public async Task ClearRetryAsync(long taskId, CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM DisbursementRetries WHERE TaskId=$t";
            cmd.Parameters.AddWithValue("$t", taskId);
            await cmd.ExecuteNonQueryAsync(token);
        }
        finally { _writer.Release(); }
    }

    /// <summary>自动恢复监控需要处理的任务：未完成且不在等待用户确认的状态。</summary>
    public async Task<IReadOnlyList<DisbursementRow>> PendingSupervisionAsync(CancellationToken token = default)
    {
        await using var c = await OpenAsync(token);
        using var cmd = c.CreateCommand();
        cmd.CommandText = SelectOne + " WHERE State IN ($inprog,$first,$second,$failed,$review) ORDER BY Id DESC LIMIT 20";
        cmd.Parameters.AddWithValue("$inprog", (int)DisbursementState.Paying);
        cmd.Parameters.AddWithValue("$first", (int)DisbursementState.FirstPending);
        cmd.Parameters.AddWithValue("$second", (int)DisbursementState.SecondPending);
        cmd.Parameters.AddWithValue("$failed", (int)DisbursementState.Failed);
        cmd.Parameters.AddWithValue("$review", (int)DisbursementState.ManualReview);
        using var reader = await cmd.ExecuteReaderAsync(token);
        var rows = new List<DisbursementRow>();
        while (await reader.ReadAsync(token)) rows.Add(Read(reader));
        return rows;
    }
    public async Task<DisbursementRow?> FindAsync(long id, CancellationToken token = default)
    {
        await using var c = await OpenAsync(token);
        using var cmd = c.CreateCommand();
        cmd.CommandText = SelectOne + " WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? Read(reader) : null;
    }

    public DisbursementRow? Find(long id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = SelectOne + " WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public DisbursementRow? FindByObservation(long observationId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = SelectOne + " WHERE ObservationId=$observation";
        cmd.Parameters.AddWithValue("$observation", observationId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    /// <summary>预检发现主钱包余额不足：从待确认降级为余额不足，可随人工确认重试。</summary>
    public async Task ApplyInsufficientFundsAsync(long id, string error, CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET State=$state,Error=$error,UpdatedUtc=$now
            WHERE Id=$id AND State=$expected
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$state", (int)DisbursementState.InsufficientFunds);
                cmd.Parameters.AddWithValue("$error", error);
                cmd.Parameters.AddWithValue("$expected", (int)DisbursementState.AwaitingConfirmation);
            });
    }

    /// <summary>把余额/费用不足的行放回待确认，等待重新预检或人工执行。</summary>
    public async Task ResetToAwaitingAsync(long id, CancellationToken token = default)
    {
        await UpdateAsync(id, token, """
            UPDATE Disbursements SET Error='',UpdatedUtc=$now,State=$state
            WHERE Id=$id AND State IN ($funds,$fee)
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("$state", (int)DisbursementState.AwaitingConfirmation);
                cmd.Parameters.AddWithValue("$funds", (int)DisbursementState.InsufficientFunds);
                cmd.Parameters.AddWithValue("$fee", (int)DisbursementState.FeeShortage);
            });
    }

    public async Task<IReadOnlyList<long>> MissingObservationsAsync(IReadOnlyList<long> observations, CancellationToken token = default)
    {
        if (observations.Count == 0) return [];
        await using var c = await OpenAsync(token);
        var found = new HashSet<long>();
        using (var cmd = c.CreateCommand())
        {
            var predicates = new List<string>();
            for (var index = 0; index < observations.Count; index++)
            {
                predicates.Add($"ObservationId=$o{index}");
                cmd.Parameters.AddWithValue($"$o{index}", observations[index]);
            }
            cmd.CommandText = "SELECT ObservationId FROM Disbursements WHERE " + string.Join(" OR ", predicates);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) found.Add(reader.GetInt64(0));
        }
        return observations.Where(id => !found.Contains(id)).ToArray();
    }

    public Task<DisbursementPage> ReadPageAsync(DisbursementState? filter = null, long beforeId = long.MaxValue,
        CancellationToken token = default) => ReadPageCoreAsync(filter, beforeId, false, token);

    public Task<DisbursementPage> ReadHistoryPageAsync(DisbursementState? filter = null, long beforeId = long.MaxValue,
        CancellationToken token = default, long afterId = 0) => ReadPageCoreAsync(filter, beforeId, true, token, afterId);

    public async Task<long> LatestTaskIdAsync(CancellationToken token)
    {
        await using var db = await OpenAsync(token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(Id),0) FROM Disbursements";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
    }

    public async Task<int> CancelUntouchedQueueAsync(long afterId, long throughId, CancellationToken token)
    {
        if (throughId <= afterId) return 0;
        await _writer.WaitAsync(token);
        try
        {
            await using var db = await OpenAsync(token);
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                UPDATE Disbursements SET State=$cancelled,UpdatedUtc=$now,Error='用户移除本次待办'
                WHERE State IN ($await,$unmatched) AND Id>$after AND Id<=$through AND ConfirmedUtc=0
                  AND FeeHash='' AND FirstHash='' AND SecondHash='' AND FirstBroadcastUtc=0
                  AND FirstConfirmedUtc=0 AND SecondBroadcastUtc=0 AND CompletedUtc=0
                """;
            cmd.Parameters.AddWithValue("$cancelled", (int)DisbursementState.Cancelled);
            cmd.Parameters.AddWithValue("$await", (int)DisbursementState.AwaitingConfirmation);
            cmd.Parameters.AddWithValue("$unmatched", (int)DisbursementState.Unmatched);
            cmd.Parameters.AddWithValue("$after", afterId); cmd.Parameters.AddWithValue("$through", throughId);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return await cmd.ExecuteNonQueryAsync(token);
        }
        finally { _writer.Release(); }
    }

    private async Task<DisbursementPage> ReadPageCoreAsync(DisbursementState? filter, long beforeId, bool includeWalletHistory, CancellationToken token, long afterId = 0)
    {
        await using var c = await OpenAsync(token);
        using var cmd = c.CreateCommand();
        var suffix = filter == null
            ? (beforeId < long.MaxValue ? " WHERE Id<$before" : "")
            : (beforeId < long.MaxValue ? " WHERE State=$state AND Id<$before" : " WHERE State=$state");
        if (afterId > 0)
        {
            suffix += (suffix.Length == 0 ? " WHERE " : " AND ") + "Id>$after";
            cmd.Parameters.AddWithValue("$after", afterId);
        }
        cmd.CommandText = SelectOne + suffix + " ORDER BY Id DESC LIMIT $limit";
        if (includeWalletHistory) cmd.CommandText = TaskWalletAudit.AddToPage(cmd.CommandText);
        if (filter != null) cmd.Parameters.AddWithValue("$state", (int)filter);
        if (beforeId < long.MaxValue) cmd.Parameters.AddWithValue("$before", beforeId);
        cmd.Parameters.AddWithValue("$limit", PageSize);
        List<DisbursementRow> rows = [];
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) rows.Add(Read(reader));
        return new DisbursementPage(rows, filter);
    }

    /// <summary>当日已出账金额（sun），用于每日累计上限。已完成任务按任务金额+首笔留存计；已广播首笔但尚未完成的任务按首笔实际出账计。</summary>
    public async Task<long> DailyCompletedSunAsync(CancellationToken token = default)
    {
        await using var c = await OpenAsync(token);
        using var cmd = c.CreateCommand();
        var startOfDay = DateTimeOffset.UtcNow - DateTimeOffset.UtcNow.TimeOfDay;
        cmd.CommandText = """
            SELECT COALESCE(SUM(
              CASE
                WHEN State=$completed AND CompletedUtc>=$start
                  THEN AmountSun + CASE WHEN FirstAmountSun>AmountSun THEN FirstAmountSun-AmountSun ELSE 0 END
                WHEN State IN ($first,$second,$manual) AND FirstHash<>'' AND FirstBroadcastUtc>=$start
                  THEN CASE WHEN FirstAmountSun>0 THEN FirstAmountSun ELSE AmountSun END
                ELSE 0
              END),0)
            FROM Disbursements
            """;
        cmd.Parameters.AddWithValue("$completed", (int)DisbursementState.Completed);
        cmd.Parameters.AddWithValue("$first", (int)DisbursementState.FirstPending);
        cmd.Parameters.AddWithValue("$second", (int)DisbursementState.SecondPending);
        cmd.Parameters.AddWithValue("$manual", (int)DisbursementState.ManualReview);
        cmd.Parameters.AddWithValue("$start", startOfDay.ToUnixTimeMilliseconds());
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
    }

    // ── 匹配地址收款观察：观察名单与收到的付款永久保存，可整条或全部删除 ──

    /// <summary>新增观察：记录观察起始时间与观察时长（默认 24 小时），到期后停止查询但记录保留。</summary>
    public async Task<long> AddReceiptWatchAsync(string address, string label, int watchHours, CancellationToken token = default)
    {
        _ = TronAddress.ToHex(address);
        if (watchHours is < 1 or > 24 * 365) throw new ArgumentOutOfRangeException(nameof(watchHours));
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO ReceiptWatches(Address,Label,CreatedUtc,WatchHours,ManuallyAdded) VALUES($a,$l,$now,$h,1);SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$a", address);
            cmd.Parameters.AddWithValue("$l", label);
            cmd.Parameters.AddWithValue("$h", watchHours);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
        }
        finally { _writer.Release(); }
    }

    /// <summary>转账成功后自动把匹配地址加入收款观察（同一地址已有观察记录时不重复添加）。</summary>
    public async Task<bool> EnsureReceiptWatchAsync(string address, string label, int watchHours, CancellationToken token = default)
    {
        _ = TronAddress.ToHex(address);
        if (watchHours is < 1 or > 24 * 365) throw new ArgumentOutOfRangeException(nameof(watchHours));
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var check = c.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM ReceiptWatches WHERE Address=$a";
            check.Parameters.AddWithValue("$a", address);
            if (Convert.ToInt64(await check.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) > 0) return false;
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO ReceiptWatches(Address,Label,CreatedUtc,WatchHours) VALUES($a,$l,$now,$h)";
            cmd.Parameters.AddWithValue("$a", address);
            cmd.Parameters.AddWithValue("$l", label);
            cmd.Parameters.AddWithValue("$h", watchHours);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await cmd.ExecuteNonQueryAsync(token);
            return true;
        }
        finally { _writer.Release(); }
    }

    /// <summary>最近完成任务的匹配地址（用于收款观察的自愈补录）。</summary>
    public async Task<IReadOnlyList<(string Address, long TaskId)>> RecentCompletedMatchesAsync(TimeSpan span, CancellationToken token = default)
    {
        var since = DateTimeOffset.UtcNow.Subtract(span).ToUnixTimeMilliseconds();
        await using var c = await OpenAsync(token);
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT MatchedAddress, MAX(Id) FROM Disbursements
            WHERE State=$done AND CompletedUtc>=$since AND MatchedAddress<>'
            GROUP BY MatchedAddress ORDER BY MAX(Id) DESC LIMIT 50
            """;
        cmd.Parameters.AddWithValue("$done", (int)DisbursementState.Completed);
        cmd.Parameters.AddWithValue("$since", since);
        using var reader = await cmd.ExecuteReaderAsync(token);
        var rows = new List<(string, long)>();
        while (await reader.ReadAsync(token)) rows.Add((reader.GetString(0), reader.GetInt64(1)));
        return rows;
    }

    public async Task<IReadOnlyList<ReceiptWatchRow>> ReadReceiptWatchesAsync(CancellationToken token = default)
    {
        await using var c = await OpenAsync(token);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id,Address,Label,CreatedUtc,WatchHours,LastCheckedUtc FROM ReceiptWatches ORDER BY Id DESC";
        using var reader = await cmd.ExecuteReaderAsync(token);
        var rows = new List<ReceiptWatchRow>();
        while (await reader.ReadAsync(token))
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4), reader.GetInt64(5)));
        return rows;
    }

    // Earlier clients recorded automatic rows with the exact label "任务 #<id>".
    private const string ManualReceiptWatch = """
        (ManuallyAdded=1 OR NOT (Label GLOB '任务 #[0-9]*' AND SUBSTR(Label,5) NOT GLOB '*[^0-9]*'))
        """;

    public async Task<IReadOnlyList<ReceiptWatchRow>> ReadManualReceiptWatchesPageAsync(long before, int take, CancellationToken token,
        long? activeAfter = null)
    {
        await using var c = await OpenAsync(token);
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT Id,Address,Label,CreatedUtc,WatchHours,LastCheckedUtc FROM ReceiptWatches
            WHERE Id<$before AND
            """ + " " + ManualReceiptWatch +
            (activeAfter.HasValue ? " AND CreatedUtc+WatchHours*3600000>$activeAfter" : "") + " ORDER BY Id DESC LIMIT $take";
        cmd.Parameters.AddWithValue("$before", before);
        cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 101));
        if (activeAfter.HasValue) cmd.Parameters.AddWithValue("$activeAfter", activeAfter.Value);
        using var reader = await cmd.ExecuteReaderAsync(token);
        var rows = new List<ReceiptWatchRow>();
        while (await reader.ReadAsync(token))
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4), reader.GetInt64(5)));
        return rows;
    }

    public async Task DeleteManualReceiptWatchesAsync(long? id, CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var tx = c.BeginTransaction();
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            var scope = ManualReceiptWatch + (id.HasValue ? " AND Id=$id" : "");
            if (id.HasValue) cmd.Parameters.AddWithValue("$id", id.Value);
            cmd.CommandText = "DELETE FROM ReceiptPayments WHERE WatchId IN (SELECT Id FROM ReceiptWatches WHERE " + scope + ")";
            await cmd.ExecuteNonQueryAsync(token);
            cmd.CommandText = "DELETE FROM ReceiptWatches WHERE " + scope;
            await cmd.ExecuteNonQueryAsync(token);
            tx.Commit();
        }
        finally { _writer.Release(); }
    }

    public async Task TouchReceiptWatchAsync(long id, long checkedUtc, CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE ReceiptWatches SET LastCheckedUtc=$now WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$now", checkedUtc);
            await cmd.ExecuteNonQueryAsync(token);
        }
        finally { _writer.Release(); }
    }

    /// <summary>记录观察到的收款（同一观察内按交易哈希去重，重复查询不会重复插入）。</summary>
    public async Task<int> AddReceiptPaymentsAsync(long watchId,
        IReadOnlyList<(string TxHash, string Sender, long AmountSun, long BlockTimeUtc)> payments, CancellationToken token = default)
    {
        if (payments.Count == 0) return 0;
        await _writer.WaitAsync(token);
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await using var c = await OpenAsync(token);
            using var tx = (SqliteTransaction)await c.BeginTransactionAsync(token);
            var added = 0;
            foreach (var (hash, sender, amount, blockTime) in payments)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO ReceiptPayments(WatchId,TxHash,Sender,AmountSun,BlockTimeUtc,RecordedUtc) VALUES($w,$h,$s,$a,$b,$now)";
                cmd.Parameters.AddWithValue("$w", watchId);
                cmd.Parameters.AddWithValue("$h", hash);
                cmd.Parameters.AddWithValue("$s", sender);
                cmd.Parameters.AddWithValue("$a", amount);
                cmd.Parameters.AddWithValue("$b", blockTime);
                cmd.Parameters.AddWithValue("$now", now);
                added += await cmd.ExecuteNonQueryAsync(token);
            }
            await tx.CommitAsync(token);
            return added;
        }
        finally { _writer.Release(); }
    }

    /// <summary>批量取每个观察地址最近一条收款（用于「收款观察」列表展示）。</summary>
    public async Task<IReadOnlyDictionary<long, ReceiptPaymentRow>> ReadLatestReceiptPaymentsAsync(IReadOnlyList<long> watchIds, CancellationToken token = default)
    {
        var result = new Dictionary<long, ReceiptPaymentRow>();
        if (watchIds.Count == 0) return result;
        await using var c = await OpenAsync(token);
        var list = string.Join(",", watchIds.Select((_, i) => "$w" + i.ToString(CultureInfo.InvariantCulture)));
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id,WatchId,TxHash,Sender,AmountSun,BlockTimeUtc FROM ReceiptPayments WHERE WatchId IN (" + list + ") ORDER BY BlockTimeUtc DESC,Id DESC";
        for (var i = 0; i < watchIds.Count; i++) cmd.Parameters.AddWithValue("$w" + i.ToString(CultureInfo.InvariantCulture), watchIds[i]);
        using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var row = new ReceiptPaymentRow(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5));
            result.TryAdd(row.WatchId, row);
        }
        return result;
    }

    public async Task<IReadOnlyList<ReceiptPaymentRow>> ReadReceiptPaymentsAsync(long watchId, CancellationToken token = default)
    {
        await using var c = await OpenAsync(token);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id,WatchId,TxHash,Sender,AmountSun,BlockTimeUtc FROM ReceiptPayments WHERE WatchId=$w ORDER BY BlockTimeUtc DESC,Id DESC";
        cmd.Parameters.AddWithValue("$w", watchId);
        using var reader = await cmd.ExecuteReaderAsync(token);
        var rows = new List<ReceiptPaymentRow>();
        while (await reader.ReadAsync(token))
            rows.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5)));
        return rows;
    }

    public async Task DeleteReceiptWatchAsync(long id, CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var tx = (SqliteTransaction)await c.BeginTransactionAsync(token);
            foreach (var sql in new[] { "DELETE FROM ReceiptPayments WHERE WatchId=$id", "DELETE FROM ReceiptWatches WHERE Id=$id" })
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$id", id);
                await cmd.ExecuteNonQueryAsync(token);
            }
            await tx.CommitAsync(token);
        }
        finally { _writer.Release(); }
    }

    public async Task DeleteAllReceiptWatchesAsync(CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var tx = (SqliteTransaction)await c.BeginTransactionAsync(token);
            foreach (var sql in new[] { "DELETE FROM ReceiptPayments", "DELETE FROM ReceiptWatches" })
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(token);
            }
            await tx.CommitAsync(token);
        }
        finally { _writer.Release(); }
    }

    public DisbursementOptions Settings()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Value FROM Meta WHERE Key='Options'";
        if (cmd.ExecuteScalar() is not string json) return new();
        try { return DisbursementOptions.Validate(JsonSerializer.Deserialize<DisbursementOptions>(json) ?? new()); }
        catch (FormatException) { return new(); }
        catch (JsonException) { return new(); }
    }

    public async Task SaveSettingsAsync(DisbursementOptions options, CancellationToken token = default)
    {
        options = DisbursementOptions.Validate(options);
        var json = JsonSerializer.Serialize(options);
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO Meta VALUES('Options',$json) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
            cmd.Parameters.AddWithValue("$json", json);
            await cmd.ExecuteNonQueryAsync(token);
        }
        finally { _writer.Release(); }
    }

    /// <summary>最近一次扫描循环的运行状态，便于界面展示引擎是否健康。</summary>
    public string EngineStatus
    {
        get
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Value FROM Meta WHERE Key='EngineStatus'";
            return (string?)cmd.ExecuteScalar() ?? "";
        }
    }

    public async Task SetEngineStatusAsync(string status, CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO Meta VALUES('EngineStatus',$status) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
            cmd.Parameters.AddWithValue("$status", status);
            await cmd.ExecuteNonQueryAsync(token);
        }
        finally { _writer.Release(); }
    }

    private const string SelectOne = """
        SELECT Id,ObservationId,WatchLabel,CAddress,BAddress,ObservedSun,AmountSun,AmountMode,State,Error,
               MatchedAddress,KeyReference,MatchedSuffix,MatchedRegisteredUtc,FirstHash,SecondHash,FeeHash,FirstAmountSun,
               MainAddress,RentNote,FirstFeeSun,FirstNetUsage,SecondFeeSun,SecondNetUsage,FirstEnergyUsage,SecondEnergyUsage,
               CreatedUtc,ConfirmedUtc,FirstBroadcastUtc,FirstConfirmedUtc,SecondBroadcastUtc,CompletedUtc,UpdatedUtc,
               COALESCE((SELECT RetryCount FROM DisbursementRetries WHERE TaskId=Id),0),
               COALESCE((SELECT NextRetryUtc FROM DisbursementRetries WHERE TaskId=Id),0),
               COALESCE((SELECT LastError FROM DisbursementRetries WHERE TaskId=Id),'')
        FROM Disbursements
        """;

    private static DisbursementRow Read(DbDataReader r) => new(
        r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4),
        UsdtAmount.FromSun(r.GetInt64(5)), UsdtAmount.FromSun(r.GetInt64(6)), (DisbursementAmountMode)r.GetInt64(7),
        (DisbursementState)r.GetInt64(8), r.GetString(9), r.GetString(10), r.GetString(11),
        r.GetInt32(12), r.GetInt64(13), r.GetString(14), r.GetString(15),
        r.GetInt64(26), r.GetInt64(27), r.GetInt64(28), r.GetInt64(29), r.GetInt64(30), r.GetInt64(31), r.GetInt64(32),
        r.GetString(16), r.GetInt64(17), r.GetString(18), r.GetString(19), r.GetInt64(20), r.GetInt64(21), r.GetInt64(22), r.GetInt64(23),
        r.GetInt64(24), r.GetInt64(25), r.GetInt32(33), r.GetInt64(34), r.GetString(35))
        { LastWalletCheck = TaskWalletAudit.Read(r, 36) };

    private async Task UpdateAsync(long id, CancellationToken token, string sql, Action<SqliteCommand> add)
    {
        await _writer.WaitAsync(token);
        try
        {
            await using var c = await OpenAsync(token);
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql + ";SELECT changes();";
            add(cmd);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) != 1)
                throw new InvalidOperationException("代付任务状态已变化，本次更新未生效；请刷新后重试");
        }
        finally { _writer.Release(); }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken token)
    {
        var c = new SqliteConnection(_connection);
        try
        {
            await c.OpenAsync(token);
            using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL;"; await cmd.ExecuteNonQueryAsync(token);
            return c;
        }
        catch { await c.DisposeAsync(); throw; }
    }
}

/// <summary>匹配地址收款观察的名单行（ObserveUntil = CreatedUtc + WatchHours）。</summary>
public sealed record ReceiptWatchRow(long Id, string Address, string Label, long CreatedUtc, int WatchHours, long LastCheckedUtc)
{
    public DateTimeOffset ObserveUntil => DateTimeOffset.FromUnixTimeMilliseconds(CreatedUtc).AddHours(WatchHours);
    public bool Active => DateTimeOffset.UtcNow < ObserveUntil;
    public string RemainingText
    {
        get
        {
            var left = ObserveUntil - DateTimeOffset.UtcNow;
            return left <= TimeSpan.Zero ? "已结束" : left.TotalHours >= 1 ? $"剩余 {left.TotalHours:0.#} 小时" : $"剩余 {left.TotalMinutes:0} 分钟";
        }
    }
    public string CreatedText => DateTimeOffset.FromUnixTimeMilliseconds(CreatedUtc).ToLocalTime().ToString("MM-dd HH:mm");
}

/// <summary>观察到的收款明细（付款方、金额、区块时间）。</summary>
public sealed record ReceiptPaymentRow(long Id, long WatchId, string TxHash, string Sender, long AmountSun, long BlockTimeUtc)
{
    public string AmountText => UsdtAmount.SunText(AmountSun);
    public string TimeText => DateTimeOffset.FromUnixTimeMilliseconds(BlockTimeUtc).ToLocalTime().ToString("MM-dd HH:mm:ss");
}
