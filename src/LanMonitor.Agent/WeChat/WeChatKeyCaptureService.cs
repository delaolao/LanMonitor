using System.Diagnostics;

namespace LanMonitor.Agent.WeChat;

/// <summary>
/// 通过 wx_key.dll 向 Weixin.exe 安装登录事件 Hook，等待下一次登录并捕获 SQLCipher 主密钥。
/// 仅在 EnableWeChatCollector 与 EnableWeChatKeyCapture 同时开启时运行。
/// </summary>
public sealed class WeChatKeyCaptureService
{
    private readonly AgentOptions _options;
    private readonly WxKeyHook _hook = new();
    private DateTime _lastErrorLog = DateTime.MinValue;
    private readonly HashSet<string> _seenStatusMessages = new(StringComparer.Ordinal);
    private uint _lastInstallFailurePid;

    public WeChatKeyCaptureService(AgentOptions options)
    {
        _options = options;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (!_options.EnableWeChatCollector || !_options.EnableWeChatKeyCapture)
        {
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await CaptureUntilValidAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            AgentLog.Warn("wechat key capture failed: " + ex.Message);
        }
    }

    /// <summary>等待主密钥；已有可用密钥时立即返回 true。</summary>
    public async Task<bool> CaptureUntilValidAsync(CancellationToken ct)
    {
        if (TryAcceptExistingKey())
        {
            return true;
        }

        AgentLog.Warn(
            "wechat master key missing; installing login-event hook. Please log out of WeChat and log back in (do not close the program).");

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (TryAcceptExistingKey())
                {
                    return true;
                }

                var processes = GetWeixinProcesses();
                if (processes.Count == 0)
                {
                    CleanupHook();
                    await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                    continue;
                }

                if (_hook.HookedPid == 0 || !IsProcessAlive(_hook.HookedPid))
                {
                    CleanupHook();
                    if (!TryInstallBestCandidate(processes))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                        continue;
                    }
                }

                foreach (var (message, _) in _hook.DrainStatus())
                {
                    if (_seenStatusMessages.Add(message))
                    {
                        AgentLog.Info("wechat key hook: " + message);
                    }
                }

                var key = _hook.PollKey();
                if (key is not null)
                {
                    if (TryValidateKey(key, out var reason))
                    {
                        WeChatKeyStore.Save(_options, key);
                        AgentLog.Info(
                            "wechat master key captured and saved; WeChat collection can now decrypt local databases");
                        CleanupHook();
                        return true;
                    }

                    AgentLog.Warn("wechat hook returned a key but database validation failed: " + reason);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            CleanupHook();
        }

        return false;
    }

    private bool TryAcceptExistingKey()
    {
        var key = WeChatKeyStore.LoadOrAdopt(_options);
        if (key is null)
        {
            return false;
        }

        if (TryValidateKey(key, out var reason))
        {
            return true;
        }

        if (DateTime.UtcNow - _lastErrorLog > TimeSpan.FromSeconds(60))
        {
            _lastErrorLog = DateTime.UtcNow;
            AgentLog.Warn("existing wechat master key is invalid for current database: " + reason);
        }

        return false;
    }

    private bool TryValidateKey(string key, out string? reason)
    {
        if (!WeChatCrypto.IsValidMasterKey(key))
        {
            reason = "not 64 hex characters";
            return false;
        }

        var profile = WeChatAccountDiscovery.Resolve(_options);
        if (profile is null)
        {
            reason = "wechat account/profile not found";
            return false;
        }

        var sessionDb = Path.Combine(profile.DbStorageDir, "session", "session.db");
        if (!File.Exists(sessionDb))
        {
            reason = "session.db not found";
            return false;
        }

        return WeChatCrypto.TryVerifyMasterKey(key, sessionDb, out reason);
    }

    private bool TryInstallBestCandidate(List<ProcessInfo> processes)
    {
        foreach (var proc in processes)
        {
            if (!IsProcessAlive(proc.Id))
            {
                continue;
            }

            if (_hook.Install((uint)proc.Id))
            {
                _lastInstallFailurePid = 0;
                _seenStatusMessages.Clear();
                AgentLog.Warn(
                    $"wechat key hook installed into Weixin.exe pid={proc.Id}; please log out of WeChat and log back in (do not close the program).");
                return true;
            }

            var error = _hook.LastError();
            if (_lastInstallFailurePid != (uint)proc.Id ||
                DateTime.UtcNow - _lastErrorLog > TimeSpan.FromSeconds(60))
            {
                _lastErrorLog = DateTime.UtcNow;
                _lastInstallFailurePid = (uint)proc.Id;
                AgentLog.Warn(
                    $"wechat key hook install failed for pid={proc.Id}: {(string.IsNullOrWhiteSpace(error) ? "(no detail)" : error)}");
            }
        }

        return false;
    }

    private static List<ProcessInfo> GetWeixinProcesses()
    {
        var result = new List<ProcessInfo>();
        foreach (var name in new[] { "Weixin", "WeChat" })
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    try
                    {
                        DateTime? start = null;
                        try
                        {
                            start = process.StartTime;
                        }
                        catch
                        {
                            // ignore access errors
                        }

                        result.Add(new ProcessInfo(process.Id, start));
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }
            catch
            {
                // ignore enumeration errors
            }
        }

        return result
            .OrderBy(p => p.StartTime ?? DateTime.MaxValue)
            .ThenBy(p => p.Id)
            .ToList();
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private void CleanupHook()
    {
        _hook.Cleanup();
    }

    private sealed record ProcessInfo(int Id, DateTime? StartTime);
}
