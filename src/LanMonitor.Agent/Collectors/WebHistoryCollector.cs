using LanMonitor.Agent.Storage;

using Microsoft.Data.Sqlite;

namespace LanMonitor.Agent.Collectors;

/// <summary>
/// 读取 Chromium 系（Chrome / Edge / Brave）与 Firefox 的本地历史数据库。
/// 数据库被浏览器占用时，复制到临时目录只读查询，不修改浏览器文件。
/// </summary>
public sealed class WebHistoryCollector
{
    private const long WebKitEpochTicks = 504911232000000000L; // 1601-01-01
    private const int MaxRowsPerProfile = 5000;
    private readonly Dictionary<string, string> _fingerprints = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<WebEvent> Collect(DateTime sinceUtc)
    {
        var results = new List<WebEvent>();
        var since = DateTime.SpecifyKind(sinceUtc, DateTimeKind.Utc);

        foreach (var profile in UserProfilePaths.Enumerate())
        {
            var localAppData = Path.Combine(profile, "AppData", "Local");
            var roaming = Path.Combine(profile, "AppData", "Roaming");

            CollectChromium(results, "Chrome", Path.Combine(localAppData, "Google", "Chrome", "User Data"), since);
            CollectChromium(results, "Edge", Path.Combine(localAppData, "Microsoft", "Edge", "User Data"), since);
            CollectChromium(results, "Brave", Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"), since);
            CollectFirefox(results, Path.Combine(roaming, "Mozilla", "Firefox", "Profiles"), since);
        }

        return results;
    }

    private void CollectChromium(List<WebEvent> results, string browser, string userDataDir, DateTime sinceUtc)
    {
        if (!Directory.Exists(userDataDir))
        {
            return;
        }

        IEnumerable<string> profileDirs;
        try
        {
            profileDirs = Directory.EnumerateDirectories(userDataDir);
        }
        catch
        {
            return;
        }

        foreach (var profileDir in profileDirs)
        {
            var profileName = Path.GetFileName(profileDir);
            if (profileName.Equals("System Profile", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var historyPath = Path.Combine(profileDir, "History");
            if (!File.Exists(historyPath))
            {
                continue;
            }

            var signature = GetDatabaseSignature(historyPath);
            if (signature is not null &&
                _fingerprints.TryGetValue(historyPath, out var previous) &&
                previous == signature)
            {
                continue;
            }

            try
            {
                results.AddRange(ReadChromiumHistory(browser, profileName, historyPath, sinceUtc));
                var after = GetDatabaseSignature(historyPath);
                if (after is not null)
                {
                    _fingerprints[historyPath] = after;
                }
            }
            catch
            {
                // 单个 profile 读取失败不影响其他 profile
            }
        }
    }

    private static List<WebEvent> ReadChromiumHistory(string browser, string profile, string historyPath, DateTime sinceUtc)
    {
        var list = new List<WebEvent>();
        var minWebKit = (sinceUtc.Ticks - WebKitEpochTicks) / 10;

        var (conn, tempFiles) = OpenDatabase(historyPath);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT url, title, last_visit_time
                FROM urls
                WHERE last_visit_time >= $min AND url LIKE 'http%'
                ORDER BY last_visit_time DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$min", minWebKit);
            cmd.Parameters.AddWithValue("$limit", MaxRowsPerProfile);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var url = reader.GetString(0);
                var title = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var lvt = reader.IsDBNull(2) ? 0L : reader.GetInt64(2);
                var ts = FromWebKitMicros(lvt);
                if (ts is null)
                {
                    continue;
                }

                list.Add(new WebEvent(
                    ts.Value.ToString("O"),
                    Truncate(url, 2048),
                    Truncate(title, 512),
                    browser,
                    profile));
            }
        }
        finally
        {
            conn.Dispose();
            DeleteTemps(tempFiles);
        }

        return list;
    }

    private void CollectFirefox(List<WebEvent> results, string profilesDir, DateTime sinceUtc)
    {
        if (!Directory.Exists(profilesDir))
        {
            return;
        }

        IEnumerable<string> profileDirs;
        try
        {
            profileDirs = Directory.EnumerateDirectories(profilesDir);
        }
        catch
        {
            return;
        }

        foreach (var profileDir in profileDirs)
        {
            var profileName = Path.GetFileName(profileDir);
            var dbPath = Path.Combine(profileDir, "places.sqlite");
            if (!File.Exists(dbPath))
            {
                continue;
            }

            var signature = GetDatabaseSignature(dbPath);
            if (signature is not null &&
                _fingerprints.TryGetValue(dbPath, out var previous) &&
                previous == signature)
            {
                continue;
            }

            try
            {
                results.AddRange(ReadFirefoxHistory(profileName, dbPath, sinceUtc));
                var after = GetDatabaseSignature(dbPath);
                if (after is not null)
                {
                    _fingerprints[dbPath] = after;
                }
            }
            catch
            {
                // ignore per-profile failure
            }
        }
    }

    private static List<WebEvent> ReadFirefoxHistory(string profile, string dbPath, DateTime sinceUtc)
    {
        var list = new List<WebEvent>();
        var minUnix = (sinceUtc.Ticks - DateTime.UnixEpoch.Ticks) / 10;

        var (conn, tempFiles) = OpenDatabase(dbPath);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT url, title, last_visit_date
                FROM moz_places
                WHERE last_visit_date IS NOT NULL
                  AND last_visit_date >= $min
                  AND url LIKE 'http%'
                ORDER BY last_visit_date DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$min", minUnix);
            cmd.Parameters.AddWithValue("$limit", MaxRowsPerProfile);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var url = reader.GetString(0);
                var title = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var lvd = reader.IsDBNull(2) ? 0L : reader.GetInt64(2);
                var ts = FromUnixMicros(lvd);
                if (ts is null)
                {
                    continue;
                }

                list.Add(new WebEvent(
                    ts.Value.ToString("O"),
                    Truncate(url, 2048),
                    Truncate(title, 512),
                    "Firefox",
                    profile));
            }
        }
        finally
        {
            conn.Dispose();
            DeleteTemps(tempFiles);
        }

