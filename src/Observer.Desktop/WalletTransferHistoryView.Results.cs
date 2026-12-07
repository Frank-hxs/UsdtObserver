using System.Globalization;
using System.IO;
using System.Windows.Input;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed record TaskTransferResult(long Id, DisbursementState State, string Recipient, long AmountSun,
    long UpdatedUtc, string Error, string FirstHash, string SecondHash, string FeeHash,
    long FirstBroadcastUtc, long FirstConfirmedUtc, long SecondBroadcastUtc,
    string MainAddress = "", string MatchedAddress = "", string RentNote = "",
    long FirstFeeSun = 0, long FirstNetUsage = 0, long SecondFeeSun = 0, long SecondNetUsage = 0,
    long FirstEnergyUsage = 0, long SecondEnergyUsage = 0, string RentalEvidence = "")
{
    public TaskWalletCheck? LastWalletCheck { get; init; }
    private static string Trx(long sun) => UsdtAmount.SunText(sun);
    private static string Short(string address) => address.Length <= 14 ? address : address[..7] + "…" + address[^6..];
    /// <summary>结构化租赁凭据：预计报价与平台实付（取回执凭据，不读日志文案）。</summary>
    public string RentSummary
    {
        get
        {
            if (RentalEvidence.Length == 0) return "";
            long quoted = 0, paid = 0;
            var count = 0;
            foreach (var item in RentalEvidence.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = item.Split(':');
                if (parts.Length != 2) continue;
                if (long.TryParse(parts[0], out var q)) quoted += q;
                if (long.TryParse(parts[1], out var p)) paid += p;
                count++;
            }
            return count == 0 ? "" :
                $"预计 {UsdtAmount.SunText(quoted)} TRX，实付 {UsdtAmount.SunText(paid)} TRX（{count} 单凭据）";
        }
    }
    /// <summary>列表行显示的转账路径：主钱包 → 匹配地址 → C。</summary>
    public string PathSummary => MatchedAddress.Length == 0
        ? Recipient : $"{Short(MainAddress)} → {Short(MatchedAddress)} → {Short(Recipient)}";
    private string PathLine => MatchedAddress.Length == 0
        ? "" : $"路径　{Wallet(MainAddress)} → 匹配地址 {MatchedAddress} → C {Recipient}";
    private static string Wallet(string address) => address.Length == 0 ? "主钱包（未记录）" : "主钱包 " + address;
    private string FirstCostLine => FirstFeeSun > 0 || FirstNetUsage > 0
        ? $"第一笔实付 {Trx(FirstFeeSun)} TRX · 带宽 {FirstNetUsage:N0} 字节 · 能量 {FirstEnergyUsage:N0}" : "";
    private string SecondCostLine => SecondFeeSun > 0 || SecondNetUsage > 0
        ? $"第二笔实付 {Trx(SecondFeeSun)} TRX · 带宽 {SecondNetUsage:N0} 字节 · 能量 {SecondEnergyUsage:N0}" : "";
    private bool HasSubmission => FirstHash.Length > 0 || SecondHash.Length > 0 || FeeHash.Length > 0
        || FirstBroadcastUtc > 0 || SecondBroadcastUtc > 0;
    public string ResultText => State switch
    {
        DisbursementState.Completed => "成功",
        DisbursementState.ManualReview => "待核实",
        DisbursementState.Failed when Error.StartsWith("第一笔链上执行失败", StringComparison.Ordinal) => "第一笔链上失败",
        DisbursementState.Failed when FirstConfirmedUtc > 0 && Error.StartsWith("第二笔链上执行失败", StringComparison.Ordinal) => "第一笔已确认，第二笔链上失败",
        DisbursementState.Failed when FirstConfirmedUtc > 0 && Error.StartsWith("第二笔广播被节点拒绝", StringComparison.Ordinal) => "第一笔已确认，第二笔被拒绝",
        _ when FirstConfirmedUtc > 0 => "部分已确认",
        DisbursementState.FirstPending or DisbursementState.SecondPending => "等待回执",
        DisbursementState.Paying => HasSubmission ? "等待回执" : "处理中",
        _ when HasSubmission => "待核实",
        DisbursementState.Failed => "失败",
        DisbursementState.InsufficientFunds or DisbursementState.FeeShortage => "未提交",
        DisbursementState.Cancelled => "已取消",
        _ => "待核实"
    };
    public string AmountText => UsdtAmount.SunText(AmountSun);
    public string UpdatedTime => UpdatedUtc > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(UpdatedUtc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "—";
    private bool FeeValidationRejected => Error == "费用补充被节点拒绝：节点拒绝合约调用（CONTRACT_VALIDATE_ERROR）";
    public string Note => FeeValidationRejected ? "TRX 费用补充请求未通过节点校验（CONTRACT_VALIDATE_ERROR）。该记录仅保留了错误码。" :
        Error.Length > 0 ? Error : State switch
    {
        DisbursementState.InsufficientFunds => "余额预检未通过",
        DisbursementState.FeeShortage => "手续费预检未通过",
        DisbursementState.Failed when !HasSubmission && FirstConfirmedUtc == 0 => "未记录失败原因",
        DisbursementState.ManualReview => "需要核对链上回执",
        DisbursementState.Completed => "两笔转账均已取得链上确认",
        _ => ""
    };
    public string Details => string.Join("\n", new[]
    {
        $"任务 #{Id}　{ResultText}　{UpdatedTime}", PathLine, $"收款地址　{Recipient}",
        LastWalletCheck is { } check ? "任务核验主钱包　" + check.Description : "",
        !HasSubmission && FirstConfirmedUtc == 0 && (State is DisbursementState.Failed or DisbursementState.InsufficientFunds
            or DisbursementState.FeeShortage or DisbursementState.Cancelled) ? "台账未记录已受理的交易哈希" : "",
        FirstConfirmedUtc > 0 ? "第一笔已有确认记录" : "",
        FirstCostLine, SecondCostLine, RentSummary.Length > 0 ? "能量方案　" + RentSummary : RentNote.Length > 0 ? "能量方案　" + RentNote : "",
        FirstHash.Length > 0 ? "第一笔哈希　" + FirstHash : "",
        SecondHash.Length > 0 ? "第二笔哈希　" + SecondHash : "",
        FeeHash.Length > 0 ? "费用交易哈希　" + FeeHash : "", Note,
        FeeValidationRejected ? "原始记录　" + Error : ""
    }.Where(line => line.Length > 0));
}

/// <summary>代付记录的状态筛选：States 为 null 表示全部。</summary>
public sealed record TaskHistoryFilter(string Label, DisbursementState[]? States);

public sealed class TaskTransferHistoryViewModel : BindableModel
{
    public static readonly IReadOnlyList<TaskHistoryFilter> Filters =
    [
        new("全部", null),
        new("成功", [DisbursementState.Completed]),
        new("失败", [DisbursementState.Failed, DisbursementState.InsufficientFunds, DisbursementState.FeeShortage]),
        new("执行中", [DisbursementState.Paying, DisbursementState.FirstPending, DisbursementState.SecondPending]),
        new("待核实", [DisbursementState.ManualReview]),
        new("已取消", [DisbursementState.Cancelled])
    ];
    private string _error = "";
    private TaskTransferResult? _selected;
    private volatile TaskHistoryFilter _filter = Filters[0];
#if !MONITORING_EDITION
    private volatile bool _historyIndexReady;
#endif
    public string DatabasePath { get; }
    public CursorList<TaskTransferResult,WalletTransferKey> Pages { get; }
    public ICommand RefreshCommand { get; }
    public IReadOnlyList<TaskHistoryFilter> FilterChoices => Filters;
    public TaskHistoryFilter Filter
    {
        get => _filter;
        set
        {
            if (ReferenceEquals(_filter, value) || value == null) return;
            _filter = value;
            Notify(nameof(Filter));
            Selected = null;
            _ = Pages.FirstAsync();
        }
    }
    public TaskTransferResult? Selected { get => _selected; set => Set(ref _selected, value); }
    public string Error { get => _error; private set { Set(ref _error, value); Notify(nameof(ShowEmpty)); } }
    public bool ShowEmpty => Pages.Rows.Count == 0 && !Pages.IsLoading && Error.Length == 0;

    public TaskTransferHistoryViewModel(string path)
    {
        DatabasePath = path;
        Pages = new(WalletTransferKey.First, ReadAsync, row => new(row.UpdatedUtc, row.Id), _ => Error = "读取代付记录失败，请检查任务台账后刷新。", 25);
        long? selectedId = null;
        Pages.Applying += () => selectedId = Selected?.Id;
        Pages.Applied += () => Selected = Pages.Rows.FirstOrDefault(row => row.Id == selectedId);
        Pages.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Pages.IsLoading) or nameof(Pages.Rows)) Notify(nameof(ShowEmpty));
        };
        RefreshCommand = new AsyncCommand(Pages.FirstAsync, _ => Error = "读取代付记录失败，请重试。");
    }

    private async Task<IReadOnlyList<TaskTransferResult>> ReadAsync(WalletTransferKey before, int take, CancellationToken token)
    {
        var rows = await Task.Run(() => Read(before, take, token), token);
        if (!token.IsCancellationRequested) Error = "";
        return rows;
    }

    private IReadOnlyList<TaskTransferResult> Read(WalletTransferKey before, int take, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var states = _filter.States;
        try { File.GetAttributes(DatabasePath); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2 }.ToString());
        db.Open();
