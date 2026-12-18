using LanMonitor.Agent.Collectors;
using LanMonitor.Agent.Services;
using LanMonitor.Agent.Storage;

namespace LanMonitor.Agent;

public sealed class AgentRunner
{
    private readonly AppUsageService _appUsage;
    private readonly SessionAppBridge _sessionAppBridge;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    public AgentRunner(AgentOptions options, EventStore store)
    {
        Options = options;
        Store = store;
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        Collection = new CollectionService(store, options);
        Reporter = new ReporterService(store, http, options);
        FileRequests = new FileRequestWorker(store, http, options, TriggerSyncAsync);
        _appUsage = new AppUsageService(store, options);
        _sessionAppBridge = new SessionAppBridge(options, store);
    }

    public AgentOptions Options { get; }

    public EventStore Store { get; }

    public CollectionService Collection { get; }

    public ReporterService Reporter { get; }

    public FileRequestWorker FileRequests { get; }

    /// <summary>立即执行一次采集并上报（服务端“立即采集上报”指令触发）。</summary>
    public async Task TriggerSyncAsync(CancellationToken ct)
    {
        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            AgentLog.Info("manual sync triggered");
            await Collection.RunCycleAsync(ct).ConfigureAwait(false);
            await Reporter.ReportOnceAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var tasks = new List<Task>
        {
            Collection.RunAsync(ct),
            Reporter.RunAsync(ct),
            FileRequests.RunAsync(ct),
            _appUsage.RunAsync(ct),
            _sessionAppBridge.RunAsync(ct),
            StartupSyncAsync(ct),
        };
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task StartupSyncAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await TriggerSyncAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            AgentLog.Warn("startup sync failed: " + ex.Message);
        }
    }
}
