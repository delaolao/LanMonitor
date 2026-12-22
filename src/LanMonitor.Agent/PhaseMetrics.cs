using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace LanMonitor.Agent;

internal readonly record struct PhaseSnapshot(
    long Timestamp,
    long Cpu100ns,
    long ReadBytes,
    long WriteBytes,
    long WorkingSet,
    long PrivateMemory,
    long ManagedBytes,
    long AllocatedBytes);

/// <summary>轻量采集阶段指标：耗时、进程读写字节、CPU、内存与分配量。</summary>
internal static class PhaseMetrics
{
    private static readonly Process CurrentProcess = Process.GetCurrentProcess();

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IoCounters counters);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out long creationTime,
        out long exitTime,
        out long kernelTime,
        out long userTime);

    public static PhaseSnapshot Take()
    {
        long read = 0;
        long write = 0;
        if (GetProcessIoCounters(GetCurrentProcess(), out var io))
        {
            read = (long)io.ReadTransferCount;
            write = (long)io.WriteTransferCount;
        }

        long cpu = 0;
        try
        {
            if (GetProcessTimes(GetCurrentProcess(), out _, out _, out var kernel, out var user))
            {
                cpu = kernel + user;
            }
        }
        catch
        {
            // ignore
        }

        long workingSet = 0;
        long privateMemory = 0;
        try
        {
            workingSet = CurrentProcess.WorkingSet64;
            privateMemory = CurrentProcess.PrivateMemorySize64;
        }
        catch
        {
            // ignore
        }

        return new PhaseSnapshot(
            Stopwatch.GetTimestamp(),
            cpu,
            read,
            write,
            workingSet,
            privateMemory,
            GC.GetTotalMemory(false),
            GC.GetTotalAllocatedBytes(false));
    }

    public static string Format(string phase, PhaseSnapshot start, string? detail = null)
    {
        var end = Take();
        var elapsedMs = (end.Timestamp - start.Timestamp) * 1000.0 / Stopwatch.Frequency;
        var cpuMs = (end.Cpu100ns - start.Cpu100ns) / 10000.0;
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"perf phase={phase} elapsedMs={elapsedMs:F1} cpuMs={cpuMs:F1} " +
            $"readKB={(end.ReadBytes - start.ReadBytes) / 1024.0:F1} " +
            $"writeKB={(end.WriteBytes - start.WriteBytes) / 1024.0:F1} " +
            $"wsMB={end.WorkingSet / 1048576.0:F1} " +
            $"privateMB={end.PrivateMemory / 1048576.0:F1} " +
            $"managedMB={end.ManagedBytes / 1048576.0:F1} " +
            $"allocKB={(end.AllocatedBytes - start.AllocatedBytes) / 1024.0:F1}");
        return string.IsNullOrEmpty(detail) ? text : text + " " + detail;
    }
}