#if !MONITORING_EDITION
        if (!_historyIndexReady) _historyIndexReady = TaskTransferHistoryQuery.PrepareIndex(db, token);
#endif
        using var budget = new QueryBudget(db, token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('Disbursements') WHERE name='FeeHash')";
        var hasFeeColumn = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('Disbursements') WHERE name='MainAddress')";
        var hasDetail = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='TaskExpenseEvidence')";
        var hasExpense = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
        cmd.CommandText = TaskTransferHistoryQuery.PageSql(hasFeeColumn, hasDetail, TaskWalletAudit.Exists(db), states, hasExpense);
        cmd.Parameters.AddWithValue("$beforeTime", before.TimeUtc);
        cmd.Parameters.AddWithValue("$beforeId", before.Id);
        cmd.Parameters.AddWithValue("$take", take);
        using var reader = cmd.ExecuteReader();
        List<TaskTransferResult> rows = [];
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            rows.Add(new(reader.GetInt64(0), (DisbursementState)reader.GetInt32(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.GetString(8), reader.GetInt64(9), reader.GetInt64(10), reader.GetInt64(11),
                reader.GetString(12), reader.GetString(13), reader.GetString(14),
                reader.GetInt64(15), reader.GetInt64(16), reader.GetInt64(17), reader.GetInt64(18),
                reader.GetInt64(19), reader.GetInt64(20), hasExpense && !reader.IsDBNull(21) ? reader.GetString(21) : "")
                { LastWalletCheck = TaskWalletAudit.Read(reader, hasExpense ? 22 : 21) });
        }
        return rows;
    }
}
