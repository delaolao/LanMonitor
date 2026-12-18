using LanMonitor.Agent.Storage;

namespace LanMonitor.Agent.Collectors;

/// <summary>
/// 每 5 秒采样一次前台窗口，按“分钟桶 + 进程 + 窗口标题”累计活跃秒数并写入本地缓冲。
/// </summary>
public sealed class AppUsageService
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(5);

    private readonly EventStore _store;
    private readonly AgentOptions _options;
    private readonly Dictionary<(DateTime Bucket, string Process, string Title), double> _pending = new();

    public AppUsageService(EventStore store, AgentOptions options)
    {
        _store = store;
        _options = options;
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        if (!_options.EnableAppCollector)
        {
            return;
        }

        var lastTick = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(SampleInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var now = DateTime.UtcNow;
            try
            {
                Accumulate(lastTick, now);
                lastTick = now;
                await FlushCompletedAsync(now).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AgentLog.Warn("app usage sampling failed: " + ex.Message);
            }
        }

        try
        {
            await FlushAllAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AgentLog.Warn("app usage flush on shutdown failed: " + ex.Message);
        }
    }

    private void Accumulate(DateTime lastTick, DateTime now)
    {
        var sample = SampleForeground();
        if (sample is null)
        {
            return;
        }

        var elapsed = (now - lastTick).TotalSeconds;
        if (elapsed <= 0)
        {
            return;
        }

        var bucketStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        var key = (bucketStart, sample.Value.Process, sample.Value.Title);
        _pending.TryGetValue(key, out var seconds);
        _pending[key] = seconds + elapsed;
    }

    private async Task FlushCompletedAsync(DateTime now)
    {
        var currentBucket = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        var completed = _pending.Keys.Where(k => k.Bucket < currentBucket).ToList();
        foreach (var key in completed)
        {
            var seconds = _pending[key];
            _pending.Remove(key);
            var rounded = (int)Math.Round(seconds);
            if (rounded <= 0)
            {
                continue;
            }

            await _store.UpsertAppUsageAsync(key.Bucket.ToString("O"), key.Process, key.Title, rounded)
                .ConfigureAwait(false);
        }
    }

    private async Task FlushAllAsync()
    {
        foreach (var key in _pending.Keys.ToList())
        {
            var seconds = _pending[key];
            _pending.Remove(key);
            var rounded = (int)Math.Round(seconds);
            if (rounded <= 0)
            {
                continue;
            }

            await _store.UpsertAppUsageAsync(key.Bucket.ToString("O"), key.Process, key.Title, rounded)
                .ConfigureAwait(false);
        }
    }

    private (string Process, string Title)? SampleForeground() =>
        ForegroundWindow.Sample(_options.WindowTitleMaxLength);
}
