using System.Data;
using System.Text.Json;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class MySqlMainWalletStore
{
    private sealed record SavedPreference(string Address, long EffectiveUtc, bool Automatic);

    private static SavedPreference? DecodePreference(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try
        {
            var value = JsonSerializer.Deserialize<SavedPreference>(text);
            return value is { Address.Length: 34, EffectiveUtc: > 0 and <= 253402300799999 } ? value : null;
        }
        catch (JsonException) { return null; }
    }

    public Task<OutgoingWalletPreference> OutgoingPreferenceAsync(CancellationToken token = default) =>
        ResolvePreferenceAsync(null, token);

    public Task<OutgoingWalletPreference> SetOutgoingPreferenceAsync(string address, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        try { _ = TronAddress.ToHex(address); }
        catch (FormatException) { throw new MainWalletException("WalletNotEligible"); }
        return ResolvePreferenceAsync(address, token);
    }

    public Task<OutgoingWalletPreference> DeleteAsync(MainWalletEntry wallet, CancellationToken token = default)
    {
        if (wallet.Id <= 0 || wallet.Chain != Chain.Tron || wallet.ImportedUtc <= 0)
            throw new MainWalletException("WalletNotFound");
        return ResolvePreferenceAsync(null, token, wallet);
    }

    private Task<OutgoingWalletPreference> ResolvePreferenceAsync(string? requested, CancellationToken token,
        MainWalletEntry? remove = null) => RunAsync(async () =>
    {
        var context = Resolve(_baseVaultPath);
        await using var db = context.CreateConnection(context.Database);
        if (!await OpenExistingAsync(db, token).ConfigureAwait(false) || !await VerifyExistingAsync(db, token, fullStructure: remove != null).ConfigureAwait(false))
        {
            if (remove != null) throw new MainWalletException("WalletNotFound");
            if (requested != null) throw new MainWalletException("WalletNotEligible");
            return OutgoingWalletPreference.None;
        }

        // Share the preference with clients using this pair of databases without changing the main-wallet backup format.
        db.ChangeDatabase(context.Registration.Options.MonitorDatabase);
        if (!MySqlSchema.IsManaged(db, RelationalStoreRole.Monitor)) throw new MainWalletException("SchemaRejected");
        var scope = "DefaultOutgoingWallet." + context.Database;
        var walletTable = MySqlSchema.Quote(context.Database) + ".`MainWallets`";
        // A configured client only reads the indexed wallet and one setting during periodic refresh.
        if (requested == null && remove == null)
        {
            await using var cached = db.CreateCommand();
            cached.CommandText = $"""
                SELECT w.Id,w.Chain,w.Address,w.Label,TRUE,w.ImportedUtc,s.`Value`
                FROM Settings s JOIN {walletTable} w ON w.Chain=2 AND
                    w.Address=JSON_UNQUOTE(JSON_EXTRACT(IF(JSON_VALID(s.`Value`),s.`Value`,NULL),'$.Address'))
                WHERE s.`Key`=@scope AND w.PrivateKeyHex IS NOT NULL
                """;
            cached.Parameters.AddWithValue("@scope", scope);
            await using var reader = await cached.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (await reader.ReadAsync(token).ConfigureAwait(false) && DecodePreference(reader.GetString(6)) is { } previous)
                return new OutgoingWalletPreference(previous.Automatic ? OutgoingWalletSelection.Automatic : OutgoingWalletSelection.Manual,
                    ReadEntry(reader), previous.EffectiveUtc);
        }
        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, token).ConfigureAwait(false);
        await using var preference = db.CreateCommand(); preference.Transaction = transaction;
        preference.Parameters.AddWithValue("@scope", scope);
        preference.CommandText = "INSERT INTO Settings(`Key`,`Value`) VALUES(@scope,'') ON DUPLICATE KEY UPDATE `Key`=`Key`";
        await preference.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        preference.CommandText = "SELECT `Value` FROM Settings WHERE `Key`=@scope FOR UPDATE";
        var text = (string?)await preference.ExecuteScalarAsync(token).ConfigureAwait(false);
        var saved = DecodePreference(text);

        if (remove != null)
        {
            // The preference lock serializes removal with other clients choosing a default.
            // A stale confirmation must never remove a later import of the same address.
            await using var deletion = db.CreateCommand();
            deletion.Transaction = transaction;
            deletion.CommandText = $"DELETE FROM {walletTable} WHERE Id=@id AND Chain=2 AND Address=@address AND ImportedUtc=@imported";
            deletion.Parameters.AddWithValue("@id", remove.Id);
            deletion.Parameters.AddWithValue("@address", remove.Address);
            deletion.Parameters.AddWithValue("@imported", remove.ImportedUtc);
            if (await deletion.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                throw new MainWalletException("WalletNotFound");
        }

        async Task<List<MainWalletEntry>> CandidatesAsync(string? address)
        {
            await using var cmd = db.CreateCommand(); cmd.Transaction = transaction;
            cmd.CommandText = "SELECT Id,Chain,Address,Label,TRUE,ImportedUtc FROM " + walletTable +
                " WHERE Chain=2 AND PrivateKeyHex IS NOT NULL" +
                (address == null ? " ORDER BY Id LIMIT 2" : " AND Address=@address LIMIT 1");
            if (address != null) cmd.Parameters.AddWithValue("@address", address);
            await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            List<MainWalletEntry> rows = [];
            while (await reader.ReadAsync(token).ConfigureAwait(false)) rows.Add(ReadEntry(reader));
            return rows;
        }

        MainWalletEntry? chosen = null;
        if ((requested ?? saved?.Address) is { } candidate)
            chosen = (await CandidatesAsync(candidate).ConfigureAwait(false)).SingleOrDefault();
        if (requested != null && chosen == null) throw new MainWalletException("WalletNotEligible");
        var mode = OutgoingWalletSelection.NoEligibleWallet;
        if (chosen == null)
        {
            var candidates = await CandidatesAsync(null).ConfigureAwait(false);
            if (candidates.Count == 1) chosen = candidates[0];
            else if (candidates.Count > 1) mode = OutgoingWalletSelection.ChooseWallet;
        }
        SavedPreference? next = null;
        if (chosen != null)
        {
            bool automatic = requested == null && (saved == null || chosen.Address != saved.Address || saved.Automatic);
            mode = automatic ? OutgoingWalletSelection.Automatic : OutgoingWalletSelection.Manual;
            if (saved != null && chosen.Address == saved.Address && saved.Automatic == automatic) next = saved;
            else
            {
                preference.CommandText = "SELECT TIMESTAMPDIFF(MICROSECOND,'1970-01-01',UTC_TIMESTAMP(3)) DIV 1000";
                long now = Convert.ToInt64(await preference.ExecuteScalarAsync(token).ConfigureAwait(false));
                next = new(chosen.Address, now, automatic);
            }
        }
        if (saved != next || next == null && !string.IsNullOrEmpty(text))
        {
            preference.CommandText = "UPDATE Settings SET `Value`=@value WHERE `Key`=@scope";
            preference.Parameters.AddWithValue("@value", next == null ? "" : JsonSerializer.Serialize(next));
            await preference.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return new OutgoingWalletPreference(mode, chosen, next?.EffectiveUtc ?? 0);
    }, token);
}
