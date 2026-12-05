using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

/// <summary>Edits a future connection profile without changing the active storage registry.</summary>
public partial class MySqlSettingsWindow : Window
{
    private enum Operation { Test, Initialize, Save }
    private sealed record TargetRow(string Title, string Status, string Detail, Brush StatusBrush);
    private static readonly Regex SchemaName = new("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly string _activeProfilePath;
    private readonly bool _walletPlaintext;
    private readonly MySqlConnectionSetupService _service;
    private CancellationTokenSource? _operation;
    private Operation? _activeKind;
    private Task _runningTask = Task.CompletedTask;
    private bool _closeRequested, _closed, _loading = true;
    private string _passwordSource = "";
    private bool _credentialProfileInvalid;
    private MySqlStorageOptions? _fixedLayoutOptions;

    public MySqlSettingsWindow(string activeProfilePath, bool walletPrivateKeysPlaintext = true, string? initialMessage = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(activeProfilePath);
        _activeProfilePath = Path.GetFullPath(activeProfilePath); _walletPlaintext = walletPrivateKeysPlaintext;
        _service = new MySqlConnectionSetupService(_activeProfilePath);
        PendingProfilePath = MySqlStorageConfiguration.PendingPathFor(_activeProfilePath);
        InitializeComponent();
        var availableHeight = Math.Max(360, SystemParameters.WorkArea.Height - 40);
        MinHeight = Math.Min(620, availableHeight); MaxHeight = availableHeight; Height = Math.Min(860, availableHeight);
        MySqlPendingPath.Text = PendingProfilePath;
        MySqlWalletMode.Text = _walletPlaintext ? "钱包库继续使用当前的明文私钥存储方式。" : "钱包库继续使用当前的加密私钥存储方式。";
        LoadSavedFields();
        _loading = false;
        UpdateShardPreview();
        if (!string.IsNullOrWhiteSpace(initialMessage)) MySqlConnectionStatus.Text = initialMessage;
        Closing += Window_Closing;
        Closed += (_, _) => { _closed = true; MySqlPasswordInput.Clear(); };
        Loaded += (_, _) => MySqlHostInput.Focus();
    }

    public bool IsBusy => _operation != null;
    public Task CurrentOperation => _runningTask;
    public string StatusText => MySqlConnectionStatus.Text;
    public bool SavedPending { get; private set; }
    public string PendingProfilePath { get; }
    public MySqlStorageOptions? PendingOptions { get; private set; }

    public Task TestConnectionAsync() => StartAsync(Operation.Test);
    public Task InitializeEmptyDatabasesAsync() => StartAsync(Operation.Initialize);
    public Task SavePendingConfigurationAsync() => StartAsync(Operation.Save);
    public void RequestCancellation() => _operation?.Cancel();

    private void LoadSavedFields()
    {
        var current = ReadPublicOptions(_activeProfilePath);
        var pending = ReadPublicOptions(PendingProfilePath);
        MySqlCurrentSummary.Text = current == null ? File.Exists(_activeProfilePath) ? "当前配置无法读取，可在下方重新填写。" : "尚无已保存的 MySQL 配置。" : Describe(current);
        MySqlPendingSummary.Text = pending == null ? File.Exists(PendingProfilePath) ? "待生效文件无法读取，重新保存可修正。" : "尚无待生效配置。" : Describe(pending);
        MySqlStorageOptions? initial;
        try { initial = _service.ReadSavedOptions(); }
        catch (Exception) { initial = pending ?? current; }
        initial ??= new("127.0.0.1", 3306, "", "usdt_observer", "usdt_wallet_catalog", "usdt_wallet_vault", _walletPlaintext);
        MySqlHostInput.Text = initial.Server; MySqlPortInput.Text = initial.Port.ToString(CultureInfo.InvariantCulture); MySqlUserInput.Text = initial.UserId;
        MySqlMonitorDatabaseInput.Text = initial.MonitorDatabase; MySqlCatalogDatabaseInput.Text = initial.CatalogDatabase; MySqlWalletDatabaseInput.Text = initial.VaultDatabase;
        MySqlWalletShardCountInput.Text = initial.WalletShardCount.ToString(CultureInfo.InvariantCulture);
        MySqlWalletBatchSizeInput.Text = initial.WalletGenerationBatchSize.ToString(CultureInfo.InvariantCulture);
        MySqlWalletConcurrencyInput.Text = initial.WalletWriteConcurrency.ToString(CultureInfo.InvariantCulture);
        MySqlWalletBatchDelayInput.Text = initial.WalletBatchDelayMilliseconds.ToString(CultureInfo.InvariantCulture);
        _fixedLayoutOptions = current is { WalletShardCount: > 1 } ? current : pending is { WalletShardCount: > 1 } ? pending : null;
        MySqlWalletShardCountInput.IsReadOnly = !_walletPlaintext;
        _passwordSource = pending != null ? "待生效配置" : current != null ? "当前生效配置" : "";
        _credentialProfileInvalid = pending == null && current == null && (File.Exists(PendingProfilePath) || File.Exists(_activeProfilePath));
        MySqlEditingSource.Text = pending != null ? "正在编辑待生效配置；重新保存会更新该待生效配置。" : current != null ? "已填入当前配置，修改后请测试并保存。" : "请填写连接信息并测试连接。";
        MySqlConnectionStatus.Text = "尚未测试本次填写的连接。";
        UpdatePasswordHint();
    }

    private static MySqlStorageOptions? ReadPublicOptions(string path)
    {
        try { return File.Exists(path) ? MySqlStorageConfiguration.ReadOptions(path) : null; }
        catch (Exception) { return null; }
    }

    private static string Describe(MySqlStorageOptions options) => $"{options.Server}:{options.Port} · {options.UserId}\n监控：{options.MonitorDatabase}　目录：{options.CatalogDatabase}　钱包：{options.VaultDatabase}\n自有钱包 {options.WalletShardCount} 个分片 · 每批 {options.WalletGenerationBatchSize} 个 · 最多 {options.WalletWriteConcurrency} 片同时写入 · 间隔 {options.WalletBatchDelayMilliseconds} 毫秒";

    private MySqlStorageOptions CaptureOptions()
    {
        var host = MySqlHostInput.Text.Trim();
        if (host.Length is 0 or > 253 || host.Any(char.IsWhiteSpace) || host.Contains("://", StringComparison.Ordinal) || host.Contains('/') || host.Contains('\\'))
            throw new FormatException("主机请填写有效的主机名或 IP，不包含协议和路径。");
        if (!uint.TryParse(MySqlPortInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            throw new FormatException("端口必须是 1 至 65535 的整数。");
        var user = MySqlUserInput.Text.Trim();
        if (user.Length is 0 or > 32 || user.Any(char.IsControl)) throw new FormatException("用户名不能为空，且最多 32 个字符。");
        var monitor = MySqlMonitorDatabaseInput.Text.Trim(); var catalog = MySqlCatalogDatabaseInput.Text.Trim(); var wallet = MySqlWalletDatabaseInput.Text.Trim();
        if (new[] { monitor, catalog, wallet }.Any(name => !SchemaName.IsMatch(name)))
            throw new FormatException("三个数据库名均需以字母开头，仅包含字母、数字和下划线，最多 64 个字符。");
        if (new[] { monitor, catalog, wallet }.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3)
            throw new FormatException("监控库、地址目录库和钱包库必须使用三个不同的 schema 名称。");
        var shardCount = ReadInteger(MySqlWalletShardCountInput.Text, "分片数量", 1, 64);
        if (shardCount is not (1 or 2 or 4 or 8 or 16 or 32 or 64)) throw new FormatException("分片数量请选择 1、2、4、8、16、32 或 64。");
        if (!_walletPlaintext && shardCount != 1) throw new FormatException("当前加密钱包模式仅支持一个分片。");
        var batchSize = ReadInteger(MySqlWalletBatchSizeInput.Text, "每批生成数量", 16, 100);
        var concurrency = ReadInteger(MySqlWalletConcurrencyInput.Text, "同时写入分片数", 1, 4);
        var delay = ReadInteger(MySqlWalletBatchDelayInput.Text, "批次间隔", 100, 5000);
        var options = new MySqlStorageOptions(host, port, user, monitor, catalog, wallet, _walletPlaintext,
            shardCount, batchSize, concurrency, delay);
        try { MySqlWalletLayout.Validate(options); }
        catch (ArgumentException) { throw new FormatException("分片库名过长、重复或分库参数不合法，请调整基础库名与分库设置。"); }
        return options;
    }

    private static int ReadInteger(string text, string label, int minimum, int maximum) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= minimum && value <= maximum
            ? value : throw new FormatException($"{label}必须是 {minimum} 至 {maximum} 的整数。");

    private void UpdateShardPreview()
    {
        if (_loading || MySqlShardPreview == null) return;
        var fixedLayout = _fixedLayoutOptions;
        var sameLayout = fixedLayout != null && string.Equals(MySqlHostInput.Text.Trim(), fixedLayout.Server, StringComparison.OrdinalIgnoreCase) &&
            MySqlPortInput.Text.Trim() == fixedLayout.Port.ToString(CultureInfo.InvariantCulture) &&
            string.Equals(MySqlCatalogDatabaseInput.Text.Trim(), fixedLayout.CatalogDatabase, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(MySqlWalletDatabaseInput.Text.Trim(), fixedLayout.VaultDatabase, StringComparison.OrdinalIgnoreCase);
        MySqlWalletShardCountInput.IsReadOnly = !_walletPlaintext || sameLayout;
        if (sameLayout && MySqlWalletShardCountInput.Text != fixedLayout!.WalletShardCount.ToString(CultureInfo.InvariantCulture))
        {
            _loading = true;
            try { MySqlWalletShardCountInput.Text = fixedLayout.WalletShardCount.ToString(CultureInfo.InvariantCulture); }
            finally { _loading = false; }
        }
        MySqlShardCountHint.Text = !_walletPlaintext ? "当前加密钱包模式仅支持一个分片。"
            : sameLayout ? $"这组钱包库已配置 {fixedLayout!.WalletShardCount} 个分片，数量已锁定。批次、并发和间隔仍可调整；扩容需要单独迁移。"
            : "分库初始化完成后，服务器会固定分片数量及库清单，不能直接修改数量隐藏已有钱包。";
        try
        {
            var count = ReadInteger(MySqlWalletShardCountInput.Text, "分片数量", 1, 64);
            if (count is not (1 or 2 or 4 or 8 or 16 or 32 or 64)) throw new FormatException();
            var options = new MySqlStorageOptions("127.0.0.1", 3306, "preview", MySqlMonitorDatabaseInput.Text.Trim(),
                MySqlCatalogDatabaseInput.Text.Trim(), MySqlWalletDatabaseInput.Text.Trim(), _walletPlaintext, count);
            MySqlWalletLayout.Validate(options);
            var lines = Enumerable.Range(0, count).Select(index => $"{index:00}  目录：{MySqlWalletLayout.GetCatalogDatabase(options, index)}\n      钱包：{MySqlWalletLayout.GetVaultDatabase(options, index)}");
            MySqlShardPreview.Text = "监控：" + options.MonitorDatabase + "\n" + string.Join('\n', lines) +
                (count > 1 ? "\n分库清单：" + MySqlWalletLayout.GetTopologyDatabase(options) : "");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        { MySqlShardPreview.Text = "填写有效的基础库名和分片数量后显示预览。"; }
    }

    private Task StartAsync(Operation kind)
    {
        Dispatcher.VerifyAccess();
        if (_closed || IsBusy || _closeRequested) return _runningTask;
        var cancellation = new CancellationTokenSource(); _operation = cancellation; _activeKind = kind;
        SetBusy(true); MySqlTargetResults.ItemsSource = null;
        _runningTask = ExecuteAsync(kind, cancellation); return _runningTask;
    }

    private async Task ExecuteAsync(Operation kind, CancellationTokenSource cancellation)
    {
        byte[]? password = null; var submitted = false;
        try
        {
            var options = CaptureOptions(); var emptyPassword = MySqlExplicitEmptyPassword.IsChecked == true;
            using (var secured = MySqlPasswordInput.SecurePassword)
                if (emptyPassword) password = []; else if (secured.Length > 0) password = ReadPassword(MySqlPasswordInput);
            if (password?.Length > 4096) throw new FormatException("密码的 UTF-8 长度不能超过 4096 字节。");
            var request = new MySqlConnectionRequest(options, password, emptyPassword);
            MySqlConnectionStatus.Text = kind switch
            {
                Operation.Test => "正在测试连接、各分片及分库清单的状态…",
                Operation.Initialize => "正在准备空库结构，可取消当前操作…",
                _ => "正在重新校验全部数据库，并保存待生效配置…"
            };
            submitted = true;
            if (kind == Operation.Save)
            {
                var result = await _service.SavePendingAsync(request, cancellation.Token);
                ApplyInspection(result.Inspection.Connected, result.Inspection.CanUse, result.Inspection.Targets, result.ErrorCode);
                if (result.Saved)
                {
                    PendingOptions = options; SavedPending = true;
                    MySqlPendingSummary.Text = Describe(options);
                    MySqlConnectionStatus.Text = "待生效配置已保存，运行中的应用需重启后使用新连接。";
                }
                else MySqlConnectionStatus.Text = ErrorMessage(result.ErrorCode, "保存未完成；全部数据库均就绪后才能保存。");
            }
            else
            {
                var inspection = kind == Operation.Test
                    ? await _service.InspectAsync(request, cancellation.Token)
                    : await _service.PrepareEmptyTargetsAsync(request, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                ApplyInspection(inspection.Connected, inspection.CanUse, inspection.Targets, inspection.ErrorCode);
                if (inspection.CanUse && options.WalletShardCount > 1)
                { _fixedLayoutOptions = options; UpdateShardPreview(); }
                if (kind == Operation.Initialize && inspection.CanUse) MySqlConnectionStatus.Text = options.WalletShardCount > 1
                    ? "分库数量已在服务器固定。请保存当前配置并重启后生成钱包；取消窗口不会撤销已建立的分库。原监控继续使用当前连接。"
                    : "全部数据库已就绪，可以保存待生效配置。";
                else if (kind == Operation.Initialize) MySqlConnectionStatus.Text += " 初始化未全部完成，可能已保留部分新库或表；当前连接未改动，请重新测试各库状态。";
            }
        }
        catch (FormatException exception) when (!submitted) { MySqlConnectionStatus.Text = exception.Message; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            MySqlConnectionStatus.Text = kind == Operation.Initialize && submitted
                ? "初始化已取消，可能已保留新建的库或表；当前连接未改动，请重新测试各库状态。"
                : "操作已取消，可以继续编辑并重新测试连接。";
        }
        catch (Exception)
        {
            MySqlConnectionStatus.Text = kind == Operation.Initialize && submitted
                ? "初始化未完成，可能已保留部分新库或表；当前连接未改动，请重新测试各库状态。"
                : "操作未完成，请检查连接信息、账号权限和数据库状态后重试。";
        }
        finally
        {
            if (password != null) CryptographicOperations.ZeroMemory(password);
            _operation = null; _activeKind = null; cancellation.Dispose(); SetBusy(false);
        }
        if (SavedPending) CompleteSavedDialog();
        else if (_closeRequested) Close();
    }

    private void ApplyInspection(bool connected, bool canUse, IReadOnlyList<MySqlTargetInspection> targets, string errorCode)
    {
        MySqlTargetResults.ItemsSource = targets.Select(target =>
        {
            var status = target.Status.ToString();
            return new TargetRow(RoleName(target.Role) + " · " + target.Database, target.DetailCode == "UnsupportedServer" ? "版本不支持" : StatusName(status), TargetDetail(status, target.DetailCode),
                status == "ManagedReady" ? Brushes.Aquamarine : status is "Empty" or "Missing" ? Brushes.LightGoldenrodYellow : Brushes.Salmon);
        }).ToArray();
        MySqlConnectionStatus.Text = !connected ? ErrorMessage(errorCode, "连接失败，请检查主机、端口、用户名和密码。")
            : canUse ? targets.Count == 3 ? "连接成功，三个数据库均已就绪，可以保存。" : "连接成功，全部数据库均已就绪，可以保存。"
            : ErrorMessage(errorCode, "连接成功，部分数据库尚未就绪，请查看各库状态。");
    }

    private static string RoleName(RelationalStoreRole role) => role switch
    { RelationalStoreRole.Monitor => "监控库", RelationalStoreRole.Catalog => "地址目录库", RelationalStoreRole.WalletTopology => "分库清单", _ => "钱包库" };
    private static string StatusName(string status) => status switch
    { "ManagedReady" => "已就绪", "Empty" => "空库", "Missing" => "不存在", "PermissionDenied" => "权限不足", "Rejected" => "无法采用", _ => "无法连接" };
    private static string TargetDetail(string status, string detailCode) => detailCode switch
    {
        "UnsupportedServer" => "需要 MySQL 8.0.16 或以上版本，不支持 MariaDB。",
        "SchemaRejected" => "数据库角色、版本或迁移状态不兼容，请检查库名和已有结构。",
        "ForeignTables" => "包含本程序之外的结构，无法初始化或采用。",
        "TlsFailed" => "无法建立安全连接，请检查 MySQL TLS 设置。",
        "WalletTopologyMissing" => "分库清单尚未创建，可点击“初始化空库”准备。",
        "WalletTopologyIncomplete" => "分库初始化尚未完成，可重新初始化以继续准备。",
        "WalletTopologyRejected" => "分片数量、库身份或清单结构与服务器记录不一致，已拒绝覆盖。",
        _ => TargetStatusDetail(status)
    };
    private static string TargetStatusDetail(string status) => status switch
    {
        "ManagedReady" => "本程序的数据库结构校验通过。",
        "Empty" => "可点击“初始化空库”来准备本程序结构。",
        "Missing" => "需要初始化权限，或先请 MySQL 管理员创建该库。",
        "PermissionDenied" => "请检查该账号对这个数据库的操作权限。",
        "Rejected" => "已有未知结构或版本不兼容，请检查库名和已有数据。",
        _ => "请检查服务器、端口和连接凭据。"
    };
    private static string ErrorMessage(string code, string fallback) => code switch
    {
        "InvalidSettings" or "InvalidOptions" or "InvalidConfiguration" => "连接信息不符合要求，请检查主机、端口、用户名及三个库名。",
        "StoredCredentialMissing" => "没有可沿用的已保存密码。请输入密码，或勾选“显式使用空密码”。",
        "ProfileInvalid" or "CredentialUnavailable" or "PasswordUnavailable" or "CredentialReadFailed" => "已保存的配置或密码无法读取，请重新填写连接信息并输入密码，或勾选“显式使用空密码”。",
        "ProfileAccessDenied" => "配置文件访问被拒绝，请检查该目录的读写权限。",
        "ProfileIoFailed" => "配置文件读写未完成，请检查文件是否被占用及磁盘空间。",
        "UnsupportedServer" => "需要 MySQL 8.0.16 或以上版本，不支持 MariaDB。",
        "TlsFailed" => "无法建立安全连接，请检查 MySQL TLS 设置。",
        "ConnectionFailed" => "无法连接 MySQL，请检查主机、端口和服务是否运行。",
        "SchemaRejected" => "数据库角色、版本或迁移状态不兼容，请检查三个库名和已有结构。",
        "ForeignTables" => "数据库包含本程序之外的结构，无法初始化或采用。",
        "PreparationIncomplete" => "初始化未全部完成，可能已保留部分新库或表；当前连接未改动，请重新测试。",
        "TopologyMismatch" or "ShardLayoutMismatch" => "分库数量或库清单与服务器已固定的配置不一致，请恢复原分库设置。",
        "TopologyNotReady" or "TopologyMissing" => "分库清单尚未准备完成，请点击“初始化空库”完成初始化后重试。",
        "TopologyRejected" or "ShardIdentityMismatch" => "分库清单或数据库身份不一致，已停止使用；请检查库名及已有数据。",
        "WalletTopologyMissing" or "WalletTopologyIncomplete" => "分库清单尚未就绪，请点击“初始化空库”准备全部分片后重试。",
        "WalletTopologyRejected" => "分片数量、库名或数据库身份与服务器的分库清单不一致，请恢复原设置。",
        "GenerationActive" or "WalletBusy" => "钱包生成正在运行，请先停止生成，再初始化分库。原监控可继续运行。",
        "CandidateChanged" => "待生效配置已更新，请重新测试后再试。",
        "PendingCleanupDeferred" => "新配置已生效，但待生效文件暂时无法清理，请检查文件是否被占用。",
        "AccessDenied" or "AuthenticationFailed" => "连接认证失败，请检查用户名和密码。",
        "PermissionDenied" => "账号权限不足，请检查三个数据库的读写权限。",
        "TargetsNotReady" or "NotReady" => "三个数据库尚未全部就绪，请先测试并初始化可用的空库。",
        "UnmanagedTarget" or "Rejected" => "所填数据库包含未知结构或不兼容版本，无法保存。",
        "ConfigurationFailed" => "配置操作未完成，请检查连接信息、文件权限和三个数据库状态后重试。",
        _ => fallback
    };

    private void SetBusy(bool busy)
    {
        MySqlFieldsPanel.IsEnabled = !busy; MySqlTestButton.IsEnabled = !busy; MySqlInitializeButton.IsEnabled = !busy; MySqlSaveButton.IsEnabled = !busy;
        MySqlCancelOperationButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        MySqlOperationProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        MySqlCancelButton.Content = busy ? "取消并关闭" : "取消";
        MySqlPasswordInput.IsEnabled = !busy && MySqlExplicitEmptyPassword.IsChecked != true;
    }
    private void UpdatePasswordHint()
    {
        if (MySqlPasswordHint == null || MySqlPasswordInput == null || MySqlExplicitEmptyPassword == null) return;
        using var secured = MySqlPasswordInput.SecurePassword;
        MySqlPasswordHint.Text = MySqlExplicitEmptyPassword.IsChecked == true ? "将使用空密码；该选择会替换待生效配置中的密码。"
            : secured.Length > 0 ? "将使用本次输入的密码。"
            : _credentialProfileInvalid ? "已保存的配置无法读取，请重新输入密码，或勾选显式使用空密码。"
            : _passwordSource.Length > 0 ? "密码留空：沿用“" + _passwordSource + "”已保存的密码。" : "尚无可沿用的密码。请输入密码，或明确勾选使用空密码。";
    }
    private static byte[] ReadPassword(PasswordBox box)
    {
        using var secured = box.SecurePassword; var pointer = Marshal.SecureStringToGlobalAllocUnicode(secured); var characters = new char[secured.Length];
        try { Marshal.Copy(pointer, characters, 0, characters.Length); return new UTF8Encoding(false, true).GetBytes(characters); }
        finally { CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(characters.AsSpan())); Marshal.ZeroFreeGlobalAllocUnicode(pointer); }
    }
    private void CompleteSavedDialog()
    {
        MySqlPasswordInput.Clear();
        try { DialogResult = true; }
        catch (InvalidOperationException) { Close(); } // The offline UI harness may host this window modelessly.
    }
    private void RequestClose()
    {
        _closeRequested = true;
        if (IsBusy) { RequestCancellation(); MySqlConnectionStatus.Text = _activeKind == Operation.Initialize ? "正在取消初始化；已创建的新库或表会保留，操作退出后关闭窗口…" : "正在取消操作，结束后关闭此窗口…"; }
        else Close();
    }
    private void Window_Closing(object? sender, CancelEventArgs e)
    { if (IsBusy) { e.Cancel = true; RequestClose(); } }
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    { if (e.Key == Key.Escape) { e.Handled = true; RequestClose(); } }
    private void InvalidateInspection()
    {
        if (_loading || _closed || SavedPending) return;
        MySqlTargetResults.ItemsSource = null;
        if (!IsBusy) MySqlConnectionStatus.Text = "连接信息已修改，请重新测试；保存时会再次校验全部数据库。";
    }
    private void ConnectionField_TextChanged(object sender, TextChangedEventArgs e) { InvalidateInspection(); UpdateShardPreview(); }
    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e) { UpdatePasswordHint(); InvalidateInspection(); }
    private void ExplicitEmptyPassword_Changed(object sender, RoutedEventArgs e)
    { if (MySqlPasswordInput == null) return; if (MySqlExplicitEmptyPassword.IsChecked == true) MySqlPasswordInput.Clear(); MySqlPasswordInput.IsEnabled = !IsBusy && MySqlExplicitEmptyPassword.IsChecked != true; UpdatePasswordHint(); InvalidateInspection(); }
    private async void TestButton_Click(object sender, RoutedEventArgs e) => await TestConnectionAsync();
    private async void InitializeButton_Click(object sender, RoutedEventArgs e) => await InitializeEmptyDatabasesAsync();
    private async void SaveButton_Click(object sender, RoutedEventArgs e) => await SavePendingConfigurationAsync();
    private void CancelOperationButton_Click(object sender, RoutedEventArgs e) { RequestCancellation(); MySqlConnectionStatus.Text = _activeKind == Operation.Initialize ? "正在取消初始化；已创建的新库或表会保留…" : "正在取消当前操作…"; }
    private void CancelButton_Click(object sender, RoutedEventArgs e) => RequestClose();
}
