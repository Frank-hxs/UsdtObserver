using System.IO;
using System.Net.Http;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed record DisbursementPaymentWiring(DirectPaymentService Direct, DisbursementPaymentService Service);

public sealed partial class ShellViewModel
{
    private MySqlMainWalletStore? _mainWalletStore;
    private WalletVaultStore? _vault;

    private DisbursementViewModel CreateDisbursements(WalletVaultStore vault, string vaultPath)
    {
        _vault = vault;
        var ledger = new DisbursementStore(Path.Combine(Path.GetDirectoryName(_store.DatabasePath)!, "disbursements.db"));
        ledger.Initialize();
        var model = new DisbursementViewModel(_store, ledger, this, WalletCatalog.SearchBestMatchAsync);
        // 任务级自动恢复监控（30 秒一轮、最多 3 次重试），列表状态实时更新。
        _supervisor = new DisbursementSupervisor(ledger, CreateDisbursementPayment,
            () => _store.Connection(Chain.Tron), new TronTransferClient(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }),
            () => { if (SelectedTab == ShellTabs.Disbursement) _ = model.RefreshAsync(); });
        _supervisor.Start();
        return model;
    }

    private DisbursementSupervisor? _supervisor;

    /// <summary>
    /// 组装一次两跳执行所需的支付服务。需要 MySQL 主钱包库与直付配置（与「转账记录」同一套）；
    /// 任一不满足时返回 null，观察登记不受影响。
    /// </summary>
    internal DisbursementPaymentWiring? CreateDisbursementPayment(DisbursementRow row)
    {
        if (_vault == null) return null;
        var vaultPath = Path.Combine(Path.GetDirectoryName(WalletCatalog.DatabasePath)!, "wallet-vault.db");
        if (!StorageRegistry.TryGet(vaultPath, out var target) || target.Role != RelationalStoreRole.PlainVault)
            return null;
        var history = WalletHistoryStore.ForMainWallets(vaultPath);
        if (history == null || _probe == null) return null;
        _mainWalletStore ??= new MySqlMainWalletStore(vaultPath);
        var direct = new DirectPaymentService(_mainWalletStore, history, () => _store.Connection(Chain.Tron),
            _probe, _engine.ReadOnlyRequests) { ActivityLog = message => App.LogActivity($"代付任务 #{row.Id} · {message}") };
        var ledger = new DisbursementStore(Path.Combine(Path.GetDirectoryName(_store.DatabasePath)!, "disbursements.db"));
        DisbursementPaymentService service;
        try
        {
            var transfers = new TronTransferClient(new HttpClient { Timeout = TimeSpan.FromSeconds(20) });
            // 匹配地址的私钥按钱包分片路由读取（先按地址哈希定位分片，未命中再全分片兜底扫描）。
            // 核对本地租赁台账后才能再支出。
            var rental = new CatFeeDisbursementRental(new ApplicationPaths(AppContext.BaseDirectory), CatFeeApi.Live,
                message => App.LogActivity($"代付任务 #{row.Id} · {message}"));
            service = new DisbursementPaymentService(direct, _mainWalletStore, ledger,
                token => MySqlPlainWalletStore.ReadPrivateKeyByAddressAcrossShardsAsync(vaultPath, row.MatchedAddress, token), transfers,
                rental.QuoteAsync, rental.RentAsync, rental.CheckLedgerAsync, platformActivates: true)
            {
                ActivityLog = message => App.LogActivity($"代付任务 #{row.Id} · {message}")
            };
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return null;
        }
        return new(direct, service);
    }
}
