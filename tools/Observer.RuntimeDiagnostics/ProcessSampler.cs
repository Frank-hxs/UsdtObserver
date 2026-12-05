using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Observer.RuntimeDiagnostics;

internal sealed class ProcessSampler(IncidentLog log) : IDisposable
{
    private sealed class Watched(string role, int pid) : IDisposable
    {
        public string Role { get; } = role;
        public int Pid { get; } = pid;
        // Keep a query handle so the exit code remains available after the PID disappears.
        public SafeWaitHandle Handle { get; } = Native.OpenProcess(0x00100000 | 0x1000, false, pid);
        public void Dispose() => Handle.Dispose();
    }

    private readonly Dictionary<int, Watched> _tracked = new();
    private readonly Stopwatch _sinceSample = Stopwatch.StartNew();
    private string _summary = "";
    private bool _needsSample = true;

    public string Poll()
    {
        var present = Native.FindProcesses();
        foreach (var tracked in _tracked.Values.ToArray())
        {
            var exited = !tracked.Handle.IsInvalid && Native.WaitForSingleObject(tracked.Handle, 0) == 0;
            if (!exited && present.TryGetValue(tracked.Pid, out var currentRole) && tracked.Role == currentRole) continue;
            string code = "unknown";
            if (exited && Native.GetExitCodeProcess(tracked.Handle, out var raw))
                code = unchecked((int)raw).ToString(CultureInfo.InvariantCulture);
            log.Write($"process-end role={tracked.Role} pid={tracked.Pid} exitCode={code}");
            _tracked.Remove(tracked.Pid);
            tracked.Dispose();
            _needsSample = true;
            if (tracked.Role == "wallet") WalletPanelStatus.Observe(present, tracked.Pid, log);
        }
        foreach (var item in present)
        {
            if (_tracked.ContainsKey(item.Key)) continue;
            var tracked = new Watched(item.Value, item.Key);
            _tracked.Add(item.Key, tracked);
            _needsSample = true;
            log.Write($"process-seen role={tracked.Role} pid={tracked.Pid}");
        }
        if (!_needsSample && _sinceSample.Elapsed < TimeSpan.FromMinutes(1)) return _summary;

        var lines = new List<string> { $"最近采样 {DateTime.Now:HH:mm:ss}，单位 MiB" };
        foreach (var item in _tracked.Values.OrderBy(t => t.Role).ThenBy(t => t.Pid))
        {
            var name = item.Role == "desktop" ? "桌面程序" : item.Role == "wallet" ? "钱包进程" : "MySQL";
            try
            {
                using var process = Process.GetProcessById(item.Pid);
                var privateMiB = process.PrivateMemorySize64 / 1048576;
                var workingMiB = process.WorkingSet64 / 1048576;
                var peakMiB = process.PeakWorkingSet64 / 1048576;
                string cpu = "unknown";
                try { cpu = ((long)process.TotalProcessorTime.TotalSeconds).ToString(CultureInfo.InvariantCulture); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
                log.Write($"sample role={item.Role} pid={item.Pid} privateMiB={privateMiB} workingMiB={workingMiB} peakWorkingMiB={peakMiB} cpuSeconds={cpu}");
                lines.Add($"{name}  PID {item.Pid}    专用内存 {privateMiB}    工作集 {workingMiB}");
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Win32Exception or NotSupportedException)
            { log.Write($"sample role={item.Role} pid={item.Pid} memory=unavailable"); }
        }
        var memory = new Native.MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(Native.MemoryStatus)) };
        if (Native.GlobalMemoryStatusEx(ref memory))
        {
            string disk = "unknown";
            try { disk = (new DriveInfo(Path.GetPathRoot(log.DirectoryPath)).AvailableFreeSpace / 1048576).ToString(CultureInfo.InvariantCulture); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            log.Write($"system availableMiB={memory.AvailablePhysical / 1048576} totalMiB={memory.TotalPhysical / 1048576} memoryLoadPct={memory.Load} collectorDriveFreeMiB={disk}");
        }
        if (!_tracked.Values.Any(t => t.Role == "desktop" || t.Role == "wallet")) lines.Add("正在等待澄镜或钱包进程。");
        lines.Add(@"日志保存在诊断工具旁的 logs\runtime-health.log");
        _summary = string.Join(Environment.NewLine, lines);
        _sinceSample.Restart();
        _needsSample = false;
        return _summary;
    }

    public void Dispose()
    {
        foreach (var item in _tracked.Values) item.Dispose();
        _tracked.Clear();
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public uint Size, Usage, Id;
            public UIntPtr HeapId;
            public uint ModuleId, Threads, ParentId;
            public int Priority;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MemoryStatus
        {
            public uint Length, Load;
            public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
                TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        public static Dictionary<int, string> FindProcesses()
        {
            var found = new Dictionary<int, string>();
            using var handle = CreateToolhelp32Snapshot(2, 0);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
            if (!Process32FirstW(handle, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
            do
            {
                if (string.Equals(entry.Exe, "Observer.Desktop.exe", StringComparison.OrdinalIgnoreCase)) found[(int)entry.Id] = "desktop";
                else if (string.Equals(entry.Exe, "Observer.WalletWorker.exe", StringComparison.OrdinalIgnoreCase)) found[(int)entry.Id] = "wallet";
                else if (string.Equals(entry.Exe, "mysqld.exe", StringComparison.OrdinalIgnoreCase)) found[(int)entry.Id] = "mysql";
            } while (Process32NextW(handle, ref entry));
            if (Marshal.GetLastWin32Error() != 18) throw new Win32Exception(Marshal.GetLastWin32Error());
            return found;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeWaitHandle CreateToolhelp32Snapshot(uint flags, uint process);
        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool Process32FirstW(SafeWaitHandle snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool Process32NextW(SafeWaitHandle snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern SafeWaitHandle OpenProcess(uint access, bool inheritHandle, int pid);
        [DllImport("kernel32.dll")]
        internal static extern uint WaitForSingleObject(SafeWaitHandle process, uint milliseconds);
        [DllImport("kernel32.dll")]
        internal static extern bool GetExitCodeProcess(SafeWaitHandle process, out uint exitCode);
        [DllImport("kernel32.dll")]
        internal static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    }
}