        return list;
    }

    /// <summary>
    /// 优先只读直连；被占用或打不开时复制到临时目录再读。返回的连接由调用方释放，临时文件由调用方删除。
    /// </summary>
    private static (SqliteConnection conn, List<string> tempFiles) OpenDatabase(string dbPath)
    {
        var temps = new List<string>();
        SqliteConnection? conn = null;
        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                DefaultTimeout = 5,
            }.ToString();
            conn = new SqliteConnection(cs);
            conn.Open();
            using var probe = conn.CreateCommand();
            probe.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
            probe.ExecuteScalar();
            return (conn, temps);
        }
        catch
        {
            conn?.Dispose();
            conn = null;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "lanmonitor-agent");
        Directory.CreateDirectory(tempDir);
        var copy = Path.Combine(tempDir, "hist-" + Guid.NewGuid().ToString("N") + Path.GetExtension(dbPath));
        try
        {
            File.Copy(dbPath, copy, overwrite: true);
            temps.Add(copy);
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                var src = dbPath + suffix;
                if (!File.Exists(src))
                {
                    continue;
                }

                try
                {
                    var dst = copy + suffix;
                    File.Copy(src, dst, overwrite: true);
                    temps.Add(dst);
                }
                catch
                {
                    // 辅助文件复制失败不致命
                }
            }

            var cs2 = new SqliteConnectionStringBuilder
            {
                DataSource = copy,
                Mode = SqliteOpenMode.ReadWrite,
                DefaultTimeout = 5,
            }.ToString();
            var conn2 = new SqliteConnection(cs2);
            try
            {
                conn2.Open();
            }
            catch
            {
                conn2.Dispose();
                throw;
            }

            return (conn2, temps);
        }
        catch
        {
            DeleteTemps(temps);
            throw;
        }
    }

    private static DateTime? FromWebKitMicros(long us)
    {
        if (us <= 0 || us > (DateTime.MaxValue.Ticks - WebKitEpochTicks) / 10)
        {
            return null;
        }

        return new DateTime(WebKitEpochTicks + us * 10, DateTimeKind.Utc);
    }

    private static DateTime? FromUnixMicros(long us)
    {
        if (us <= 0 || us > (DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / 10)
        {
            return null;
        }

        return new DateTime(DateTime.UnixEpoch.Ticks + us * 10, DateTimeKind.Utc);
    }

    private static void DeleteTemps(List<string> temps)
    {
        foreach (var t in temps)
        {
            try
            {
                File.Delete(t);
            }
            catch
            {
                // ignore
            }
        }
    }

    private static string Truncate(string value, int max)
    {
        if (value.Length <= max)
        {
            return value;
        }

        return value[..max];
    }

    private static string? GetDatabaseSignature(string dbPath)
    {
        try
        {
            var builder = new System.Text.StringBuilder();
            foreach (var suffix in new[] { "", "-wal", "-journal" })
            {
                var info = new FileInfo(dbPath + suffix);
                if (info.Exists)
                {
                    builder.Append(suffix)
                        .Append(':')
                        .Append(info.Length)
                        .Append(':')
                        .Append(info.LastWriteTimeUtc.Ticks)
                        .Append(':')
                        .Append(info.CreationTimeUtc.Ticks)
                        .Append(';');
                }
                else
                {
                    builder.Append(suffix).Append(":-;");
                }
            }

            return builder.ToString();
        }
        catch
        {
            return null;
        }
    }
}
