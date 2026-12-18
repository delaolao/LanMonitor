using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using LanMonitor.Agent.Storage;

namespace LanMonitor.Agent.Collectors;

/// <summary>
/// 作为 LocalSystem 服务运行时，为每个活动交互会话启动前台窗口采样助手（--app-sampler），
/// 并定期把助手写入的收件箱文件导入本地数据库。
/// </summary>
public sealed class SessionAppBridge
{
    private const int WtsActive = 0;
    private const uint TokenAllAccess = 0xF01FF;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    private readonly AgentOptions _options;
    private readonly EventStore _store;
    private readonly Dictionary<int, IntPtr> _helpers = new();
    private readonly Dictionary<int, DateTime> _lastLaunch = new();

    public SessionAppBridge(AgentOptions options, EventStore store)
    {
        _options = options;
        _store = store;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (!_options.EnableAppCollector)
        {
            return;
        }

        int currentSession;
        try
        {
            currentSession = Process.GetCurrentProcess().SessionId;
        }
        catch
        {
            return;
        }

        if (currentSession != 0)
        {
            // 在用户会话内运行时，由 AppUsageService 直接采样
            return;
        }

        var inboxDir = Path.Combine(_options.EffectiveDataDir, "session-inbox");
        try
        {
            Directory.CreateDirectory(inboxDir);
        }
        catch (Exception ex)
        {
            AgentLog.Warn("create session-inbox failed: " + ex.Message);
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                ManageSessions(inboxDir);
                await IngestInboxAsync(inboxDir, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AgentLog.Warn("session app bridge error: " + ex.Message);
            }

            try
            {
                await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        lock (_helpers)
        {
            foreach (var handle in _helpers.Values)
            {
                try
                {
                    TerminateProcess(handle, 0);
                }
                catch
                {
                    // ignore
                }

                try
                {
                    CloseHandle(handle);
                }
                catch
                {
                    // ignore
                }
            }

            _helpers.Clear();
        }
    }

    private void ManageSessions(string inboxDir)
    {
        var active = GetActiveSessions();
        var now = DateTime.UtcNow;

        lock (_helpers)
        {
            foreach (var sessionId in _helpers.Keys.ToList())
            {
                if (!active.Contains(sessionId))
                {
                    CloseHandle(_helpers[sessionId]);
                    _helpers.Remove(sessionId);
                    _lastLaunch.Remove(sessionId);
                    continue;
                }

                var handle = _helpers[sessionId];
                if (WaitForSingleObject(handle, 0) == 0)
                {
                    // 助手已退出，下一轮按冷却时间重试
                    CloseHandle(handle);
                    _helpers.Remove(sessionId);
                }
            }

            foreach (var sessionId in active)
            {
                if (_helpers.ContainsKey(sessionId))
                {
                    continue;
                }

                if (_lastLaunch.TryGetValue(sessionId, out var last) && now - last < TimeSpan.FromSeconds(15))
                {
                    continue;
                }

                _lastLaunch[sessionId] = now;
                if (IsSamplerLockHeld(inboxDir, sessionId))
                {
                    // 已有助手在运行（例如服务重启前启动的），继续由它采样
                    continue;
                }

                if (TryLaunchHelper(sessionId, inboxDir, out var hProcess))
                {
                    _helpers[sessionId] = hProcess;
                }
            }
        }
    }

    private static bool IsSamplerLockHeld(string inboxDir, int sessionId)
    {
        try
        {
            using var _ = new FileStream(
                Path.Combine(inboxDir, $"sampler-{sessionId}.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static HashSet<int> GetActiveSessions()
    {
        var result = new HashSet<int>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var pSessionInfo, out var count))
        {
            return result;
        }

        try
        {
            var size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(IntPtr.Add(pSessionInfo, i * size));
                if (info.State == WtsActive && info.SessionId > 0)
                {
                    result.Add(info.SessionId);
                }
            }
        }
        finally
        {
            WTSFreeMemory(pSessionInfo);
        }

        return result;
    }

    private bool TryLaunchHelper(int sessionId, string inboxDir, out IntPtr hProcess)
    {
        hProcess = IntPtr.Zero;
        IntPtr userToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        IntPtr env = IntPtr.Zero;
        IntPtr desktopPtr = IntPtr.Zero;
        try
        {
            if (!WTSQueryUserToken((uint)sessionId, out userToken))
            {
                AgentLog.Warn($"WTSQueryUserToken failed for session {sessionId}: {Marshal.GetLastWin32Error()}");
                return false;
            }

            if (!DuplicateTokenEx(userToken, TokenAllAccess, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
            {
                AgentLog.Warn($"DuplicateTokenEx failed for session {sessionId}: {Marshal.GetLastWin32Error()}");
                return false;
            }

            if (!CreateEnvironmentBlock(out env, primaryToken, false))
            {
                env = IntPtr.Zero;
            }

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                AgentLog.Warn("ProcessPath is unavailable");
                return false;
            }

            var cmd = new StringBuilder();
            cmd.Append('"').Append(exePath)
                .Append("\" --app-sampler \"").Append(inboxDir)
                .Append("\" --sampler-session ").Append(sessionId);
            desktopPtr = Marshal.StringToHGlobalUni("winsta0\\default");

            var si = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOW>(),
                lpDesktop = desktopPtr,
            };

            var ok = CreateProcessAsUserW(
                primaryToken,
                exePath,
                cmd,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CreateUnicodeEnvironment | CreateNoWindow,
                env,
                null,
                ref si,
                out var pi);
            if (!ok)
            {
                AgentLog.Warn($"CreateProcessAsUser failed for session {sessionId}: {Marshal.GetLastWin32Error()}");
                return false;
            }

            CloseHandle(pi.hThread);
            hProcess = pi.hProcess;
            AgentLog.Info($"app sampler helper started for session {sessionId}, pid={pi.dwProcessId}");
            return true;
        }
        catch (Exception ex)
        {
            AgentLog.Warn("launch app sampler failed: " + ex.Message);
            return false;
        }
        finally
        {
            if (env != IntPtr.Zero)
            {
                DestroyEnvironmentBlock(env);
            }

            if (desktopPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(desktopPtr);
            }

            if (primaryToken != IntPtr.Zero)
            {
                CloseHandle(primaryToken);
            }

            if (userToken != IntPtr.Zero)
            {
                CloseHandle(userToken);
            }
        }
    }

    private async Task IngestInboxAsync(string inboxDir, CancellationToken ct)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(inboxDir, "*.jsonl");
        }
        catch
        {
            return;
        }

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var lines = await File.ReadAllLinesAsync(file, ct).ConfigureAwait(false);
                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        var ts = root.TryGetProperty("ts", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                        var process = root.TryGetProperty("process", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                        var title = root.TryGetProperty("title", out var ti) && ti.ValueKind == JsonValueKind.String ? ti.GetString() ?? "" : "";
                        var seconds = root.TryGetProperty("seconds", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var v) ? v : 0;
                        if (!string.IsNullOrWhiteSpace(ts) && !string.IsNullOrWhiteSpace(process) && seconds > 0)
                        {
                            await _store.UpsertAppUsageAsync(ts, process, title, seconds).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        // 跳过坏行
                    }
                }

                File.Delete(file);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AgentLog.Warn("ingest app sampler file failed: " + ex.Message);
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // ignore
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public int SessionId;
        public IntPtr pWinStationName;
        public int State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSEnumerateSessions(IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int pCount);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr hExistingToken, uint dwDesiredAccess, IntPtr lpTokenAttributes, int impersonationLevel, int tokenType, out IntPtr phNewToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr hToken, string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);
}
