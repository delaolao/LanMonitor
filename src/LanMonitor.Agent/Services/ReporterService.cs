using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using LanMonitor.Agent.Storage;

namespace LanMonitor.Agent.Services;

public sealed class ReporterService
{
    private const int BatchLimit = 500;

    private readonly EventStore _store;
    private readonly HttpClient _http;
    private readonly AgentOptions _options;

    public ReporterService(EventStore store, HttpClient http, AgentOptions options)
    {
        _store = store;
        _http = http;
        _options = options;
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = ComputeNextDelay(_options);
            try
            {
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await ReportOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AgentLog.Error("report cycle failed", ex);
            }
        }
    }

    /// <summary>把最近窗口内未上报的记录分批发出；全部成功返回 true。</summary>
    public async Task<bool> ReportOnceAsync(CancellationToken ct)
    {
        var opts = _options;
        var baseUrl = opts.ServerUrl.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            AgentLog.Warn("ServerUrl is not configured");
            return false;
        }

        var agentId = opts.EffectiveAgentId;
        var now = DateTime.UtcNow;
        var since = now - opts.CollectionWindow;
        var phaseStart = PhaseMetrics.Take();
        var sentAny = false;
        var batches = 0;

        while (!ct.IsCancellationRequested)
        {
            var files = _store.GetPendingFileEvents(since, BatchLimit);
            var web = _store.GetPendingWebEvents(since, BatchLimit);
            var apps = _store.GetPendingAppUsage(since, BatchLimit);
            if (files.Count == 0 && web.Count == 0 && apps.Count == 0)
            {
                break;
            }

            var payload = BuildPayload(agentId, now, since, files, web, apps);
            if (!await PostReportAsync(baseUrl, opts, payload, ct).ConfigureAwait(false))
            {
                if (sentAny)
                {
                    _store.CheckpointWal();
                }

                return false;
            }

            // 文件和网页事件上报成功后立即删除本地明细；去重哈希和文件路径哈希仍保留。
            _store.DeleteFileEvents(files.Select(f => f.Id).ToList());
            _store.DeleteWebEvents(web.Select(w => w.Id).ToList());
            _store.MarkReported("app_usage", apps.Select(a => a.Id).ToList());
            sentAny = true;
            batches++;
        }

        if (sentAny)
        {
            AgentLog.Info("report sent: " + _store.GetStats());
            AgentLog.Info(PhaseMetrics.Format("report.cycle", phaseStart, $"batches={batches}"));
            _store.CheckpointWal();
        }

        return true;
    }

    private async Task<bool> PostReportAsync(
        string baseUrl,
        AgentOptions opts,
        ReportPayload payload,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/v1/report");
        var json = JsonSerializer.Serialize(payload, AgentJsonContext.Default.ReportPayload);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        AddAuth(req, opts);

        try
        {
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                AgentLog.Warn($"report rejected: status={(int)resp.StatusCode}, body={Truncate(body, 300)}");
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
            AgentLog.Warn("report failed: " + ex.Message);
            return false;
        }
    }

    private static void AddAuth(HttpRequestMessage req, AgentOptions opts)
    {
        if (!string.IsNullOrWhiteSpace(opts.Token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.Token);
        }

        req.Headers.TryAddWithoutValidation("X-Agent-Id", opts.EffectiveAgentId);
    }

    private static ReportPayload BuildPayload(
        string agentId,
        DateTime now,
        DateTime windowStart,
        IReadOnlyList<FileEventRow> files,
        IReadOnlyList<WebEventRow> web,
        IReadOnlyList<AppUsageRow> apps) => new()
    {
        AgentId = agentId,
        BatchId = Guid.NewGuid().ToString("N"),
        WindowStart = windowStart.ToString("O"),
        WindowEnd = now.ToString("O"),
        Files = files.Select(f => new FilePayload
        {
            Ts = f.Ts,
            Path = f.Path,
            Action = f.Action,
            App = f.App,
            Source = f.Source,
        }).ToList(),
        Web = web.Select(w => new WebPayload
        {
            Ts = w.Ts,
            Url = w.Url,
            Title = w.Title,
            Browser = w.Browser,
            Profile = w.Profile,
        }).ToList(),
        Apps = apps.Select(a => new AppPayload
        {
            Ts = a.Ts,
            Process = a.Process,
            Title = a.Title,
            ActiveSeconds = a.ActiveSeconds,
        }).ToList(),
    };

    private static TimeSpan ComputeNextDelay(AgentOptions opts)
    {
        var now = DateTimeOffset.Now;
        var interval = TimeSpan.FromMinutes(Math.Max(1, opts.ReportIntervalMinutes));
        DateTimeOffset? nextFixed = null;

        foreach (var raw in opts.ReportTimes ?? Array.Empty<string>())
        {
            if (!TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var t) ||
                t < TimeSpan.Zero || t >= TimeSpan.FromDays(1))
            {
                continue;
            }

            var candidate = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset) + t;
            if (candidate <= now.AddSeconds(1))
            {
                candidate = candidate.AddDays(1);
            }

            if (nextFixed is null || candidate < nextFixed.Value)
            {
                nextFixed = candidate;
            }
        }

        if (nextFixed is null)
        {
            return interval;
        }

        var toFixed = nextFixed.Value - now;
        if (toFixed < TimeSpan.FromSeconds(1))
        {
            toFixed = TimeSpan.FromSeconds(1);
        }

        return toFixed < interval ? toFixed : interval;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
