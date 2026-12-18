using Microsoft.Win32;

namespace LanMonitor.Agent.Collectors;

/// <summary>
/// 枚举本机用户配置目录（含当前账户与所有本地用户），供 SYSTEM 服务读取各登录用户的
/// Recent / 浏览器历史目录；跳过 systemprofile 等系统服务账户。
/// </summary>
public static class UserProfilePaths
{
    public static IReadOnlyList<string> Enumerate()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                var full = Path.GetFullPath(path);
                if (full.Contains(@"\systemprofile", StringComparison.OrdinalIgnoreCase) ||
                    full.Contains(@"\ServiceProfiles\", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (Directory.Exists(full) && seen.Add(full))
                {
                    result.Add(full);
                }
            }
            catch
            {
                // ignore invalid path
            }
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            if (key is not null)
            {
                foreach (var sid in key.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = key.OpenSubKey(sid);
                        if (sub?.GetValue("ProfileImagePath") is string profilePath)
                        {
                            Add(Environment.ExpandEnvironmentVariables(profilePath));
                        }
                    }
                    catch
                    {
                        // 单个 profile 枚举失败不影响其他用户
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AgentLog.Warn("enumerate profile list failed: " + ex.Message);
        }

        try
        {
            var usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Users");
            if (Directory.Exists(usersRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(usersRoot))
                {
                    Add(dir);
                }
            }
        }
        catch
        {
            // ignore
        }

        return result;
    }
}
