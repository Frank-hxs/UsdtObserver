using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Observer.RuntimeDiagnostics;

internal static class WalletPanelStatus
{
    // Query only known, fixed status labels. Never log arbitrary window or control text.
    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        ["生成已停止，已提交的钱包及明文私钥保留"] = "Stopped",
        ["生成已停止，已提交的钱包和加密私钥保留"] = "Stopped",
        ["MySQL 明文钱包库暂不可用，请检查数据库连接与表结构"] = "VaultUnavailable",
        ["MySQL 明文钱包库暂不可用，请检查数据库连接和表结构"] = "VaultUnavailable",
        ["无法解锁或保存钱包库，请核对密码、文件状态或是否被其他任务使用"] = "VaultUnavailable",
        ["该钱包目录已有生成任务，请先停止原任务"] = "AlreadyRunning",
        ["磁盘可用空间不足 2 GiB，生成已停止；已保存的钱包保留"] = "DiskSpaceLow",
        ["公开地址目录暂不可用，已提交的明文钱包保留；修复目录后可重新开始"] = "CatalogUnavailable",
        ["公开地址目录暂不可用，已提交的加密钱包保留；修复目录后可重新开始"] = "CatalogUnavailable",
        ["无法读取主钱包库以排除主钱包地址，请检查该库的 MySQL 权限；监控继续运行"] = "MainWalletPermissionDenied",
        ["主钱包库暂不可用，无法核对地址归属，钱包生成已停止；监控继续运行"] = "MainWalletUnavailable",
        ["待保存地址已属于主钱包，已停止本次生成并保留此前已保存的钱包；监控继续运行"] = "MainWalletConflict",
        ["停止等待超时，后台进程已终止；重新开始后核对已保存数量"] = "StopTimedOut",
        ["停止等待超时，后台进程已终止；重新解锁后核对已保存数量"] = "StopTimedOut",
        ["钱包进程连续 60 秒没有回报状态，本次生成已结束"] = "NoWorkerStatus",
        ["与钱包进程的连接已断开，退出码已尝试写入诊断日志"] = "WorkerDisconnected",
        ["钱包进程自行停止，桌面程序未发出停止请求，请查看诊断日志"] = "UnexpectedStop",
        ["钱包进程返回了无效状态，请查看诊断日志"] = "ProtocolError",
        ["钱包后台任务未完成，请检查组件、磁盘空间和钱包库状态"] = "WorkerFailed",
        ["后台进程尚未成功退出，请检查进程状态"] = "TerminationFailed"
    };
    private static int _reading;

    public static void Observe(Dictionary<int, string> processes, int walletPid, IncidentLog log)
    {
        var desktopIds = processes.Where(p => p.Value == "desktop").Select(p => p.Key).ToArray();
        if (desktopIds.Length != 1 || Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
        {
            log.Write($"wallet-panel pid={walletPid} status=unavailable");
            return;
        }
        _ = Task.Run(async () =>
        {
            string status = "unavailable";
            try
            {
                await Task.Delay(1500).ConfigureAwait(false);
                using var process = Process.GetProcessById(desktopIds[0]);
                if (process.ProcessName == "Observer.Desktop" && process.MainWindowHandle != IntPtr.Zero)
                {
                    var root = AutomationElement.FromHandle(process.MainWindowHandle);
                    var names = Labels.Keys.Select(label => (Condition)new PropertyCondition(AutomationElement.NameProperty, label)).ToArray();
                    var found = root.FindFirst(TreeScope.Descendants, new AndCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text), new OrCondition(names)));
                    if (found != null && Labels.TryGetValue(found.Current.Name, out var label)) status = label;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Win32Exception
                or COMException or ElementNotAvailableException or UnauthorizedAccessException or TimeoutException) { }
            finally
            {
                Interlocked.Exchange(ref _reading, 0);
                try { log.Write($"wallet-panel pid={walletPid} status={status}"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        });
    }
}
