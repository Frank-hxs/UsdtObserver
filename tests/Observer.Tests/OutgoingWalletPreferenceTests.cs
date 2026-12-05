using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class OutgoingWalletPreferenceTests
{
    private static string Address(int value) => TronAddress.FromHex("41" + value.ToString("x40"));

    [MySqlFact]
    public async Task SharedPreferenceConsidersAllPagesAndOnlyEligibleImportedWallets()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(1);
        await fixture.ReserveMainWalletDatabaseAsync();
        var wallets = new MySqlMainWalletStore(fixture.VaultPath);
        Assert.Equal(OutgoingWalletSelection.NoEligibleWallet, (await wallets.OutgoingPreferenceAsync()).Selection);

        using (var admin = fixture.CreateConnection(""))
        {
            await admin.OpenAsync();
            using var command = admin.CreateCommand();
            command.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(fixture.MainWalletDatabase) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
            await command.ExecuteNonQueryAsync();
        }
        using var db = fixture.OpenMainWalletNative();
        MySqlSchema.Initialize(db, RelationalStoreRole.MainWallet);
        async Task AddAsync(int value, bool eligible)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO MainWallets(Chain,Address,Label,PrivateKeyHex,ImportedUtc) VALUES(2,@address,'fixture',@marker,1)";
            cmd.Parameters.AddWithValue("@address", Address(value));
            // Invalid all-zero fixture marker exercises eligibility without creating a spendable wallet.
            cmd.Parameters.AddWithValue("@marker", eligible ? new string('0', 64) : DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }
        for (var i = 1; i <= 51; i++) await AddAsync(i, false);
        Assert.Equal(OutgoingWalletSelection.NoEligibleWallet, (await wallets.OutgoingPreferenceAsync()).Selection);
        await AddAsync(101, true);
        var first = await wallets.OutgoingPreferenceAsync();
        Assert.Equal(OutgoingWalletSelection.Automatic, first.Selection);
        Assert.Equal(Address(101), first.Wallet?.Address);
        Assert.True(first.EffectiveUtc > 0);
        Assert.DoesNotContain((await wallets.ReadPageAsync(null, 50)).Rows, x => x.HasPrivateKey);
        await AddAsync(102, true);
        var secondClient = new MySqlMainWalletStore(fixture.VaultPath);
        Assert.Equal(first, await secondClient.OutgoingPreferenceAsync());
        var manual = await secondClient.SetOutgoingPreferenceAsync(Address(102));
        Assert.Equal(OutgoingWalletSelection.Manual, manual.Selection);
        Assert.Equal(Address(102), manual.Wallet?.Address);
        Assert.Equal(manual, await wallets.OutgoingPreferenceAsync());
        var failure = await Assert.ThrowsAsync<MainWalletException>(() => wallets.SetOutgoingPreferenceAsync(Address(1)));
        Assert.Equal("WalletNotEligible", failure.Code); Assert.Equal(manual, await wallets.OutgoingPreferenceAsync());

        using var revoke = db.CreateCommand();
        revoke.CommandText = "UPDATE MainWallets SET PrivateKeyHex=NULL WHERE Address=@address";
        revoke.Parameters.AddWithValue("@address", Address(102));
        await AddAsync(103, true);
        await revoke.ExecuteNonQueryAsync();
        var unresolved = await wallets.OutgoingPreferenceAsync();
        Assert.Equal(OutgoingWalletSelection.ChooseWallet, unresolved.Selection); Assert.Null(unresolved.Wallet);
        var shared = await Task.WhenAll(wallets.OutgoingPreferenceAsync(), secondClient.SetOutgoingPreferenceAsync(Address(103)));
        Assert.Equal(Address(103), shared[1].Wallet?.Address);
        Assert.Equal(shared[1], await wallets.OutgoingPreferenceAsync());
    }
}
