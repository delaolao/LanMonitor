using LanMonitor.Agent.Collectors;
using LanMonitor.Agent.Storage;

namespace LanMonitor.Agent.Services;

public sealed class CollectionService
{
    private readonly EventStore _store;
    private readonly FileRecentCollector _fileCollector = new();
    private readonly WebHistoryCollector _webCollector = new();
    private readonly AgentOptions _options;
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private DateTime _lastCycleUtc = DateTime.MinValue;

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
                await RunCycleAsync(ct, force: false).ConfigureAwait(false);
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

    public Task RunCycleAsync(CancellationToken ct) => RunCycleAsync(ct, force: true);

    private async Task RunCycleAsync(CancellationToken ct, bool force)
    {
        await _cycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && DateTime.UtcNow - _lastCycleUtc < TimeSpan.FromSeconds(30))
            {
                return;
            }

            RunCycle(ct);
            _lastCycleUtc = DateTime.UtcNow;
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    private void RunCycle(CancellationToken ct)
    {
        var opts = _options;
        var now = DateTime.UtcNow;
        var since = now - opts.CollectionWindow;
        var cycleStart = PhaseMetrics.Take();
        var fileCount = 0;
        var webCount = 0;

        if (opts.EnableFileCollector)
        {
            var phaseStart = PhaseMetrics.Take();
            try
            {
                var files = _fileCollector.Collect(since);
                _store.InsertFileEvents(files);
                fileCount = files.Count;
                AgentLog.Info(PhaseMetrics.Format("collect.files", phaseStart, $"collected={files.Count}"));
            }
            catch (Exception ex)
            {
                AgentLog.Warn("file collector failed: " + ex.Message);
                AgentLog.Info(PhaseMetrics.Format("collect.files_failed", phaseStart));
            }
        }

        if (opts.EnableWebCollector)
        {
            var phaseStart = PhaseMetrics.Take();
            try
            {
                var web = _webCollector.Collect(since);
                _store.InsertWebEvents(web);
                webCount = web.Count;
                AgentLog.Info(PhaseMetrics.Format("collect.web", phaseStart, $"collected={web.Count}"));
            }
            catch (Exception ex)
            {
                AgentLog.Warn("web collector failed: " + ex.Message);
                AgentLog.Info(PhaseMetrics.Format("collect.web_failed", phaseStart));
            }
        }

        var cleanupStart = PhaseMetrics.Take();
        var cutoff = now - TimeSpan.FromHours(Math.Max(1, opts.RetentionHours));
        var removed = _store.CleanupOlderThan(cutoff);
        var removedReportedApps = _store.CleanupReportedAppUsage(now.AddHours(-1));
        var historyHours = Math.Max(
            Math.Max(1, opts.RetentionHours),
            Math.Max(1, opts.FileRequests.HistoryLookbackDays) * 24 + 24);
        var removedHistory = _store.CleanupFileHistory(now.AddHours(-historyHours));
        var seenFileWebCutoff = now - TimeSpan.FromHours(Math.Max(48, opts.CollectionWindowHours * 2));
        var removedSeen = _store.CleanupSeenOlderThan(seenFileWebCutoff, now.AddDays(-180));
        AgentLog.Info(PhaseMetrics.Format(
            "collect.cleanup",
            cleanupStart,
            $"removed={removed}, removedReportedApps={removedReportedApps}, " +
            $"removedHistory={removedHistory}, removedSeen={removedSeen}"));
        AgentLog.Info(
            $"collection done: files={fileCount}, web={webCount}, removed={removed}, " +
            $"removedReportedApps={removedReportedApps}, removedHistory={removedHistory}, removedSeen={removedSeen}");
        AgentLog.Info(PhaseMetrics.Format("collect.cycle", cycleStart));

        ct.ThrowIfCancellationRequested();
    }
}
