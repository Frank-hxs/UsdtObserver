using System.IO;
using System.Windows;
using System.Windows.Input;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed partial class ShellViewModel
{
    public ICommand DatabaseSettingsCommand { get; private set; } = null!;
    public string DatabaseStartupWarning { get; private set; } = "";
    public bool HasDatabaseStartupWarning => DatabaseStartupWarning.Length > 0;

    public void SetDatabaseStartupWarning(string message)
    {
        DatabaseStartupWarning = message;
        Changed(nameof(DatabaseStartupWarning)); Changed(nameof(HasDatabaseStartupWarning));
    }
    private string DatabaseConfigurationPath => _configurationPath ?? (StorageRegistry.IsMySql(_store.DatabasePath)
        && MySqlStorageConfiguration.ActiveConfigurationPath is { } active
            ? active : new ApplicationPaths(Path.GetDirectoryName(_store.DatabasePath)!).MySqlConfigurationPath);
    public bool HasPendingDatabaseConfiguration => File.Exists(MySqlStorageConfiguration.PendingPathFor(DatabaseConfigurationPath));

    private void InitializeDatabaseSettings()
    {
        DatabaseSettingsCommand = new UiCommand(_ =>
        {
            try
            {
                var dialog = new MySqlSettingsWindow(DatabaseConfigurationPath,
                    !StorageRegistry.IsMySql(_store.DatabasePath) || WalletGeneration.PrivateKeysPlaintext)
                { Owner = Application.Current.MainWindow };
                if (dialog.ShowDialog() == true)
                {
                    Status = "数据库连接配置已保存，关闭程序后重新打开生效；当前任务继续使用原连接";
                    if (HasDatabaseStartupWarning)
                        SetDatabaseStartupWarning("已重新保存待生效配置，重启后会再次检查；本次继续使用原连接。");
                }
                Changed(nameof(HasPendingDatabaseConfiguration));
            }
            catch (Exception exception) { Report(exception); }
        });
    }
}
