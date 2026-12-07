using System.Text.Json;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

internal enum RentalStatus { Sending, Unknown, Pending, Delegated, Completed, Failed, Released }

internal sealed record RentalAttempt(Guid AttemptId, Guid PaymentId, string Owner, long Energy, decimal Price,
    DateTimeOffset Started, RentalStatus Status, string OrderId = "",
    string Account = "", long? ChargedSun = null)
{
    internal bool Unresolved => Status is RentalStatus.Sending or RentalStatus.Unknown or RentalStatus.Pending;
}

internal sealed class RentalIssue(string message) : Exception(message);

// Persist the order intent across clients before purchasing and retain it if the response is lost.
internal sealed class RentalJournal(string monitorPath, string owner, string keyPrefix)
{
    internal sealed record Snapshot(string Raw, RentalAttempt? Attempt);
    private string Key => keyPrefix + "." + owner;

    private async Task<MySqlConnection> OpenAsync(CancellationToken ct)
    {
        if (!StorageRegistry.TryGet(monitorPath, out var target) || target.Role != RelationalStoreRole.Monitor)
            throw new RentalIssue("请先连接主程序的 MySQL，租赁订单需保存到当前监控库。");
        var options = new MySqlConnectionStringBuilder(target.ConnectionString) { Database = target.DatabaseName };
        var db = new MySqlConnection(options.ConnectionString);
        try { await db.OpenAsync(ct).ConfigureAwait(false); return db; }
        catch { await db.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal async Task<Snapshot> ReadAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct).ConfigureAwait(false);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT `Value` FROM Settings WHERE `Key`=@key";
        command.Parameters.AddWithValue("@key", Key);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not string raw) return new("", null);
        var attempt = JsonSerializer.Deserialize<RentalAttempt>(raw);
        if (attempt == null || attempt.Owner != owner || attempt.AttemptId == Guid.Empty || !Enum.IsDefined(attempt.Status))
            throw new RentalIssue("数据库中的租赁记录无法核对，请检查后再下单。");
        return new(raw, attempt);
    }

    internal async Task<Snapshot> ReplaceAsync(Snapshot before, RentalAttempt next, CancellationToken ct)
    {
        if (next.Owner != owner) throw new InvalidOperationException();
        var raw = JsonSerializer.Serialize(next);
        await using var db = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = before.Attempt == null
            ? "INSERT INTO Settings (`Key`,`Value`) VALUES (@key,@value)"
            : "UPDATE Settings SET `Value`=@value WHERE `Key`=@key AND BINARY `Value`=BINARY @before";
        command.Parameters.AddWithValue("@key", Key);
        command.Parameters.AddWithValue("@value", raw);
        if (before.Attempt != null) command.Parameters.AddWithValue("@before", before.Raw);
        const string changed = "另一窗口已更新这笔租赁，请刷新订单。";
        try
        {
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) throw new RentalIssue(changed);
        }
        catch (MySqlException e) when (e.Number == 1062) { throw new RentalIssue(changed); }
        if (before.Attempt is { } previous && previous.AttemptId != next.AttemptId)
        {
            using var archive = db.CreateCommand();
            archive.Transaction = transaction;
            archive.CommandText = "INSERT INTO Settings (`Key`,`Value`) VALUES (@key,@value)";
            archive.Parameters.AddWithValue("@key", keyPrefix + "Archive." + previous.AttemptId.ToString("N"));
            archive.Parameters.AddWithValue("@value", before.Raw);
            await archive.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new(raw, next);
    }

    // Persist evidence of a possibly charged request even if its initiating window has closed.
    internal async Task<Snapshot> SaveReceiptAsync(Snapshot before, RentalAttempt next)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        return await ReplaceAsync(before, next, deadline.Token).ConfigureAwait(false);
    }
}
