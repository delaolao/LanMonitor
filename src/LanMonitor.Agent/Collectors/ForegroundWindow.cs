using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LanMonitor.Agent.Collectors;

/// <summary>采样当前会话的前台窗口（进程名 + 窗口标题）。</summary>
public static class ForegroundWindow
{
    public static (string Process, string Title)? Sample(int maxTitleLength = 200)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
        {
            return null;
        }

        string processName;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            processName = process.ProcessName;
        }
        catch
        {
            return null;
        }

        var sb = new StringBuilder(512);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        var title = sb.ToString();
        var maxLen = Math.Max(10, maxTitleLength);
        if (title.Length > maxLen)
        {
            title = title[..maxLen];
        }

        return (processName + ".exe", title);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
}
