using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ZstdSharp;

using LanMonitor.Agent.Storage;

namespace LanMonitor.Agent.WeChat;

/// <summary>
/// 读取 WeChat 4.x 本地加密数据库中的文本消息并写入本地待上报队列。
/// 主密钥由管理员通过 Agent 配置提供（当前版本不注入微信进程）。
/// </summary>
public sealed class WeChatCollectorService
{
    private const int BatchLimit = 200;
    private static readonly byte[] ZstdMagic = [0x28, 0xB5, 0x2F, 0xFD];

    private readonly EventStore _store;
    private readonly AgentOptions _options;
    private readonly HttpClient _http;
    private readonly Dictionary<string, string> _messageFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private string _validatedKey = "";
    private bool _sessionLoaded;
    private string _sessionSource = "";
    private string _sessionFingerprint = "";
    private string[] _sessionUsernames = Array.Empty<string>();
    private bool _contactsLoaded;
    private string _contactSource = "";
    private string _contactFingerprint = "";
    private List<(string Username, string Display)> _contacts = new();

    public WeChatCollectorService(EventStore store, AgentOptions options, HttpClient http)
    {
        _store = store;
        _options = options;
        _http = http;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (!_options.EnableWeChatCollector)
        {
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var lastMissingLog = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            if (WeChatKeyStore.LoadOrAdopt(_options) is null)
            {
                if (DateTime.UtcNow - lastMissingLog > TimeSpan.FromSeconds(60))
                {
                    lastMissingLog = DateTime.UtcNow;
                    AgentLog.Warn(
                        "wechat collector is waiting for a master key (configure WeChatMasterKey or enable WeChat key capture)");
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            try
            {
                await CollectOnceAsync(ct).ConfigureAwait(false);
                await UploadOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AgentLog.Warn("wechat collection failed: " + ex.Message);
            }

            try
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(Math.Max(15, _options.WeChatPollSeconds)),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async Task<int> CollectOnceAsync(CancellationToken ct)
    {
        if (!_options.EnableWeChatCollector)
        {
            AgentLog.Warn("wechat collector is disabled");
            return 0;
        }

        var key = WeChatKeyStore.LoadOrAdopt(_options);
        if (key is null)
        {
            AgentLog.Warn("wechat master key is missing or invalid (need 64 hex chars)");
            return 0;
        }

        var overallStart = PhaseMetrics.Take();
        var profile = WeChatAccountDiscovery.Resolve(_options);
        if (profile is null)
        {
            AgentLog.Warn("wechat profile not found");
            return 0;
        }

        var tempDir = Path.Combine(
            Path.GetTempPath(),
            "wpscloudkit-wechat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sessionEncrypted = Path.Combine(profile.DbStorageDir, "session", "session.db");
            if (!File.Exists(sessionEncrypted))
            {
                AgentLog.Warn("wechat session.db not found");
                return 0;
            }

            if (!string.Equals(_validatedKey, key, StringComparison.Ordinal))
            {
                var verifyStart = PhaseMetrics.Take();
                if (!WeChatCrypto.TryVerifyMasterKey(key, sessionEncrypted, out var verifyError))
                {
                    AgentLog.Warn("wechat key validation failed: " + verifyError);
                    return 0;
                }

                _validatedKey = key;
                _sessionLoaded = false;
                _contactsLoaded = false;
                _messageFingerprints.Clear();
                AgentLog.Info(PhaseMetrics.Format("wechat.verify_key", verifyStart));
            }

            string[] sessionUsernames;
            var sessionSig = GetFileSetSignature(sessionEncrypted);
            if (_sessionLoaded && _sessionSource == sessionEncrypted && _sessionFingerprint == sessionSig)
            {
                sessionUsernames = _sessionUsernames;
            }
            else
            {
                var phaseStart = PhaseMetrics.Take();
                var tempSession = Path.Combine(tempDir, "session.db");
                if (TryDecryptFile(sessionEncrypted, tempSession, out var sessionError))
                {
                    var names = ReadSessionUsernames(tempSession).ToArray();
                    _sessionUsernames = names;
                    _sessionSource = sessionEncrypted;
                    _sessionFingerprint = sessionSig;
                    _sessionLoaded = true;
                    sessionUsernames = names;
                    AgentLog.Info(PhaseMetrics.Format("wechat.session", phaseStart, $"usernames={names.Length}"));
                }
                else
                {
                    AgentLog.Warn("wechat session.db decrypt failed: " + sessionError);
                    sessionUsernames = _sessionLoaded && _sessionSource == sessionEncrypted
                        ? _sessionUsernames
                        : Array.Empty<string>();
                    AgentLog.Info(PhaseMetrics.Format("wechat.session_failed", phaseStart));
                }
            }

            List<(string Username, string Display)> contactList;
            var contactEncrypted = Path.Combine(profile.DbStorageDir, "contact", "contact.db");
            if (!File.Exists(contactEncrypted))
            {
                contactList = _contactsLoaded && _contactSource == contactEncrypted
                    ? _contacts
                    : new List<(string Username, string Display)>();
            }
            else
            {
                var contactSig = GetFileSetSignature(contactEncrypted);
                if (_contactsLoaded && _contactSource == contactEncrypted && _contactFingerprint == contactSig)
                {
                    contactList = _contacts;
                }
                else
                {
                    var phaseStart = PhaseMetrics.Take();
                    var tempContact = Path.Combine(tempDir, "contact.db");
                    if (TryDecryptFile(contactEncrypted, tempContact, out var contactError))
                    {
                        var list = ReadContacts(tempContact);
                        _contacts = list;
                        _contactSource = contactEncrypted;
                        _contactFingerprint = contactSig;
                        _contactsLoaded = true;
                        contactList = list;
                        AgentLog.Info(PhaseMetrics.Format("wechat.contact", phaseStart, $"contacts={list.Count}"));
                    }
                    else
                    {
                        AgentLog.Warn("wechat contact.db decrypt failed: " + contactError);
                        contactList = _contactsLoaded && _contactSource == contactEncrypted
                            ? _contacts
                            : new List<(string Username, string Display)>();
                        AgentLog.Info(PhaseMetrics.Format("wechat.contact_failed", phaseStart));
                    }
                }
            }

            var contacts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var usernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var username in sessionUsernames)
            {
                usernames.Add(username);
            }

            foreach (var (username, display) in contactList)
            {
                contacts[username] = display;
                usernames.Add(username);
            }

            var tableToUser = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var username in usernames)
            {
                tableToUser[MsgTableName(username)] = username;
            }

            var messageDir = Path.Combine(profile.DbStorageDir, "message");
            if (!Directory.Exists(messageDir))
            {
                AgentLog.Warn("wechat message directory not found");
                return 0;
            }

            var files = Directory.EnumerateFiles(messageDir, "message_*.db")
                .Where(f =>
                {
                    var name = Path.GetFileName(f);
                    return !name.Contains("_fts", StringComparison.OrdinalIgnoreCase)
                        && !name.Equals("message_resource.db", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var totalParsed = 0;
            var totalInserted = 0;
            var processedDbs = 0;
            var skippedDbs = 0;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(file);
                var generation = GetWechatSourceGeneration(file);
                var fingerprint = GetFileSetSignature(file) + "|" + generation;
                if (_messageFingerprints.TryGetValue(file, out var previousFingerprint) &&
                    previousFingerprint == fingerprint)
                {
                    skippedDbs++;
                    continue;
                }

                var decryptStart = PhaseMetrics.Take();
                var decryptedPath = Path.Combine(tempDir, fileName);
                if (!TryDecryptFile(file, decryptedPath, out var decryptError))
                {
                    AgentLog.Warn($"wechat db decrypt failed ({fileName}): {decryptError}");
                    AgentLog.Info(PhaseMetrics.Format("wechat.decrypt_failed", decryptStart, $"db={fileName}"));
                    continue;
                }

                AgentLog.Info(PhaseMetrics.Format("wechat.decrypt", decryptStart, $"db={fileName}"));
                var fileRows = new List<WechatMessageRow>();
                var cursorUpdates = new Dictionary<string, long>(StringComparer.Ordinal);
                var sourceKey = profile.Wxid + "|" + fileName;
                var generationChanged = !string.Equals(
                    _store.GetWechatCursorGeneration(sourceKey),
                    generation,
                    StringComparison.Ordinal);
                try
                {
                    var parseStart = PhaseMetrics.Take();
                    var cursors = generationChanged
                        ? new Dictionary<string, long>(StringComparer.Ordinal)
                        : _store.GetWechatCursors(sourceKey);
                    ReadMessageDb(
                        decryptedPath,
                        profile.Wxid,
                        contacts,
                        tableToUser,
                        fileRows,
                        cursors,
                        cursorUpdates);
                    AgentLog.Info(PhaseMetrics.Format(
                        "wechat.parse",
                        parseStart,
                        $"db={fileName} rows={fileRows.Count} tables={cursorUpdates.Count}"));
                }
                catch (Exception ex)
                {
                    AgentLog.Warn($"wechat db parse failed ({fileName}): {ex.Message}");
                    continue;
                }

                var insertStart = PhaseMetrics.Take();
                try
                {
                    var inserted = _store.InsertWechatMessages(fileRows);
                    _store.SaveWechatCursors(sourceKey, generation, cursorUpdates, replaceAll: generationChanged);
                    _messageFingerprints[file] = fingerprint;
                    totalParsed += fileRows.Count;
                    totalInserted += inserted;
                    processedDbs++;
                    AgentLog.Info(PhaseMetrics.Format(
                        "wechat.insert",
                        insertStart,
                        $"db={fileName} parsed={fileRows.Count} inserted={inserted}"));
                }
                catch (Exception ex)
                {
                    AgentLog.Warn($"wechat db insert failed ({fileName}): {ex.Message}");
                }
            }

            var summary =
                $"parsed={totalParsed}, inserted={totalInserted}, processedDbs={processedDbs}, skippedDbs={skippedDbs}";
            AgentLog.Info("wechat collection: " + summary);
            AgentLog.Info(PhaseMetrics.Format("wechat.collect", overallStart, summary));
            return totalInserted;
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // ignore cleanup errors
            }
        }
    }

    public async Task<bool> UploadOnceAsync(CancellationToken ct)
    {
        var baseUrl = _options.ServerUrl.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return false;
        }

        var uploadStart = PhaseMetrics.Take();
        var batches = 0;
        var sent = 0;
        while (!ct.IsCancellationRequested)
        {
            var rows = _store.GetPendingWechatMessages(BatchLimit);
            if (rows.Count == 0)
            {
                if (batches > 0)
                {
                    AgentLog.Info(PhaseMetrics.Format(
                        "wechat.upload",
                        uploadStart,
                        $"batches={batches} messages={sent}"));
                    _store.CheckpointWal();
                }

                return true;
            }

            var payload = new WechatUploadPayload
            {
                Messages = rows.Select(r => new WechatMessagePayload
                {
                    AccountWxid = r.AccountWxid,
                    ChatId = r.ChatId,
                    ChatName = r.ChatName,
                    SenderWxid = r.SenderWxid,
                    SenderName = r.SenderName,
                    Direction = r.Direction,
                    MsgType = r.MsgType,
                    Content = r.Content,
                    SentAt = r.SentAt,
                    MsgUid = r.MsgUid,
                }).ToList(),
            };

            var json = JsonSerializer.Serialize(
                payload,
                AgentJsonContext.Default.WechatUploadPayload);
            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                baseUrl + "/api/v1/wechat/messages")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(_options.Token))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.Token);
            }

