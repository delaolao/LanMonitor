using LanMonitor.Agent.Collectors;
using LanMonitor.Agent.Storage;

namespace LanMonitor.Agent.Services;

public sealed class CollectionService
{
    private readonly EventStore _store;
    private readonly FileRecentCollector _fileCollector = new();
    private readonly WebHistoryCollector _webCollector = new();
    private readonly AgentOptions _options;

    public CollectionService(EventStore store, AgentOptions options)
    {
        _store = store;
        _options = options;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                RunCycle(ct);
            }
            catch (Exception ex)
            {
                AgentLog.Error("collection cycle failed", ex);
            }

            try
            {
                await Task.Delay(
                        TimeSpan.FromMinutes(Math.Max(1, _options.CollectIntervalMinutes)), ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public Task RunCycleAsync(CancellationToken ct)
    {
        RunCycle(ct);
        return Task.CompletedTask;
    }

    private void RunCycle(CancellationToken ct)
    {
        var opts = _options;
        var now = DateTime.UtcNow;
        var since = now - opts.CollectionWindow;
        var fileCount = 0;
        var webCount = 0;

        if (opts.EnableFileCollector)
        {
            try
            {
                var files = _fileCollector.Collect(since);
                _store.InsertFileEvents(files);
                fileCount = files.Count;
            }
            catch (Exception ex)
            {
                AgentLog.Warn("file collector failed: " + ex.Message);
            }
        }

        if (opts.EnableWebCollector)
        {
            try
            {
                var web = _webCollector.Collect(since);
                _store.InsertWebEvents(web);
                webCount = web.Count;
            }
            catch (Exception ex)
            {
                AgentLog.Warn("web collector failed: " + ex.Message);
            }
        }

        var cutoff = now - TimeSpan.FromHours(Math.Max(1, opts.RetentionHours));
        var removed = _store.CleanupOlderThan(cutoff);
        AgentLog.Info($"collection done: files={fileCount}, web={webCount}, removed={removed}");

        ct.ThrowIfCancellationRequested();
    }
}
