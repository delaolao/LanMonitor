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
    private const int TokenUser = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateSuspended = 0x00000004;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    private readonly AgentOptions _options;
    private readonly EventStore _store;
    private readonly Dictionary<int, IntPtr> _helpers = new();
    private readonly Dictionary<int, DateTime> _lastLaunch = new();
    private IntPtr _helperJob;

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

        EnsureInboxRootAcl(inboxDir);
        EnsureHelperJob();
        TerminateLegacyHelpers();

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

        if (_helperJob != IntPtr.Zero)
        {
            CloseHandle(_helperJob);
            _helperJob = IntPtr.Zero;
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
                    TerminateProcess(_helpers[sessionId], 0);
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
                var sessionInbox = GetSessionInboxDir(inboxDir, sessionId);
                if (sessionInbox is null)
                {
                    continue;
                }

                if (IsSamplerLockHeld(sessionInbox, sessionId))
                {
                    // 已有助手在运行（例如服务重启前启动的），继续由它采样
                    continue;
                }

                if (TryLaunchHelper(sessionId, sessionInbox, out var hProcess))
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

    private static string? GetSessionInboxDir(string inboxRoot, int sessionId)
    {
        if (!WTSQueryUserToken((uint)sessionId, out var userToken))
        {
            return null;
        }

        try
        {
            GetTokenInformation(userToken, TokenUser, IntPtr.Zero, 0, out var size);
            if (size <= 0)
            {
                return null;
            }

            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(userToken, TokenUser, buffer, size, out _))
                {
                    return null;
                }

                var sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero || !ConvertSidToStringSidW(sid, out var sidStringPtr))
                {
                    return null;
                }

                string sidString;
                try
                {
                    sidString = Marshal.PtrToStringUni(sidStringPtr) ?? "";
                }
                finally
                {
                    LocalFree(sidStringPtr);
                }

                if (sidString.Length == 0)
                {
                    return null;
                }

                var dir = Path.Combine(inboxRoot, "user-" + sidString);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                    if (!SetSessionDirAcl(dir, sidString))
                    {
                        AgentLog.Warn("set session inbox ACL failed for session " + sessionId);
                        return null;
                    }
                }

                return dir;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            AgentLog.Warn("resolve session inbox failed: " + ex.Message);
            return null;
        }
        finally
        {
            CloseHandle(userToken);
        }
    }

    private static void EnsureInboxRootAcl(string inboxRoot)
    {
        RunIcacls(
            inboxRoot,
            "/inheritance:r",
            "/remove",
            "*S-1-5-11",
            "/grant:r",
            "*S-1-5-18:(OI)(CI)F",
            "*S-1-5-32-544:(OI)(CI)F",
            "*S-1-5-11:(X)");
    }

    private void EnsureHelperJob()
    {
        if (_helperJob != IntPtr.Zero)
        {
            return;
        }

        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            AgentLog.Warn("create helper job object failed: " + Marshal.GetLastWin32Error());
            return;
        }

        var information = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        information.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
        if (!SetInformationJobObject(
                job,
                JobObjectExtendedLimitInformation,
                ref information,
                (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            AgentLog.Warn("configure helper job object failed: " + Marshal.GetLastWin32Error());
            CloseHandle(job);
            return;
        }

        _helperJob = job;
        AgentLog.Info("app sampler helper job object created (kill-on-close)");
    }

    private void TerminateLegacyHelpers()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return;
            }

            var exeName = Path.GetFileNameWithoutExtension(exePath);
            var currentId = Environment.ProcessId;
            var currentStart = DateTime.MinValue;
            try
            {
                using var current = Process.GetCurrentProcess();
                currentStart = current.StartTime;
            }
            catch
            {
                currentStart = DateTime.MinValue;
            }

            foreach (var process in Process.GetProcessesByName(exeName))
            {
                try
                {
                    if (process.Id == currentId || process.SessionId == 0)
                    {
                        continue;
                    }

                    DateTime started;
                    try
                    {
                        started = process.StartTime;
                    }
                    catch
                    {
                        continue;
                    }

                    if (currentStart != DateTime.MinValue && started >= currentStart)
                    {
                        continue;
                    }

                    try
                    {
                        var processPath = process.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(processPath) &&
                            !string.Equals(processPath, exePath, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }
                    catch
                    {
                        // 无法读取路径时按可执行文件名与启动时间判断
                    }

                    var commandLine = TryGetProcessCommandLine(process.Id);
                    if (string.IsNullOrEmpty(commandLine) ||
                        commandLine.IndexOf("--app-sampler", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    TerminateProcess(process.Handle, 0);
                    AgentLog.Info(
                        $"terminated legacy app sampler helper pid={process.Id} session={process.SessionId}");
                }
                catch
                {
                    // ignore per-process errors
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            AgentLog.Warn("legacy helper cleanup failed: " + ex.Message);
        }
    }

    private static string? TryGetProcessCommandLine(int processId)
    {
        const int processCommandLineInformation = 60;
        const uint processQueryLimitedInformation = 0x1000;
        var handle = OpenProcess(processQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var size = 1024;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    var status = NtQueryInformationProcess(
                        handle,
                        processCommandLineInformation,
                        buffer,
                        size,
                        out var required);
                    if (status == 0)
                    {
                        var length = Marshal.ReadInt16(buffer, 0);
                        var textPointer = Marshal.ReadIntPtr(buffer, 8);
                        if (length <= 0 || textPointer == IntPtr.Zero)
                        {
                            return string.Empty;
                        }

                        return Marshal.PtrToStringUni(textPointer, length / 2) ?? string.Empty;
                    }

                    if (status == unchecked((int)0xC0000004) ||
                        status == unchecked((int)0xC0000023) ||
                        status == unchecked((int)0x80000005))
                    {
                        size = required > size ? required : size * 2;
                        continue;
                    }

                    return null;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        finally
        {
            CloseHandle(handle);
        }

        return null;
    }

    private static bool SetSessionDirAcl(string dir, string userSid)
    {
        return RunIcacls(
            dir,
            "/inheritance:r",
            "/grant:r",
            "*S-1-5-18:(OI)(CI)F",
            "*S-1-5-32-544:(OI)(CI)F",
            "*" + userSid + ":(OI)(CI)M");
    }

    private static bool RunIcacls(string path, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "icacls.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(path);
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc is null || !proc.WaitForExit(10000))
            {
                return false;
            }

            return proc.ExitCode == 0;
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
        if (_helperJob == IntPtr.Zero)
        {
            EnsureHelperJob();
        }

        if (_helperJob == IntPtr.Zero)
        {
            AgentLog.Warn("app sampler helper job unavailable; refusing to launch helper");
            return false;
        }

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
                CreateUnicodeEnvironment | CreateNoWindow | CreateSuspended,
                env,
                null,
                ref si,
                out var pi);
            if (!ok)
            {
                AgentLog.Warn($"CreateProcessAsUser failed for session {sessionId}: {Marshal.GetLastWin32Error()}");
                return false;
            }

            if (!AssignProcessToJobObject(_helperJob, pi.hProcess))
            {
                var error = Marshal.GetLastWin32Error();
                AgentLog.Warn($"assign helper to job failed for session {sessionId}: {error}");
                TerminateProcess(pi.hProcess, 1);
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return false;
            }

            if (ResumeThread(pi.hThread) == uint.MaxValue)
            {
                var error = Marshal.GetLastWin32Error();
                AgentLog.Warn($"resume helper failed for session {sessionId}: {error}");
                TerminateProcess(pi.hProcess, 1);
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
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
            files = Directory.GetFiles(inboxDir, "*.jsonl", SearchOption.AllDirectories);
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
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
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

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr hToken, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr hToken, string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int infoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info,
        uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        IntPtr processInformation,
        int processInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);
}
