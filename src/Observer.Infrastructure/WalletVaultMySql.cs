using System.Security.Cryptography;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class WalletVaultStore
{
    private async Task CreateMySqlAsync(byte[] passwordUtf8, CancellationToken token)
    {
        var password = CopyPassword(passwordUtf8);
        try
        {
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                using var connection = Open(Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite);
                MySqlSchema.Initialize((MySqlConnection)RelationalConnection.Unwrap(connection), RelationalStoreRole.Vault, token);
                using var lease = AcquireLease();
                using var budget = new QueryBudget(connection, token, enforceReadLimit: false);
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand(); command.Transaction = transaction;
                command.CommandText = "SELECT COUNT(*) FROM VaultHeader WHERE Singleton=1";
                if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
                    throw new InvalidOperationException("钱包库已存在，请解锁原钱包库");
                var vaultId = Guid.NewGuid().ToString("N");
                var created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var salt = RandomNumberGenerator.GetBytes(32);
                var kek = Derive(password, salt, Iterations);
                try
                {
                    var check = RandomNumberGenerator.GetBytes(32); Encrypted verifier;
                    try { verifier = Encrypt(kek, check, HeaderAad(vaultId, salt, Iterations, created)); }
                    finally { CryptographicOperations.ZeroMemory(check); }
                    command.CommandText = "INSERT INTO VaultHeader VALUES(1,$id,$iterations,$salt,$nonce,$cipher,$tag,$created,0,0)";
                    command.Parameters.AddWithValue("$id", vaultId); command.Parameters.AddWithValue("$iterations", Iterations);
                    command.Parameters.AddWithValue("$salt", salt); command.Parameters.AddWithValue("$created", created); AddEncrypted(command, verifier);
                    command.ExecuteNonQuery(); token.ThrowIfCancellationRequested();
                    if (lease is StorageBackend.IVerifiedLease verified) verified.VerifyHeld();
                    transaction.Commit();
                }
                finally { CryptographicOperations.ZeroMemory(kek); }
            }, token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private async Task BackupMySqlAsync(string target, CancellationToken token)
    {
        EnsureExists(); using var lease = AcquireLease();
        using var connection = Open(Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly);
        await MySqlSnapshot.ExportAsync((MySqlConnection)RelationalConnection.Unwrap(connection), RelationalStoreRole.Vault, target, token).ConfigureAwait(false);
    }
}
