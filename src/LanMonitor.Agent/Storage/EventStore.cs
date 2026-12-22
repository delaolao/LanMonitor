using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Microsoft.Data.Sqlite;

namespace LanMonitor.Agent.Storage;

public sealed record FileEvent(string Ts, string Path, string Action, string App, string Source);

public sealed record WebEvent(string Ts, string Url, string Title, string Browser, string Profile);

public sealed record AppUsageEvent(string Ts, string Process, string Title, int ActiveSeconds);

public sealed record FileEventRow(long Id, string Ts, string Path, string Action, string App, string Source);

public sealed record WebEventRow(long Id, string Ts, string Url, string Title, string Browser, string Profile);

public sealed record AppUsageRow(long Id, string Ts, string Process, string Title, int ActiveSeconds);

public sealed record WechatMessageRow(
    long Id,
    string AccountWxid,
    string ChatId,
    string ChatName,
    string SenderWxid,
    string SenderName,
    string Direction,
    int MsgType,
    string Content,
    string SentAt,
    string MsgUid);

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
        ApplyConnectionPragmas(conn);
        return conn;
    }

    private static void ApplyConnectionPragmas(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA busy_timeout=15000;
            PRAGMA secure_delete=ON;
            PRAGMA cache_size=-512;
            PRAGMA mmap_size=0;
            PRAGMA temp_store=FILE;
            """;
        cmd.ExecuteNonQuery();
    }

    private static async Task ApplyConnectionPragmasAsync(SqliteConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA busy_timeout=15000;
            PRAGMA secure_delete=ON;
            PRAGMA cache_size=-512;
            PRAGMA mmap_size=0;
            PRAGMA temp_store=FILE;
            """;
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static string ToTs(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

    private void Initialize()
    {
        using var conn = Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA busy_timeout=15000;
            PRAGMA cache_size=-512;
            PRAGMA mmap_size=0;
            PRAGMA temp_store=FILE;
            PRAGMA secure_delete=ON;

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

            CREATE TABLE IF NOT EXISTS wechat_messages (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account_wxid TEXT NOT NULL DEFAULT '',
                chat_id TEXT NOT NULL,
                chat_name TEXT NOT NULL DEFAULT '',
                sender_wxid TEXT NOT NULL DEFAULT '',
                sender_name TEXT NOT NULL DEFAULT '',
                direction TEXT NOT NULL DEFAULT '',
                msg_type INTEGER NOT NULL DEFAULT 1,
                content TEXT NOT NULL,
                sent_at TEXT NOT NULL,
                msg_uid TEXT NOT NULL,
                reported INTEGER NOT NULL DEFAULT 0
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_wechat_messages
                ON wechat_messages(account_wxid, msg_uid);
            CREATE INDEX IF NOT EXISTS ix_wechat_messages_pending
                ON wechat_messages(reported, sent_at);

            CREATE TABLE IF NOT EXISTS wechat_seen (
                dedupe_key TEXT PRIMARY KEY,
                seen_at TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS wechat_cursors (
                source TEXT NOT NULL,
                table_name TEXT NOT NULL,
                last_local_id INTEGER NOT NULL,
                PRIMARY KEY (source, table_name)
            );
            CREATE TABLE IF NOT EXISTS wechat_cursor_sources (
                source TEXT PRIMARY KEY,
                generation TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS file_seen (
                dedupe_key TEXT PRIMARY KEY,
                seen_at TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS web_seen (
                dedupe_key TEXT PRIMARY KEY,
                seen_at TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS file_history (
                path_hash TEXT NOT NULL,
                ts TEXT NOT NULL,
                PRIMARY KEY (path_hash, ts)
            );
            CREATE INDEX IF NOT EXISTS ix_file_history_ts
                ON file_history(ts);
            """;
            cmd.ExecuteNonQuery();
        }

        EnsureSeenAtColumns(conn);
        EnsureSeenAtIndexes(conn);
        MigrateWechatSeen(conn);
        MigrateFileWebSeen(conn);
    }

    private static void EnsureSeenAtColumns(SqliteConnection conn)
    {
        var now = ToTs(DateTime.UtcNow);
        foreach (var table in new[] { "file_seen", "web_seen", "wechat_seen" })
        {
            var hasColumn = false;
            using (var info = conn.CreateCommand())
            {
                info.CommandText = $"PRAGMA table_info({table});";
                using var reader = info.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(1) &&
                        string.Equals(reader.GetString(1), "seen_at", StringComparison.OrdinalIgnoreCase))
                    {
                        hasColumn = true;
                    }
                }
            }

            if (!hasColumn)
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE {table} ADD COLUMN seen_at TEXT NOT NULL DEFAULT '';";
                alter.ExecuteNonQuery();
            }

            using var update = conn.CreateCommand();
            update.CommandText = $"UPDATE {table} SET seen_at = $now WHERE seen_at = '';";
            update.Parameters.AddWithValue("$now", now);
            update.ExecuteNonQuery();
        }
    }

    private static void EnsureSeenAtIndexes(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE INDEX IF NOT EXISTS idx_file_seen_seen_at ON file_seen(seen_at);
            CREATE INDEX IF NOT EXISTS idx_web_seen_seen_at ON web_seen(seen_at);
            CREATE INDEX IF NOT EXISTS idx_wechat_seen_seen_at ON wechat_seen(seen_at);
            """;
        cmd.ExecuteNonQuery();
    }

    private static string WechatDedupeKey(string account, string msgUid)
    {
        var bytes = Encoding.UTF8.GetBytes((account ?? "") + "\u001f" + (msgUid ?? ""));
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static void MigrateWechatSeen(SqliteConnection conn)
    {
        var rows = new List<(long Id, string Account, string Uid, bool Reported)>();
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT id, account_wxid, msg_uid, reported FROM wechat_messages;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                rows.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt64(3) != 0));
            }
        }

        if (rows.Count == 0)
        {
            return;
        }

        var deleted = 0;
        var now = ToTs(DateTime.UtcNow);
        using (var tx = conn.BeginTransaction())
        {
            using var seen = conn.CreateCommand();
            seen.Transaction = tx;
            seen.CommandText = "INSERT OR IGNORE INTO wechat_seen (dedupe_key, seen_at) VALUES ($key, $now);";
            var pKey = seen.Parameters.Add("$key", SqliteType.Text);
            var pNow = seen.Parameters.Add("$now", SqliteType.Text);
            pNow.Value = now;

            using var delete = conn.CreateCommand();
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM wechat_messages WHERE id = $id;";
            var pId = delete.Parameters.Add("$id", SqliteType.Integer);

            foreach (var row in rows)
            {
                pKey.Value = WechatDedupeKey(row.Account, row.Uid);
                seen.ExecuteNonQuery();
                if (row.Reported)
                {
                    pId.Value = row.Id;
                    deleted += delete.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }

        if (deleted > 0)
        {
            VacuumAndCheckpoint(conn);
        }
    }

    private static void MigrateFileWebSeen(SqliteConnection conn)
    {
        var files = new List<(long Id, string Source, string Path, string Ts, string Action, bool Reported)>();
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT id, source, path, ts, action, reported FROM file_events;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                files.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetInt64(5) != 0));
            }
        }

        var webs = new List<(long Id, string Browser, string Profile, string Url, string Ts, bool Reported)>();
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT id, browser, profile, url, ts, reported FROM web_events;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                webs.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetInt64(5) != 0));
            }
        }

        if (files.Count == 0 && webs.Count == 0)
        {
            return;
        }

        var deleted = 0;
        var now = ToTs(DateTime.UtcNow);
        using (var tx = conn.BeginTransaction())
        {
            using var fileSeen = conn.CreateCommand();
            fileSeen.Transaction = tx;
            fileSeen.CommandText = "INSERT OR IGNORE INTO file_seen (dedupe_key, seen_at) VALUES ($key, $now);";
            var pFileKey = fileSeen.Parameters.Add("$key", SqliteType.Text);
            var pFileNow = fileSeen.Parameters.Add("$now", SqliteType.Text);
            pFileNow.Value = now;

            using var webSeen = conn.CreateCommand();
            webSeen.Transaction = tx;
            webSeen.CommandText = "INSERT OR IGNORE INTO web_seen (dedupe_key, seen_at) VALUES ($key, $now);";
            var pWebKey = webSeen.Parameters.Add("$key", SqliteType.Text);
            var pWebNow = webSeen.Parameters.Add("$now", SqliteType.Text);
            pWebNow.Value = now;

            using var history = conn.CreateCommand();
            history.Transaction = tx;
            history.CommandText = "INSERT OR IGNORE INTO file_history (path_hash, ts) VALUES ($hash, $ts);";
            var pHistory = history.Parameters.Add("$hash", SqliteType.Text);
            var pHistoryTs = history.Parameters.Add("$ts", SqliteType.Text);

            using var deleteFile = conn.CreateCommand();
            deleteFile.Transaction = tx;
            deleteFile.CommandText = "DELETE FROM file_events WHERE id = $id;";
            var pFileId = deleteFile.Parameters.Add("$id", SqliteType.Integer);

            using var deleteWeb = conn.CreateCommand();
            deleteWeb.Transaction = tx;
            deleteWeb.CommandText = "DELETE FROM web_events WHERE id = $id;";
            var pWebId = deleteWeb.Parameters.Add("$id", SqliteType.Integer);

            foreach (var row in files)
            {
                pFileKey.Value = FileDedupeKey(row.Source, row.Path, row.Ts, row.Action);
                fileSeen.ExecuteNonQuery();
                pHistory.Value = FilePathHash(row.Path);
                pHistoryTs.Value = row.Ts;
                history.ExecuteNonQuery();
                if (row.Reported)
                {
                    pFileId.Value = row.Id;
                    deleted += deleteFile.ExecuteNonQuery();
                }
            }

            foreach (var row in webs)
            {
                pWebKey.Value = WebDedupeKey(row.Browser, row.Profile, row.Url, row.Ts);
                webSeen.ExecuteNonQuery();
                if (row.Reported)
                {
                    pWebId.Value = row.Id;
                    deleted += deleteWeb.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }

        if (deleted > 0)
        {
            VacuumAndCheckpoint(conn);
        }
    }

    private static string FileDedupeKey(FileEvent e) =>
        FileDedupeKey(e.Source, e.Path, e.Ts, e.Action);

    private static string FileDedupeKey(string source, string path, string ts, string action) =>
        Sha256Hex($"file\u001f{source}\u001f{FilePathHash(path)}\u001f{ts}\u001f{action}");

    private static string WebDedupeKey(WebEvent e) =>
        WebDedupeKey(e.Browser, e.Profile, e.Url, e.Ts);

    private static string WebDedupeKey(string browser, string profile, string url, string ts) =>
        Sha256Hex($"web\u001f{browser}\u001f{profile}\u001f{url}\u001f{ts}");

    private static string FilePathHash(string path) =>
        Sha256Hex((path ?? "").Trim().ToLowerInvariant());

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void VacuumAndCheckpoint(SqliteConnection conn)
    {
        try
        {
            using (var vacuum = conn.CreateCommand())
            {
                vacuum.CommandText = "VACUUM;";
                vacuum.ExecuteNonQuery();
            }

            CheckpointTruncate(conn);
        }
        catch
        {
            // 清理失败不应阻止 Agent 启动；secure_delete 已尽量覆盖旧内容。
        }
    }

    private static void CheckpointTruncate(SqliteConnection conn)
    {
        try
        {
            using var checkpoint = conn.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }
        catch
        {
            // 并发读取时可能暂时无法截断 WAL，后续轮询会继续尝试清理。
        }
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
        var seenAt = ToTs(DateTime.UtcNow);
        using var seenCmd = conn.CreateCommand();
        seenCmd.Transaction = tx;
        seenCmd.CommandText = "INSERT OR IGNORE INTO file_seen (dedupe_key, seen_at) VALUES ($key, $seen_at);";
        var pDedupe = seenCmd.Parameters.Add("$key", SqliteType.Text);
        var pSeenAt = seenCmd.Parameters.Add("$seen_at", SqliteType.Text);
        pSeenAt.Value = seenAt;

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
        using var historyCmd = conn.CreateCommand();
        historyCmd.Transaction = tx;
        historyCmd.CommandText = "INSERT OR IGNORE INTO file_history (path_hash, ts) VALUES ($hash, $ts);";
        var pHistory = historyCmd.Parameters.Add("$hash", SqliteType.Text);
        var pHistoryTs = historyCmd.Parameters.Add("$ts", SqliteType.Text);

        foreach (var e in list)
        {
            pDedupe.Value = FileDedupeKey(e);
            if (seenCmd.ExecuteNonQuery() == 0)
            {
                continue;
            }

            pTs.Value = e.Ts;
            pPath.Value = e.Path;
            pAction.Value = e.Action;
            pApp.Value = e.App;
            pSource.Value = e.Source;
            cmd.ExecuteNonQuery();
            pHistory.Value = FilePathHash(e.Path);
            pHistoryTs.Value = e.Ts;
            historyCmd.ExecuteNonQuery();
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
        var seenAt = ToTs(DateTime.UtcNow);
        using var seenCmd = conn.CreateCommand();
        seenCmd.Transaction = tx;
        seenCmd.CommandText = "INSERT OR IGNORE INTO web_seen (dedupe_key, seen_at) VALUES ($key, $seen_at);";
        var pDedupe = seenCmd.Parameters.Add("$key", SqliteType.Text);
        var pSeenAt = seenCmd.Parameters.Add("$seen_at", SqliteType.Text);
        pSeenAt.Value = seenAt;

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
            pDedupe.Value = WebDedupeKey(e);
            if (seenCmd.ExecuteNonQuery() == 0)
            {
                continue;
            }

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
        await ApplyConnectionPragmasAsync(conn).ConfigureAwait(false);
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

    public int InsertWechatMessages(IEnumerable<WechatMessageRow> messages)
    {
        var list = messages as IList<WechatMessageRow> ?? messages.ToList();
        if (list.Count == 0)
        {
            return 0;
        }

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var seenAt = ToTs(DateTime.UtcNow);
        using var seenCmd = conn.CreateCommand();
        seenCmd.Transaction = tx;
        seenCmd.CommandText = "INSERT OR IGNORE INTO wechat_seen (dedupe_key, seen_at) VALUES ($key, $seen_at);";
        var pDedupe = seenCmd.Parameters.Add("$key", SqliteType.Text);
        var pSeenAt = seenCmd.Parameters.Add("$seen_at", SqliteType.Text);
        pSeenAt.Value = seenAt;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO wechat_messages
                (account_wxid, chat_id, chat_name, sender_wxid, sender_name,
                 direction, msg_type, content, sent_at, msg_uid, reported)
            VALUES ($account, $chat, $chatName, $sender, $senderName,
                    $direction, $msgType, $content, $sentAt, $msgUid, 0);
            """;
        var pAccount = cmd.Parameters.Add("$account", SqliteType.Text);
        var pChat = cmd.Parameters.Add("$chat", SqliteType.Text);
        var pChatName = cmd.Parameters.Add("$chatName", SqliteType.Text);
        var pSender = cmd.Parameters.Add("$sender", SqliteType.Text);
        var pSenderName = cmd.Parameters.Add("$senderName", SqliteType.Text);
        var pDirection = cmd.Parameters.Add("$direction", SqliteType.Text);
        var pMsgType = cmd.Parameters.Add("$msgType", SqliteType.Integer);
        var pContent = cmd.Parameters.Add("$content", SqliteType.Text);
        var pSentAt = cmd.Parameters.Add("$sentAt", SqliteType.Text);
        var pMsgUid = cmd.Parameters.Add("$msgUid", SqliteType.Text);

        var inserted = 0;
        foreach (var m in list)
        {
            pDedupe.Value = WechatDedupeKey(m.AccountWxid, m.MsgUid);
            if (seenCmd.ExecuteNonQuery() == 0)
            {
                continue;
            }

            pAccount.Value = m.AccountWxid;
            pChat.Value = m.ChatId;
            pChatName.Value = m.ChatName;
            pSender.Value = m.SenderWxid;
            pSenderName.Value = m.SenderName;
            pDirection.Value = m.Direction;
            pMsgType.Value = m.MsgType;
            pContent.Value = m.Content;
            pSentAt.Value = m.SentAt;
            pMsgUid.Value = m.MsgUid;
            inserted += cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return inserted;
    }

    public int DeleteWechatMessages(IReadOnlyList<long> ids)
    {
        if (ids.Count == 0)
        {
            return 0;
        }

        var total = 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        foreach (var chunk in Chunk(ids, 400))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            var names = new List<string>(chunk.Count);
            for (var i = 0; i < chunk.Count; i++)
            {
                var name = "$id" + i.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
                cmd.Parameters.AddWithValue(name, chunk[i]);
            }

            cmd.CommandText = $"DELETE FROM wechat_messages WHERE id IN ({string.Join(", ", names)});";
            total += cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return total;
    }

    public int DeleteFileEvents(IReadOnlyList<long> ids) => DeleteEventsById("file_events", ids);

    public int DeleteWebEvents(IReadOnlyList<long> ids) => DeleteEventsById("web_events", ids);

    private int DeleteEventsById(string table, IReadOnlyList<long> ids)
    {
        if (ids.Count == 0)
        {
            return 0;
        }

        var total = 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        foreach (var chunk in Chunk(ids, 400))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            var names = new List<string>(chunk.Count);
            for (var i = 0; i < chunk.Count; i++)
            {
                var name = "$id" + i.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
                cmd.Parameters.AddWithValue(name, chunk[i]);
            }

            cmd.CommandText = $"DELETE FROM {table} WHERE id IN ({string.Join(", ", names)});";
            total += cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return total;
    }

    public void CheckpointWal()
    {
        using var conn = Open();
        CheckpointTruncate(conn);
    }

    public List<WechatMessageRow> GetPendingWechatMessages(int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, account_wxid, chat_id, chat_name, sender_wxid, sender_name,
                   direction, msg_type, content, sent_at, msg_uid
            FROM wechat_messages
            WHERE reported = 0
            ORDER BY id
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var list = new List<WechatMessageRow>();
        while (reader.Read())
        {
            list.Add(new WechatMessageRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetInt32(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10)));
        }

        return list;
    }

    public Dictionary<string, long> GetWechatCursors(string source)
    {
        var cursors = new Dictionary<string, long>(StringComparer.Ordinal);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT table_name, last_local_id FROM wechat_cursors WHERE source = $source;";
        cmd.Parameters.AddWithValue("$source", source);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            cursors[reader.GetString(0)] = reader.GetInt64(1);
        }

        return cursors;
    }

    public string? GetWechatCursorGeneration(string source)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT generation FROM wechat_cursor_sources WHERE source = $source;";
        cmd.Parameters.AddWithValue("$source", source);
        return cmd.ExecuteScalar() as string;
    }

    public void SaveWechatCursors(
        string source,
        string generation,
        IReadOnlyDictionary<string, long> cursors,
        bool replaceAll)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        if (replaceAll)
        {
            using var reset = conn.CreateCommand();
            reset.Transaction = tx;
            reset.CommandText = "DELETE FROM wechat_cursors WHERE source = $source;";
            reset.Parameters.AddWithValue("$source", source);
            reset.ExecuteNonQuery();
        }

        using (var sourceCmd = conn.CreateCommand())
        {
            sourceCmd.Transaction = tx;
            sourceCmd.CommandText = """
                INSERT INTO wechat_cursor_sources (source, generation)
                VALUES ($source, $generation)
                ON CONFLICT(source) DO UPDATE SET
                    generation = excluded.generation;
                """;
            sourceCmd.Parameters.AddWithValue("$source", source);
            sourceCmd.Parameters.AddWithValue("$generation", generation);
            sourceCmd.ExecuteNonQuery();
        }

        if (cursors.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO wechat_cursors (source, table_name, last_local_id)
                VALUES ($source, $table, $last)
                ON CONFLICT(source, table_name) DO UPDATE SET
                    last_local_id = excluded.last_local_id;
                """;
            var pSource = cmd.Parameters.Add("$source", SqliteType.Text);
            var pTable = cmd.Parameters.Add("$table", SqliteType.Text);
            var pLast = cmd.Parameters.Add("$last", SqliteType.Integer);
            pSource.Value = source;
            foreach (var (table, last) in cursors)
            {
                pTable.Value = table;
                pLast.Value = last;
                cmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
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

        if (table is not ("file_events" or "web_events" or "app_usage" or "wechat_messages"))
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

    public int CleanupFileHistory(DateTime cutoffUtc)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM file_history WHERE ts < $cutoff;";
        cmd.Parameters.AddWithValue("$cutoff", ToTs(cutoffUtc));
        return cmd.ExecuteNonQuery();
    }

    public int CleanupSeenOlderThan(DateTime fileWebCutoffUtc, DateTime wechatCutoffUtc)
    {
        using var conn = Open();
        var total = 0;
        var fileWebCutoff = ToTs(fileWebCutoffUtc);
        foreach (var table in new[] { "file_seen", "web_seen" })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {table} WHERE seen_at = '' OR seen_at < $cutoff;";
            cmd.Parameters.AddWithValue("$cutoff", fileWebCutoff);
            total += cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM wechat_seen WHERE seen_at = '' OR seen_at < $cutoff;";
            cmd.Parameters.AddWithValue("$cutoff", ToTs(wechatCutoffUtc));
            total += cmd.ExecuteNonQuery();
        }

        return total;
    }

    public int CleanupReportedAppUsage(DateTime cutoffUtc)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM app_usage WHERE reported = 1 AND ts < $cutoff;";
        cmd.Parameters.AddWithValue("$cutoff", ToTs(cutoffUtc));
        return cmd.ExecuteNonQuery();
    }

    public bool HasFileEvent(string path, DateTime sinceUtc)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM file_history
            WHERE path_hash = $hash AND ts >= $since
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$hash", FilePathHash(path));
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