            req.Headers.TryAddWithoutValidation("X-Agent-Id", _options.EffectiveAgentId);
            try
            {
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    AgentLog.Warn(
                        $"wechat upload rejected: status={(int)resp.StatusCode}, body={Truncate(body, 300)}");
                    return false;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AgentLog.Warn("wechat upload failed: " + ex.Message);
                return false;
            }

            // 已成功上报的消息不再保留在本地：wechat_seen 中的哈希用于去重。
            _store.DeleteWechatMessages(rows.Select(r => r.Id).ToList());
            batches++;
            sent += rows.Count;
        }

        if (batches > 0)
        {
            AgentLog.Info(PhaseMetrics.Format(
                "wechat.upload",
                uploadStart,
                $"batches={batches} messages={sent}"));
            _store.CheckpointWal();
        }

        return true;
    }

    private static string GetFileSetSignature(string path)
    {
        var builder = new StringBuilder();
        foreach (var suffix in new[] { "", "-wal", "-journal" })
        {
            var filePath = path + suffix;
            try
            {
                var info = new FileInfo(filePath);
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
            catch
            {
                builder.Append(suffix).Append(":?;");
            }
        }

        return builder.ToString();
    }

    private static string GetWechatSourceGeneration(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var salt = new byte[16];
            if (stream.ReadAtLeast(salt, salt.Length, throwOnEndOfStream: false) < salt.Length)
            {
                return "";
            }

            var input = Encoding.UTF8.GetBytes(
                Convert.ToHexString(salt) + ":" + File.GetCreationTimeUtc(path).Ticks);
            return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    private bool TryDecryptFile(string sourcePath, string destPath, out string? error)
    {
        error = null;
        try
        {
            if (!WeChatCrypto.TryDecryptDatabase(
                sourcePath,
                destPath,
                _options.WeChatMasterKey,
                out error))
            {
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void ReadMessageDb(
        string dbPath,
        string accountWxid,
        IReadOnlyDictionary<string, string> contacts,
        IReadOnlyDictionary<string, string> tableToUser,
        List<WechatMessageRow> output,
        IReadOnlyDictionary<string, long>? cursors = null,
        IDictionary<string, long>? cursorUpdates = null)
    {
        using var conn = OpenReadOnly(dbPath);
        var name2Id = new Dictionary<long, string>();
        if (TableExists(conn, "Name2Id"))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT rowid, user_name FROM Name2Id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                {
                    name2Id[ToLong(reader.GetValue(0))] = reader.GetString(1);
                }
            }
        }

        var tables = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT name FROM sqlite_master
                WHERE type = 'table' AND name LIKE 'Msg_%'
                ORDER BY name;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (var table in tables)
        {
            var columns = GetColumns(conn, table);
            if (!columns.Contains("local_id") ||
                !columns.Contains("create_time") ||
                !columns.Contains("real_sender_id") ||
                !columns.Contains("local_type") ||
                !columns.Contains("message_content"))
            {
                continue;
            }

            var hasServerId = columns.Contains("server_id");
            var hasCompress = columns.Contains("compress_content");
            var cursor = 0L;
            if (cursors is not null && cursors.TryGetValue(table, out var knownCursor))
            {
                cursor = knownCursor;
                using var maxCmd = conn.CreateCommand();
                maxCmd.CommandText = $"SELECT MAX(local_id) FROM {QuoteIdentifier(table)};";
                var maxLocalId = ToLong(maxCmd.ExecuteScalar());
                if (maxLocalId == 0)
                {
                    cursorUpdates?[table] = 0;
                    continue;
                }

                if (maxLocalId < cursor)
                {
                    // 数据库轮转/重建后 local_id 重新计数，重置水位线。
                    cursor = 0;
                }
                else if (cursor > 0 && maxLocalId == cursor)
                {
                    cursorUpdates?[table] = cursor;
                    continue;
                }
            }

            var sql = $"""
                SELECT local_id,
                       {(hasServerId ? "server_id" : "NULL")},
                       create_time, real_sender_id, local_type,
                       message_content,
                       {(hasCompress ? "compress_content" : "NULL")}
                FROM {QuoteIdentifier(table)}
                WHERE local_id > $cursor
                ORDER BY local_id;
                """;

            var chatUser = tableToUser.TryGetValue(table, out var user) ? user : table;
            var isGroup = chatUser.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase);
            var chatName = contacts.TryGetValue(chatUser, out var name) ? name : chatUser;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$cursor", cursor);
            using var reader = cmd.ExecuteReader();
            var maxSeen = cursor;
            while (reader.Read())
            {
                var localId = ToLong(reader.IsDBNull(0) ? null : reader.GetValue(0));
                if (localId > maxSeen)
                {
                    maxSeen = localId;
                }

                var serverId = hasServerId && !reader.IsDBNull(1) ? ToLong(reader.GetValue(1)) : 0;
                var createTime = ToLong(reader.IsDBNull(2) ? null : reader.GetValue(2));
                var senderId = ToLong(reader.IsDBNull(3) ? null : reader.GetValue(3));
                var msgType = ToLong(reader.IsDBNull(4) ? null : reader.GetValue(4));
                if (msgType != 1)
                {
                    continue;
                }

                var contentBytes = ToBytes(reader.IsDBNull(5) ? null : reader.GetValue(5));
                var compressBytes = hasCompress && !reader.IsDBNull(6)
                    ? ToBytes(reader.GetValue(6))
                    : null;
                var text = ExtractText(contentBytes, compressBytes);
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                text = text.Trim();
                if (text.Length > 20000)
                {
                    text = text[..20000];
                }

                var senderRaw = name2Id.TryGetValue(senderId, out var raw) ? raw : "";
                var isSelf = accountWxid.Length > 0
                    && string.Equals(senderRaw, accountWxid, StringComparison.Ordinal);
                string direction;
                string senderWxid;
                if (isGroup)
                {
                    direction = isSelf ? "out" : "in";
                    senderWxid = string.IsNullOrEmpty(senderRaw) ? "unknown" : senderRaw;
                }
                else if (isSelf)
                {
                    direction = "out";
                    senderWxid = accountWxid;
                }
                else
                {
                    direction = "in";
                    senderWxid = chatUser;
                }

                var senderName = string.Equals(direction, "out", StringComparison.Ordinal)
                    ? "我"
                    : contacts.TryGetValue(senderWxid, out var display) ? display : senderWxid;

                DateTimeOffset sentAt;
                try
                {
                    sentAt = DateTimeOffset.FromUnixTimeSeconds(createTime).ToUniversalTime();
                }
                catch
                {
                    continue;
                }

                var msgUid = BuildMsgUid(chatUser, localId, createTime, senderId, serverId, text);
                output.Add(new WechatMessageRow(
                    0,
                    accountWxid,
                    chatUser,
                    chatName,
                    senderWxid,
                    senderName,
                    direction,
                    1,
                    text,
                    sentAt.ToString("O", CultureInfo.InvariantCulture),
                    msgUid));
            }

            cursorUpdates?[table] = maxSeen;
        }
    }

    private static string BuildMsgUid(
        string chatId,
        long localId,
        long createTime,
        long senderId,
        long serverId,
        string content)
    {
        if (serverId > 0)
        {
            return $"srv:{chatId}:{serverId}";
        }

        var hashInput = $"{chatId}\n{localId}\n{createTime}\n{senderId}\n{content}";
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(hashInput))).ToLowerInvariant();
        return $"h:{chatId}:{localId}:{hash[..24]}";
    }

    private static string ExtractText(byte[]? contentBytes, byte[]? compressBytes)
    {
        byte[]? data = null;
        if (compressBytes is { Length: >= 4 } && StartsWithZstdMagic(compressBytes))
        {
            data = DecompressZstd(compressBytes);
        }

        data ??= contentBytes;
        if (data is null || data.Length == 0)
        {
            return "";
        }

        if (StartsWithZstdMagic(data))
        {
            var decompressed = DecompressZstd(data);
            if (decompressed is not null)
            {
                data = decompressed;
            }
        }

        return Encoding.UTF8.GetString(data);
    }

    private static byte[]? DecompressZstd(byte[] data)
    {
        try
        {
            using var decompressor = new Decompressor();
            return decompressor.Unwrap(data).ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool StartsWithZstdMagic(byte[] data)
    {
        return data.Length >= ZstdMagic.Length
            && data[0] == ZstdMagic[0]
            && data[1] == ZstdMagic[1]
            && data[2] == ZstdMagic[2]
            && data[3] == ZstdMagic[3];
    }

    private static string MsgTableName(string username)
    {
        var hash = Md5Hex(Encoding.UTF8.GetBytes(username));
        return "Msg_" + hash;
    }

    private static string Md5Hex(byte[] data)
    {
        return Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
    }

    public static List<(string Username, string Display)> ReadContacts(string dbPath)
    {
        var list = new List<(string Username, string Display)>();
        using var conn = OpenReadOnly(dbPath);
        if (!TableExists(conn, "contact"))
        {
            return list;
        }

        var columns = GetColumns(conn, "contact");
        if (!columns.Contains("username"))
        {
            return list;
        }

        var remark = columns.Contains("remark") ? "COALESCE(remark, '')" : "''";
        var nickname = columns.Contains("nick_name") ? "COALESCE(nick_name, '')" : "''";
        var alias = columns.Contains("alias") ? "COALESCE(alias, '')" : "''";
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT username, {remark}, {nickname}, {alias} FROM contact;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0))
            {
                continue;
            }

            var username = reader.GetString(0);
            var display = FirstNonEmpty(
                ReadString(reader, 1),
                ReadString(reader, 2),
                ReadString(reader, 3),
                username);
            list.Add((username, display));
        }

        return list;
    }

    public static List<string> ReadSessionUsernames(string dbPath)
    {
        var list = new List<string>();
        using var conn = OpenReadOnly(dbPath);
        if (!TableExists(conn, "SessionTable"))
        {
            return list;
        }

        var columns = GetColumns(conn, "SessionTable");
        if (!columns.Contains("username"))
        {
            return list;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT username FROM SessionTable;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(0))
            {
                var username = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(username))
                {
                    list.Add(username);
                }
            }
        }

        return list;
    }

    private static string ReadString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetValue(ordinal)?.ToString() ?? "";

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }

        return "";
    }

    private static HashSet<string> GetColumns(SqliteConnection conn, string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({QuoteIdentifier(table)});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1))
            {
                columns.Add(reader.GetString(1));
            }
        }

        return columns;
    }

    private static bool TableExists(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM sqlite_master
            WHERE type = 'table' AND name = $name
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$name", table);
        return cmd.ExecuteScalar() is not null;
    }

    private static string QuoteIdentifier(string name) =>
        "\"" + name.Replace("\"", "\"\"") + "\"";

    private static SqliteConnection OpenReadOnly(string path)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        return conn;
    }

    private static long ToLong(object? value)
    {
        try
        {
            return value switch
            {
                null => 0,
                long l => l,
                int i => i,
                uint u => u,
                double d => (long)d,
                string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            };
        }
        catch
        {
            return 0;
        }
    }

    private static byte[]? ToBytes(object? value)
    {
        return value switch
        {
            null => null,
            byte[] bytes => bytes,
            string s => Encoding.UTF8.GetBytes(s),
            _ => null,
        };
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
