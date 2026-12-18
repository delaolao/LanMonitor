using System.IO.Enumeration;

namespace LanMonitor.Agent.Security;

/// <summary>
/// 文件请求的本地校验：绝对路径、根目录白名单、敏感文件拦截表（内置基线 + 配置项）、仅普通文件、非重解析点。
/// 任一项不满足即拒绝，不做任何猜测性路径补全。
/// </summary>
public static class PathPolicy
{
    public static readonly string[] BaselineBlockedPatterns =
    {
        "*.kdbx", "*.kdb", "*.pem", "*.key", "*.pfx", "*.p12",
        "id_rsa", "id_ed25519",
        "*\\AppData\\Local\\Microsoft\\Credentials\\*",
        "*\\AppData\\Roaming\\Microsoft\\Credentials\\*",
        "*\\AppData\\Roaming\\Microsoft\\Protect\\*",
        "*\\.ssh\\*",
        "*\\User Data\\*\\Login Data*",
        "*\\User Data\\*\\Cookies*",
        "*\\User Data\\*\\Web Data*",
        "*\\Firefox\\Profiles\\*\\logins.json",
        "*\\Firefox\\Profiles\\*\\key4.db",
        "*\\Firefox\\Profiles\\*\\cookies.sqlite",
    };

    public static bool TryValidateFile(string rawPath, FileRequestOptions opts, out string fullPath, out string error)
    {
        fullPath = "";
        error = "";

        try
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath))
            {
                error = "path_not_absolute";
                return false;
            }

            fullPath = Path.GetFullPath(rawPath);
        }
        catch
        {
            error = "bad_path";
            return false;
        }

        var roots = opts.AllowedRoots;
        if (roots is null || roots.Length == 0)
        {
            error = "no_allowed_roots";
            return false;
        }

        var insideRoot = false;
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string fullRoot;
            try
            {
                fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            }
            catch
            {
                continue;
            }

            var prefix = fullRoot + Path.DirectorySeparatorChar;
            if (fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
                fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                insideRoot = true;
                break;
            }
        }

        if (!insideRoot)
        {
            error = "path_outside_allowed_roots";
            return false;
        }

        var fileName = Path.GetFileName(fullPath);
        foreach (var pattern in BaselineBlockedPatterns.Concat(opts.BlockedPatterns ?? Array.Empty<string>()))
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            var pat = pattern.Trim();
            var hasSeparator = pat.Contains(Path.DirectorySeparatorChar) || pat.Contains(Path.AltDirectorySeparatorChar);
            var candidate = hasSeparator ? fullPath : fileName;
            if (FileSystemName.MatchesSimpleExpression(pat, candidate, ignoreCase: true))
            {
                error = "path_blocked";
                return false;
            }
        }

        if (Directory.Exists(fullPath))
        {
            error = "is_directory";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            error = "not_found";
            return false;
        }

        try
        {
            var info = new FileInfo(fullPath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                error = "reparse_point_blocked";
                return false;
            }
        }
        catch
        {
            error = "not_found";
            return false;
        }

        return true;
    }
}
