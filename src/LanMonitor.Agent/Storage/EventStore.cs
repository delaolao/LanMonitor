using System.Globalization;

using Microsoft.Data.Sqlite;

namespace LanMonitor.Agent.Storage;

public sealed record FileEvent(string Ts, string Path, string Action, string App, string Source);

public sealed record WebEvent(string Ts, string Url, string Title, string Browser, string Profile);

public sealed record AppUsageEvent(string Ts, string Process, string Title, int ActiveSeconds);

public sealed record FileEventRow(long Id, string Ts, string Path, string Action, string App, string Source);

public sealed record WebEventRow(long Id, string Ts, string Url, string Title, string Browser, string Profile);

public sealed record AppUsageRow(long Id, string Ts, string Process, string Title, int ActiveSeconds);

/// <summary>
/// 本地 SQLite 事件缓冲。所有 ts 均以 UTC ISO-8601 字符串（O 格式）存储，可直接按字符串排序比较。
/// </summary>
public sealed class EventStore
{
    private readonly string _connectionString;

    public EventStore(string dbPath)
    {
        dbPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 15,
            Pooling = false,
        }.ToString();

        Initialize();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static string ToTs(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

    private void Initialize()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA busy_timeout=15000;
            PRAGMA cache_size=-512;
            PRAGMA mmap_size=0;
            PRAGMA temp_store=FILE;

            CREATE TABLE IF NOT EXISTS file_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts TEXT NOT NULL,
                path TEXT NOT NULL,
                action TEXT NOT NULL,
                app TEXT NOT NULL DEFAULT '',
                source TEXT NOT NULL,
                reported INTEGER NOT NULL DEFAULT 0
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_file_events
                ON file_events(source, path, ts, action);
            CREATE INDEX IF NOT EXISTS ix_file_events_pending
                ON file_events(reported, ts);

            CREATE TABLE IF NOT EXISTS web_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts TEXT NOT NULL,
                url TEXT NOT NULL,
                title TEXT NOT NULL DEFAULT '',
                browser TEXT NOT NULL,
                profile TEXT NOT NULL DEFAULT '',
                reported INTEGER NOT NULL DEFAULT 0
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_web_events
                ON web_events(browser, profile, url, ts);
            CREATE INDEX IF NOT EXISTS ix_web_events_pending
                ON web_events(reported, ts);

            CREATE TABLE IF NOT EXISTS app_usage (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts TEXT NOT NULL,
                process_name TEXT NOT NULL,
                window_title TEXT NOT NULL DEFAULT '',
                active_seconds INTEGER NOT NULL DEFAULT 0,
                reported INTEGER NOT NULL DEFAULT 0
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_app_usage
                ON app_usage(ts, process_name, window_title);
            CREATE INDEX IF NOT EXISTS ix_app_usage_pending
                ON app_usage(reported, ts);
            """;
        cmd.ExecuteNonQuery();
    }

    public void InsertFileEvents(IEnumerable<FileEvent> events)
    {
        var list = events as IList<FileEvent> ?? events.ToList();
        if (list.Count == 0)
        {
            return;
        }

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO file_events (ts, path, action, app, source, reported)
            VALUES ($ts, $path, $action, $app, $source, 0);
            """;
        var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
        var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
        var pAction = cmd.Parameters.Add("$action", SqliteType.Text);
        var pApp = cmd.Parameters.Add("$app", SqliteType.Text);
        var pSource = cmd.Parameters.Add("$source", SqliteType.Text);

        foreach (var e in list)
        {
            pTs.Value = e.Ts;
            pPath.Value = e.Path;
            pAction.Value = e.Action;
            pApp.Value = e.App;
            pSource.Value = e.Source;
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public void InsertWebEvents(IEnumerable<WebEvent> events)
    {
        var list = events as IList<WebEvent> ?? events.ToList();
        if (list.Count == 0)
        {
            return;
        }

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO web_events (ts, url, title, browser, profile, reported)
            VALUES ($ts, $url, $title, $browser, $profile, 0);
            """;
        var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
        var pUrl = cmd.Parameters.Add("$url", SqliteType.Text);
        var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
        var pBrowser = cmd.Parameters.Add("$browser", SqliteType.Text);
        var pProfile = cmd.Parameters.Add("$profile", SqliteType.Text);

        foreach (var e in list)
        {
            pTs.Value = e.Ts;
            pUrl.Value = e.Url;
            pTitle.Value = e.Title;
            pBrowser.Value = e.Browser;
            pProfile.Value = e.Profile;
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>按 (ts, process, title) 累加前台活跃秒数，并把该行标记为未上报。</summary>
    public async Task UpsertAppUsageAsync(string ts, string process, string title, int seconds)
    {
        if (seconds <= 0)
        {
            return;
        }

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_usage (ts, process_name, window_title, active_seconds, reported)
            VALUES ($ts, $process, $title, $seconds, 0)
            ON CONFLICT(ts, process_name, window_title) DO UPDATE SET
                active_seconds = active_seconds + excluded.active_seconds,
                reported = 0;
            """;
        cmd.Parameters.AddWithValue("$ts", ts);
        cmd.Parameters.AddWithValue("$process", process);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$seconds", seconds);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public List<FileEventRow> GetPendingFileEvents(DateTime sinceUtc, int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, ts, path, action, app, source
            FROM file_events
            WHERE reported = 0 AND ts >= $since
            ORDER BY id
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$since", ToTs(sinceUtc));
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var list = new List<FileEventRow>();
        while (reader.Read())
        {
            list.Add(new FileEventRow(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        }

        return list;
    }

    public List<WebEventRow> GetPendingWebEvents(DateTime sinceUtc, int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, ts, url, title, browser, profile
            FROM web_events
            WHERE reported = 0 AND ts >= $since
            ORDER BY id
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$since", ToTs(sinceUtc));
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var list = new List<WebEventRow>();
        while (reader.Read())
        {
            list.Add(new WebEventRow(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        }

        return list;
    }

    public List<AppUsageRow> GetPendingAppUsage(DateTime sinceUtc, int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, ts, process_name, window_title, active_seconds
            FROM app_usage
            WHERE reported = 0 AND ts >= $since
            ORDER BY id
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$since", ToTs(sinceUtc));
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var list = new List<AppUsageRow>();
        while (reader.Read())
        {
            list.Add(new AppUsageRow(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetInt32(4)));
        }

        return list;
    }

    public void MarkReported(string table, IReadOnlyList<long> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }

        if (table is not ("file_events" or "web_events" or "app_usage"))
        {
            throw new ArgumentException($"unexpected table: {table}", nameof(table));
        }

        foreach (var chunk in Chunk(ids, 400))
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            var names = new List<string>(chunk.Count);
            for (var i = 0; i < chunk.Count; i++)
            {
                var name = "$id" + i.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
                cmd.Parameters.AddWithValue(name, chunk[i]);
            }

            cmd.CommandText = $"UPDATE {table} SET reported = 1 WHERE id IN ({string.Join(", ", names)});";
            cmd.ExecuteNonQuery();
        }
    }

    public int CleanupOlderThan(DateTime cutoffUtc)
    {
        var ts = ToTs(cutoffUtc);
        var total = 0;
        using var conn = Open();
        foreach (var table in new[] { "file_events", "web_events", "app_usage" })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {table} WHERE ts < $cutoff;";
            cmd.Parameters.AddWithValue("$cutoff", ts);
            total += cmd.ExecuteNonQuery();
        }

        return total;
    }

    public bool HasFileEvent(string path, DateTime sinceUtc)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM file_events
            WHERE path = $path COLLATE NOCASE AND ts >= $since
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$since", ToTs(sinceUtc));
        return cmd.ExecuteScalar() is not null;
    }

    public string GetStats()
    {
        using var conn = Open();
        long CountOf(string table, string where = "")
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {table} {where};";
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"files={CountOf("file_events")}, web={CountOf("web_events")}, apps={CountOf("app_usage")}, " +
            $"pendingFiles={CountOf("file_events", "WHERE reported=0")}, " +
            $"pendingWeb={CountOf("web_events", "WHERE reported=0")}, " +
            $"pendingApps={CountOf("app_usage", "WHERE reported=0")}");
    }

    private static IEnumerable<List<T>> Chunk<T>(IReadOnlyList<T> source, int size)
    {
        for (var i = 0; i < source.Count; i += size)
        {
            yield return source.Skip(i).Take(size).ToList();
        }
    }
}
