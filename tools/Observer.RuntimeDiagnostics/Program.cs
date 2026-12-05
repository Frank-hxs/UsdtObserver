using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Observer.RuntimeDiagnostics;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var single = new Mutex(true, @"Local\UsdtObserver.RuntimeDiagnostics", out var created);
        if (!created) { MessageBox.Show("运行诊断已经打开。", "澄镜运行诊断"); return; }
        try { Application.Run(new DiagnosticWindow()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { MessageBox.Show("无法保存诊断日志，请把诊断工具放到可写目录后再打开。", "澄镜运行诊断"); }
    }
}

internal sealed class DiagnosticWindow : Form
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
    private readonly Label _summary = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    private readonly ProcessSampler _sampler;
    private readonly IncidentLog _log = new();

    public DiagnosticWindow()
    {
        Text = "澄镜运行诊断";
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(575, 225);
        MinimumSize = new Size(470, 250);
        Font = new Font("Microsoft YaHei UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label { AutoSize = true, Text = "正在记录进程内存与退出事件，可以最小化此窗口。", Margin = new Padding(0, 0, 0, 12) }, 0, 0);
        layout.Controls.Add(_summary, 0, 1);
        var open = new Button { AutoSize = true, Text = "打开日志文件夹" };
        open.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(_log.DirectoryPath) { UseShellExecute = true }); }
            catch (Win32Exception) { MessageBox.Show(_log.DirectoryPath, "日志文件夹"); }
        };
        layout.Controls.Add(open, 0, 2);
        Controls.Add(layout);
        _sampler = new ProcessSampler(_log);
        _log.Write("collector-start sampleSeconds=60");
        _timer.Tick += (_, _) => Poll();
        Shown += (_, _) => { Poll(); _timer.Start(); _ = Task.Run(() => IncidentHistory.Read(_log)); };
    }

    private void Poll()
    {
        try { _summary.Text = _sampler.Poll(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        { _summary.Text = "本轮采样或日志写入失败，将在下一轮重试。"; }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _timer.Dispose();
        _sampler.Dispose();
        try { _log.Write("collector-stop"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        base.OnFormClosed(e);
    }
}

internal sealed class IncidentLog
{
    public string DirectoryPath { get; } = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
    private readonly object _gate = new();

    public void Write(string line)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(DirectoryPath);
            var path = Path.Combine(DirectoryPath, "runtime-health.log");
            var file = new FileInfo(path);
            if (file.Exists && file.Length >= 1024 * 1024)
            {
                var old = Path.Combine(DirectoryPath, "runtime-health.previous.log");
                if (File.Exists(old)) File.Replace(path, old, null);
                else File.Move(path, old);
            }
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {line}{Environment.NewLine}");
        }
    }
}
