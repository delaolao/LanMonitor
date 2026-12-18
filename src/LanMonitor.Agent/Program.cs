using LanMonitor.Agent;
using LanMonitor.Agent.Collectors;
using LanMonitor.Agent.Services;
using LanMonitor.Agent.Storage;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var serviceMode = args.Contains("--service", StringComparer.OrdinalIgnoreCase);
        var collectOnce = args.Contains("--collect-once", StringComparer.OrdinalIgnoreCase);
        var reportOnce = args.Contains("--report-once", StringComparer.OrdinalIgnoreCase);

        var samplerInbox = GetArgValue(args, "--app-sampler");
        if (!string.IsNullOrWhiteSpace(samplerInbox))
        {
            var sessionArg = GetArgValue(args, "--sampler-session");
            var sessionId = int.TryParse(sessionArg, out var parsedSession) ? parsedSession : 0;
            return await AppUsageSamplerHelper.RunAsync(samplerInbox, sessionId);
        }

        var configArg = GetArgValue(args, "--config");
        var configPath = !string.IsNullOrWhiteSpace(configArg)
            ? Path.GetFullPath(configArg)
            : ConfigLoader.ResolvePath();
        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine($"Config file not found: {configPath}. Set LANMONITOR_CONFIG or create agent.json.");
            return 2;
        }

        AgentOptions options;
        try
        {
            options = ConfigLoader.Load(configPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Failed to load config: " + ex.Message);
            return 2;
        }

        var dataDir = options.EffectiveDataDir;
        Directory.CreateDirectory(dataDir);
        AgentLog.Init(Path.Combine(dataDir, "logs"));

        var store = new EventStore(Path.Combine(dataDir, "events.db"));
        var runner = new AgentRunner(options, store);

        if (collectOnce || reportOnce)
        {
            using var cts = new CancellationTokenSource();
            if (collectOnce)
            {
                await runner.Collection.RunCycleAsync(cts.Token);
                Console.WriteLine("stats after collect: " + store.GetStats());
            }

            if (reportOnce)
            {
                var ok = await runner.Reporter.ReportOnceAsync(cts.Token);
                Console.WriteLine("report: " + (ok ? "ok" : "failed"));
                Console.WriteLine("stats after report: " + store.GetStats());
                if (!ok)
                {
                    return 1;
                }
            }

            return 0;
        }

        if (serviceMode)
        {
            var serviceName = GetArgValue(args, "--service-name") ?? "wpscloudkit";
            return WindowsServiceHost.Run(serviceName, ct => runner.RunAsync(ct));
        }

        using var consoleCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            consoleCts.Cancel();
        };
        try
        {
            await runner.RunAsync(consoleCts.Token);
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }

        return 0;
    }

    private static string? GetArgValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
