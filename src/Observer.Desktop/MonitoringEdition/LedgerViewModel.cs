using System.IO;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed record HistoricalLedgerRow(long Id, string Created, string State, string Amount, string FirstHash, string SecondHash)
{
    public TaskWalletCheck? LastWalletCheck { get; init; }
}

public sealed class DisbursementViewModel : BindableModel
{
    private const string Description = "只读显示本机历史台账中已完成或已取消的记录。";
    private readonly string _file;
    private string _status = Description;
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string TabTitle => "历史台账";
    public CursorList<HistoricalLedgerRow, long> Pages { get; }

    public DisbursementViewModel(string file)
    {
        _file = file;
        Pages = new(long.MaxValue, (key, take, token) => Task.Run(() => ReadPage(key, take, token), token),
            row => row.Id, e => { Status = "读取历史台账失败，请检查本机数据文件。"; App.Log(e); });
    }
    public Task InitializeAsync() => Task.CompletedTask;
    public void OnTabActivated()
    {
        Status = File.Exists(_file) ? Description : "本机暂无历史台账。";
        _ = Pages.RefreshAsync();
    }
    public void RequestShutdown() => Pages.Cancel();
    public Task ShutdownAsync() { Pages.Cancel(); return Task.CompletedTask; }

    private IReadOnlyList<HistoricalLedgerRow> ReadPage(long before, int take, CancellationToken token)
    {
        if (!File.Exists(_file)) return [];
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _file, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 3 }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT * FROM (SELECT Id,CreatedUtc,State,AmountSun,FirstHash,SecondHash FROM Disbursements
                WHERE State=$completed AND Id<$before ORDER BY Id DESC LIMIT $take)
            UNION ALL SELECT * FROM (SELECT Id,CreatedUtc,State,AmountSun,FirstHash,SecondHash FROM Disbursements
                WHERE State=$cancelled AND Id<$before ORDER BY Id DESC LIMIT $take)
            ORDER BY Id DESC LIMIT $take
            """;
        if (TaskWalletAudit.Exists(db)) query.CommandText = TaskWalletAudit.AddToPage(query.CommandText);
        query.Parameters.AddWithValue("$completed", (int)DisbursementState.Completed);
        query.Parameters.AddWithValue("$cancelled", (int)DisbursementState.Cancelled);
        query.Parameters.AddWithValue("$before", before);
        query.Parameters.AddWithValue("$take", take);
        token.ThrowIfCancellationRequested();
        using var cancel = token.Register(query.Cancel);
        using var reader = query.ExecuteReader();
        var rows = new List<HistoricalLedgerRow>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            rows.Add(new(reader.GetInt64(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                reader.GetInt32(2) == (int)DisbursementState.Completed ? "已完成" : "已取消",
                UsdtAmount.SunText(reader.GetInt64(3)), reader.GetString(4), reader.GetString(5))
                { LastWalletCheck = TaskWalletAudit.Read(reader, 6) });
        }
        return rows;
    }
}

public sealed partial class ShellViewModel
{
    private DisbursementViewModel CreateDisbursements(WalletVaultStore vault, string vaultPath) =>
        new(Path.Combine(Path.GetDirectoryName(_store.DatabasePath)!, "disbursements.db"));
}
