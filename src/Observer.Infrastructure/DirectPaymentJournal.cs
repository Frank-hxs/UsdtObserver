using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class WalletHistoryStore
{
    private const string SelectPayments = """
        SELECT Id,RequestId,CreatedUtc,OwnerAddress,Recipient,AmountSun,FeeLimitSun,TxHash,State,Detail FROM DirectPayments
        """;

    public async Task<IReadOnlyList<DirectPaymentRecord>> DirectPageAsync(long beforeId, int take, CancellationToken token)
    {
        await using var db = await Journal.OpenAsync(token).ConfigureAwait(false);
        using var query = db.CreateCommand();
        query.CommandText = SelectPayments + " WHERE Id<@before ORDER BY Id DESC LIMIT @take";
        query.Parameters.AddWithValue("@before", beforeId);
        query.Parameters.AddWithValue("@take", Math.Clamp(take, 1, 101));
        List<DirectPaymentRecord> records = [];
        using (var reader = await query.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false)) records.Add(ReadPayment(reader));
        await ApplyKnownReceiptsAsync(db, records, token).ConfigureAwait(false);
        return records;
    }

    internal async Task<DirectPaymentRecord?> FindDirectAsync(string requestId, CancellationToken token)
    {
        await using var db = await Journal.OpenAsync(token).ConfigureAwait(false);
        using var query = db.CreateCommand();
        query.CommandText = SelectPayments + " WHERE RequestId=@id";
        query.Parameters.AddWithValue("@id", requestId);
        using var reader = await query.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadPayment(reader) : null;
    }

    // Look up only pending hashes on this page. Older clients keep their original history schema and sync routine.
    private async Task ApplyKnownReceiptsAsync(DbConnection journal, List<DirectPaymentRecord> page, CancellationToken token)
    {
        var pending = page.Where(r => r.CanCheckReceipt).ToDictionary(r => r.Hash, StringComparer.Ordinal);
        if (pending.Count == 0) return;
        try
        {
            await using var history = await OpenAsync(token).ConfigureAwait(false);
            using var read = history.CreateCommand();
            var parameters = new List<string>(pending.Count);
            foreach (var hash in pending.Keys)
            {
                var name = "@hash" + parameters.Count;
                parameters.Add(name); read.Parameters.AddWithValue(name, hash);
            }
            read.CommandText = "SELECT TxHash,OwnerAddress,Recipient,RawAmount FROM WalletOutgoings WHERE TxHash IN (" + string.Join(',',parameters) + ")";
            var confirmed = new HashSet<string>(StringComparer.Ordinal);
            using var receipt = await read.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await receipt.ReadAsync(token).ConfigureAwait(false))
            {
                var row = pending[receipt.GetString(0)];
                if (receipt.GetString(1) != row.Owner || receipt.GetString(2) != row.Recipient ||
                    receipt.GetString(3) != row.AmountSun.ToString(CultureInfo.InvariantCulture)) continue;
                confirmed.Add(row.Hash);
            }
            if (confirmed.Count == 0) return;
            for (int i = 0; i < page.Count; i++)
                if (confirmed.Contains(page[i].Hash)) page[i] = page[i] with { State = DirectPaymentState.Confirmed, Detail = "" };
            using var save = journal.CreateCommand();
            parameters.Clear();
            foreach (string hash in confirmed)
            {
                var name = "@hash" + parameters.Count;
                parameters.Add(name); save.Parameters.AddWithValue(name, hash);
            }
            save.Parameters.AddWithValue("@confirmed", (long)DirectPaymentState.Confirmed);
            save.Parameters.AddWithValue("@submitted", (long)DirectPaymentState.Submitted);
            save.Parameters.AddWithValue("@unknown", (long)DirectPaymentState.AwaitingResult);
            save.CommandText = "UPDATE DirectPayments SET State=@confirmed,Detail='' WHERE State IN (@submitted,@unknown) AND TxHash IN (" + string.Join(',',parameters) + ")";
            await save.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is DbException or IOException or InvalidOperationException)
        {
            // The submitted journal and manual receipt lookup remain available if chain-history sync is offline.
        }
    }

    private static DirectPaymentRecord ReadPayment(DbDataReader r) =>
        new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetString(3),r.GetString(4),r.GetInt64(5),r.GetInt64(6),
            r.GetString(7),(DirectPaymentState)r.GetInt64(8),r.GetString(9));

    // A late broadcast response or another client must never overwrite a final receipt.
    internal async Task UpdateDirectAsync(string hash, DirectPaymentState state, string detail, CancellationToken token, bool receiptHasFees = false)
    {
        await using var db = await Journal.OpenAsync(token).ConfigureAwait(false);
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE DirectPayments SET State=@state,Detail=@detail
            WHERE TxHash=@hash AND (State=@unknown OR State=@submitted OR (State=@state AND @receiptDetail))
            """;
        command.Parameters.AddWithValue("@state", (long)state);
        command.Parameters.AddWithValue("@detail", detail);
        command.Parameters.AddWithValue("@hash", hash);
        command.Parameters.AddWithValue("@unknown", (long)DirectPaymentState.AwaitingResult);
        command.Parameters.AddWithValue("@submitted", (long)DirectPaymentState.Submitted);
        command.Parameters.AddWithValue("@receiptDetail", receiptHasFees);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

}

public sealed partial class MySqlMainWalletStore
{
    // The shared setting lock and journal row give one point of authorization across clients.
    // Only a signed transfer matching the reviewed default sender leaves this transaction.
    internal Task<SignedDirectPayment> ReserveDirectAsync(DirectPayment payment, BlockHeader block, CancellationToken token, DirectPaymentLimits? limits = null)
        => RunAsync(async () =>
    {
        var context = Resolve(_baseVaultPath);
        var settings = context.Registration.Options;
        await using var db = context.CreateConnection(settings.MonitorDatabase);
        await db.OpenAsync(token).ConfigureAwait(false);
        if (!MySqlSchema.IsManaged(db, RelationalStoreRole.Monitor)) throw new MainWalletException("SchemaRejected");
        var main = MySqlSchema.Quote(context.Database);
        var history = MySqlSchema.Quote(MySqlWalletLayout.GetDirectPaymentsDatabase(settings));
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, token).ConfigureAwait(false);
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT `Value` FROM Settings WHERE `Key`=@scope FOR UPDATE";
        command.Parameters.AddWithValue("@scope", "DefaultOutgoingWallet." + context.Database);
        var selected = DecodePreference((string?)await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        if (selected?.Address != payment.Owner) throw new MainWalletException("FundingWalletChanged");

        if (limits != null)
        {
            // All clients using this journal lock the same preference row, even after switching payer.
            // A duplicate confirmation must succeed idempotently even when the first one exhausted the limit.
            command.CommandText = $"SELECT Id FROM {history}.DirectPayments WHERE RequestId=@requestId";
            command.Parameters.AddWithValue("@requestId", payment.RequestId.ToString("N"));
            if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) != null) throw new MainWalletException("AlreadySubmitted");
            var day = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).ToUnixTimeMilliseconds();
            if (limits.UtcDayStart != day) throw new MainWalletException("SpendingDayChanged");
            command.CommandText = $"""
                SELECT COALESCE(SUM(AmountSun),0) FROM {history}.DirectPayments
                WHERE CreatedUtc>=@day AND State IN (@unknown,@submitted,@confirmed)
                """;
            command.Parameters.AddWithValue("@day", day);
            command.Parameters.AddWithValue("@unknown", (long)DirectPaymentState.AwaitingResult);
            command.Parameters.AddWithValue("@submitted", (long)DirectPaymentState.Submitted);
            command.Parameters.AddWithValue("@confirmed", (long)DirectPaymentState.Confirmed);
            var spent = Convert.ToDecimal(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if ((spent + limits.HistoricalSpentSun + payment.AmountSun) / 1_000_000m > limits.DailyUsdt)
                throw new MainWalletException("DailyLimitExceeded");
        }

        command.CommandText = $"SELECT UNHEX(PrivateKeyHex) FROM {main}.MainWallets WHERE Chain=2 AND Address=@owner FOR SHARE";
        command.Parameters.AddWithValue("@owner", payment.Owner);
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not byte[] secret)
            throw new MainWalletException("InvalidPrivateKey");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        SignedDirectPayment signed;
        try { signed = DirectPaymentTransaction.Sign(payment, block, now, secret); }
        catch (InvalidDataException) { throw new MainWalletException("ReferenceBlockInvalid"); }
        catch (ArgumentException) { throw new MainWalletException("InvalidPrivateKey"); }
        finally { CryptographicOperations.ZeroMemory(secret); }

        command.CommandText = $"""
            INSERT INTO {history}.DirectPayments(RequestId,CreatedUtc,OwnerAddress,Recipient,AmountSun,FeeLimitSun,TxHash,State,Detail)
            VALUES(@id,@time,@owner,@to,@amount,@fee,@hash,@state,'')
            """;
        command.Parameters.AddWithValue("@id", payment.RequestId.ToString("N"));
        command.Parameters.AddWithValue("@time", now);
        command.Parameters.AddWithValue("@to", payment.Recipient);
        command.Parameters.AddWithValue("@amount", payment.AmountSun);
        command.Parameters.AddWithValue("@fee", payment.FeeLimitSun);
        command.Parameters.AddWithValue("@hash", signed.Hash);
        command.Parameters.AddWithValue("@state", (long)DirectPaymentState.AwaitingResult);
        try { await command.ExecuteNonQueryAsync(token).ConfigureAwait(false); }
        catch (MySqlException ex) when (ex.Number == 1062) { throw new MainWalletException("AlreadySubmitted"); }
        await tx.CommitAsync(token).ConfigureAwait(false);
        return signed;
    }, token);
}
