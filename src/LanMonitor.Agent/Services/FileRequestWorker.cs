using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using LanMonitor.Agent.Security;
using LanMonitor.Agent.Storage;

namespace LanMonitor.Agent.Services;

/// <summary>
/// 拉取服务端下发的文件请求，校验路径后只读回传：
/// meta（元数据）、preview（前 N 字节）、download（分块整文件）。
/// </summary>
public sealed class FileRequestWorker
{
    private readonly EventStore _store;
    private readonly HttpClient _http;
    private readonly AgentOptions _options;
    private readonly Func<CancellationToken, Task>? _onCollectNow;
    private readonly HashSet<string> _processed = new(StringComparer.OrdinalIgnoreCase);
    private int _remoteVersion;

    public FileRequestWorker(
        EventStore store,
        HttpClient http,
        AgentOptions options,
        Func<CancellationToken, Task>? onCollectNow = null)
    {
        _store = store;
        _http = http;
        _options = options;
        _onCollectNow = onCollectNow;

        var remote = RemoteSettingsStore.Load(options.EffectiveDataDir);
        if (remote is not null)
        {
            RemoteSettingsStore.Apply(remote, options);
            _remoteVersion = remote.Version;
        }
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        await ReportStateAsync(stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            var interval = TimeSpan.FromSeconds(Math.Max(3, _options.FileRequests.PollIntervalSeconds));
            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_options.FileRequests.Enabled)
            {
                continue;
            }

            try
            {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AgentLog.Warn("file request poll failed: " + ex.Message);
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var opts = _options;
        var baseUrl = opts.ServerUrl.TrimEnd('/');
        var agentId = opts.EffectiveAgentId;
        var url = $"{baseUrl}/api/v1/requests?agent_id={Uri.EscapeDataString(agentId)}&status=pending" +
                  (_remoteVersion > 0 ? $"&cfgv={_remoteVersion}" : "");

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddAuth(req, opts);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (ApplyRemoteSettings(doc.RootElement))
        {
            await ReportStateAsync(ct).ConfigureAwait(false);
        }

        await HandleCommandsAsync(doc.RootElement, ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("requests", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in arr.EnumerateArray())
        {
            var id = ReadStringOrNumber(item, "id");
            var path = ReadStringOrNumber(item, "path");
            var mode = ReadStringOrNumber(item, "mode") ?? "download";
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            if (!_processed.Add(id))
            {
                continue;
            }

            if (_processed.Count > 5000)
            {
                _processed.Clear();
            }

            await HandleRequestAsync(opts, baseUrl, id, path, mode, ct).ConfigureAwait(false);
        }
    }

    private bool ApplyRemoteSettings(JsonElement root)
    {
        if (!root.TryGetProperty("settings", out var settingsEl) ||
            settingsEl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!settingsEl.TryGetProperty("version", out var versionEl) ||
            versionEl.ValueKind != JsonValueKind.Number ||
            !versionEl.TryGetInt32(out var version) ||
            version == _remoteVersion)
        {
            return false;
        }

        var remote = new RemoteSettings { Version = version };

        if (settingsEl.TryGetProperty("allowedRoots", out var rootsEl) &&
            rootsEl.ValueKind == JsonValueKind.Array)
        {
            var roots = new List<string>();
            foreach (var item in rootsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    roots.Add(value.Trim());
                }
            }

            remote.AllowedRoots = roots.ToArray();
        }

        if (settingsEl.TryGetProperty("requirePathInHistory", out var reqEl) &&
            (reqEl.ValueKind == JsonValueKind.True || reqEl.ValueKind == JsonValueKind.False))
        {
            remote.RequirePathInHistory = reqEl.GetBoolean();
        }

        if (settingsEl.TryGetProperty("historyLookbackDays", out var daysEl) &&
            daysEl.ValueKind == JsonValueKind.Number &&
            daysEl.TryGetInt32(out var days))
        {
            remote.HistoryLookbackDays = days;
        }

        RemoteSettingsStore.Apply(remote, _options);
        RemoteSettingsStore.Save(_options.EffectiveDataDir, remote);
        _remoteVersion = version;
        AgentLog.Info(
            $"remote settings applied: version={version}, allowedRoots=[{string.Join("; ", _options.FileRequests.AllowedRoots)}], " +
            $"requirePathInHistory={_options.FileRequests.RequirePathInHistory}, historyLookbackDays={_options.FileRequests.HistoryLookbackDays}");
        return true;
    }

    private async Task ReportStateAsync(CancellationToken ct)
    {
        try
        {
            var baseUrl = _options.ServerUrl.TrimEnd('/');
            var fr = _options.FileRequests;
            var state = new AgentStatePayload
            {
                AllowedRoots = fr.AllowedRoots,
                RequirePathInHistory = fr.RequirePathInHistory,
                HistoryLookbackDays = fr.HistoryLookbackDays,
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/v1/agent/state");
            var json = JsonSerializer.Serialize(state, AgentJsonContext.Default.AgentStatePayload);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            AddAuth(req, _options);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                AgentLog.Warn($"agent state report rejected: status={(int)resp.StatusCode}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AgentLog.Warn("agent state report failed: " + ex.Message);
        }
    }

    private async Task HandleCommandsAsync(JsonElement root, CancellationToken ct)
    {
        if (!root.TryGetProperty("commands", out var commandsEl) ||
            commandsEl.ValueKind != JsonValueKind.Array ||
            _onCollectNow is null)
        {
            return;
        }

        foreach (var cmd in commandsEl.EnumerateArray())
        {
            if (cmd.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var type = ReadStringOrNumber(cmd, "type");
            if (!string.Equals(type, "collect_now", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AgentLog.Info("command received: collect_now");
            try
            {
                await _onCollectNow(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AgentLog.Warn("collect_now failed: " + ex.Message);
            }
        }
    }

    private async Task HandleRequestAsync(
        AgentOptions opts,
        string baseUrl,
        string requestId,
        string rawPath,
        string mode,
        CancellationToken ct)
    {
        var fr = opts.FileRequests;
        try
        {
            if (mode is not ("meta" or "preview" or "download"))
            {
                await PostResultAsync(baseUrl, opts, requestId, Fail("unsupported_mode"), ct).ConfigureAwait(false);
                return;
            }

            if (!PathPolicy.TryValidateFile(rawPath, fr, out var fullPath, out var reason))
            {
                AgentLog.Info($"file request {requestId} rejected: {reason}");
                await PostResultAsync(baseUrl, opts, requestId, Fail(reason), ct).ConfigureAwait(false);
                return;
            }

            if (fr.RequirePathInHistory)
            {
                var lookback = DateTime.UtcNow.AddDays(-Math.Max(1, fr.HistoryLookbackDays));
                if (!_store.HasFileEvent(fullPath, lookback))
                {
                    AgentLog.Info($"file request {requestId} rejected: path_not_in_history");
                    await PostResultAsync(baseUrl, opts, requestId, Fail("path_not_in_history"), ct)
                        .ConfigureAwait(false);
                    return;
                }
            }

            var info = new FileInfo(fullPath);
            if (mode == "meta")
            {
                var meta = new RequestResult
                {
                    Status = "done",
                    Mode = "meta",
                    Size = info.Length,
                    LastWriteUtc = info.LastWriteTimeUtc.ToString("O"),
                    CreatedUtc = info.CreationTimeUtc.ToString("O"),
                };
                await PostResultAsync(baseUrl, opts, requestId, meta, ct).ConfigureAwait(false);
                return;
            }

            if (mode == "preview")
            {
                await HandlePreviewAsync(opts, baseUrl, requestId, fullPath, info, ct).ConfigureAwait(false);
                return;
            }

            await HandleDownloadAsync(opts, baseUrl, requestId, fullPath, info, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"file request {requestId} failed: {ex.Message}");
            try
            {
                await PostResultAsync(baseUrl, opts, requestId, Fail("internal_error: " + ex.Message), ct)
                    .ConfigureAwait(false);
            }
            catch
            {
                // 忽略上报失败
            }
        }
    }

    private async Task HandlePreviewAsync(
        AgentOptions opts,
        string baseUrl,
        string requestId,
        string fullPath,
        FileInfo info,
        CancellationToken ct)
    {
        var maxPreview = Math.Max(1024, opts.FileRequests.MaxPreviewBytes);
        var length = (int)Math.Min(info.Length, maxPreview);
        var buffer = new byte[length];
        var read = 0;
        using (var fs = OpenReadShared(fullPath))
        {
            while (read < length)
            {
                var n = await fs.ReadAsync(buffer.AsMemory(read, length - read), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }
        }

        if (read < buffer.Length)
        {
            Array.Resize(ref buffer, read);
        }

        var truncated = info.Length > read;
        if (!await UploadChunkAsync(baseUrl, opts, requestId, 0, 1, buffer, truncated, ct).ConfigureAwait(false))
        {
            await PostResultAsync(baseUrl, opts, requestId, Fail("upload_failed"), ct).ConfigureAwait(false);
            return;
        }

        var result = new RequestResult
        {
            Status = "done",
            Mode = "preview",
            Size = info.Length,
            ReturnedBytes = read,
            Truncated = truncated,
            Sha256 = Convert.ToHexString(SHA256.HashData(buffer)).ToLowerInvariant(),
        };
        await PostResultAsync(baseUrl, opts, requestId, result, ct).ConfigureAwait(false);
    }

    private async Task HandleDownloadAsync(
        AgentOptions opts,
        string baseUrl,
        string requestId,
        string fullPath,
        FileInfo info,
        CancellationToken ct)
    {
        var fr = opts.FileRequests;
        if (info.Length > fr.MaxFileSizeBytes)
        {
            await PostResultAsync(baseUrl, opts, requestId, Fail("file_too_large"), ct).ConfigureAwait(false);
            return;
        }

        var chunkSize = Math.Max(4096, fr.ChunkSizeBytes);
        var totalChunks = info.Length == 0 ? 1 : (int)((info.Length + chunkSize - 1) / chunkSize);
        var buffer = new byte[chunkSize];
        var seq = 0;
        long remaining = info.Length;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var fs = OpenReadShared(fullPath))
        {
            while (remaining > 0 || seq == 0)
            {
                var toRead = (int)Math.Min(chunkSize, remaining);
                var read = 0;
                while (read < toRead)
                {
                    var n = await fs.ReadAsync(buffer.AsMemory(read, toRead - read), ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }

                    read += n;
                }

                if (read == 0 && seq > 0)
                {
                    break;
                }

                sha.AppendData(buffer, 0, read);
                var chunk = read == buffer.Length ? buffer : buffer[..read];
                if (!await UploadChunkAsync(baseUrl, opts, requestId, seq, totalChunks, chunk, false, ct)
                        .ConfigureAwait(false))
                {
                    await PostResultAsync(baseUrl, opts, requestId, Fail("upload_failed"), ct).ConfigureAwait(false);
                    return;
                }

                remaining -= read;
                seq++;
                if (remaining <= 0)
                {
                    break;
                }
            }
        }

        if (seq != totalChunks)
        {
            await PostResultAsync(baseUrl, opts, requestId, Fail("file_changed_during_read"), ct)
                .ConfigureAwait(false);
            return;
        }

        var result = new RequestResult
        {
            Status = "done",
            Mode = "download",
            Size = info.Length,
            Sha256 = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(),
        };
        await PostResultAsync(baseUrl, opts, requestId, result, ct).ConfigureAwait(false);
    }

    private async Task<bool> UploadChunkAsync(
        string baseUrl,
        AgentOptions opts,
        string requestId,
        int seq,
        int total,
        byte[] data,
        bool partial,
        CancellationToken ct)
    {
        var url = $"{baseUrl}/api/v1/file-chunk?request_id={Uri.EscapeDataString(requestId)}&seq={seq}&total={total}" +
                  (partial ? "&partial=true" : "");
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Content = new ByteArrayContent(data);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        AddAuth(req, opts);

        try
        {
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                AgentLog.Warn(
                    $"chunk upload rejected: request={requestId}, seq={seq}, status={(int)resp.StatusCode}, body={Truncate(body, 200)}");
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"chunk upload failed: request={requestId}, seq={seq}, error={ex.Message}");
            return false;
        }
    }

    private async Task PostResultAsync(
        string baseUrl,
        AgentOptions opts,
        string requestId,
        RequestResult result,
        CancellationToken ct)
    {
        var url = $"{baseUrl}/api/v1/requests/{Uri.EscapeDataString(requestId)}/result";
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        var json = JsonSerializer.Serialize(result, AgentJsonContext.Default.RequestResult);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        AddAuth(req, opts);

        try
        {
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                AgentLog.Warn($"file result rejected: request={requestId}, status={(int)resp.StatusCode}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"file result post failed: request={requestId}, error={ex.Message}");
        }
    }

    private static RequestResult Fail(string reason) => new()
    {
        Status = "failed",
        Error = reason,
    };

    private static void AddAuth(HttpRequestMessage req, AgentOptions opts)
    {
        if (!string.IsNullOrWhiteSpace(opts.Token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.Token);
        }

        req.Headers.TryAddWithoutValidation("X-Agent-Id", opts.EffectiveAgentId);
    }

    private static FileStream OpenReadShared(string path) =>
        new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.SequentialScan);

    private static string? ReadStringOrNumber(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
