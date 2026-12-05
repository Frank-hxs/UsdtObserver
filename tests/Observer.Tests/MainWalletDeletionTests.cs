using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class MainWalletDeletionTests
{
    [MySqlFact]
    public async Task RemovalAndDefaultSelectionCommitTogetherAndRejectStaleRows()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(1);
        await fixture.ReserveMainWalletDatabaseAsync();
        using (var admin = fixture.CreateConnection(""))
        {
            await admin.OpenAsync();
            using var create = admin.CreateCommand();
            create.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(fixture.MainWalletDatabase) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
            await create.ExecuteNonQueryAsync();
        }
        using var db = fixture.OpenMainWalletNative();
        MySqlSchema.Initialize(db, RelationalStoreRole.MainWallet);
        await VerifyRemovalAsync(new MySqlMainWalletStore(fixture.VaultPath), db);
    }

    internal static async Task VerifyRemovalAsync(MySqlMainWalletStore store, MySqlConnection db)
    {
        async Task<MainWalletEntry> Add(int number)
        {
            var address = TronAddress.FromHex("41" + number.ToString("x40"));
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO MainWallets(Chain,Address,Label,PrivateKeyHex,ImportedUtc) VALUES(2,@address,'test',@marker,1)";
            cmd.Parameters.AddWithValue("@address", address);
            cmd.Parameters.AddWithValue("@marker", new string('0', 64)); // Deliberately unusable key marker.
            await cmd.ExecuteNonQueryAsync();
            return new(cmd.LastInsertedId, Chain.Tron, address, "test", true, 1);
        }
        var a = await Add(1); var b = await Add(2); var c = await Add(3);
        var preference = await store.SetOutgoingPreferenceAsync(a.Address);
        var stale = await Assert.ThrowsAsync<MainWalletException>(() => store.DeleteAsync(a with { Id = b.Id }));
        Assert.Equal("WalletNotFound", stale.Code);
        Assert.Equal(preference, await store.OutgoingPreferenceAsync());
        Assert.Equal(preference, await store.DeleteAsync(c));
        var replacement = await Add(3);
        await Assert.ThrowsAsync<MainWalletException>(() => store.DeleteAsync(c));
        Assert.Contains(replacement, (await store.ReadPageAsync()).Rows);
        Assert.Equal(OutgoingWalletSelection.ChooseWallet, (await store.DeleteAsync(a)).Selection);
        var one = await store.DeleteAsync(b);
        Assert.Equal(OutgoingWalletSelection.Automatic, one.Selection);
        Assert.Equal(replacement.Id, one.Wallet?.Id);
        Assert.Equal(one, await store.OutgoingPreferenceAsync());
        Assert.Equal(OutgoingWalletSelection.NoEligibleWallet, (await store.DeleteAsync(replacement)).Selection);
        Assert.Empty((await store.ReadPageAsync()).Rows);
        Assert.Null((await store.OutgoingPreferenceAsync()).Wallet);
    }
}
