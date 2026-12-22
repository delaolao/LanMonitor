namespace LanMonitor.Agent;

/// <summary>轻量文件日志（无第三方依赖，Release 版无控制台窗口）。</summary>
public static class AgentLog
{
    private static string _logDir = "";
    private static string[] _redactions = Array.Empty<string>();
    private static readonly object Gate = new();

    public static void Init(string logDir)
    {
        _logDir = logDir;
    }

    /// <summary>配置日志脱敏值（服务端地址、Token、微信主密钥）。</summary>
    public static void ConfigureRedaction(AgentOptions options)
    {
        var values = new List<string>();
        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && value.Trim().Length >= 4)
            {
                values.Add(value.Trim());
            }
        }

        Add(options.ServerUrl);
        Add(options.Token);
        Add(options.WeChatMasterKey);
        if (Uri.TryCreate(options.ServerUrl, UriKind.Absolute, out var uri))
        {
            Add(uri.Authority);
            Add(uri.Host);
        }

        _redactions = values
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(v => v.Length)
            .ToArray();
    }

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message, Exception? ex = null) =>
        Write("WARN", ex is null ? message : message + " :: " + ex.Message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : message + " :: " + ex);

    private static void Write(string level, string message)
    {
        message = Redact(message);
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        try
        {
            Console.WriteLine(line);
        }
        catch
        {
            // 无控制台时忽略
        }

        try
        {
            lock (Gate)
            {
                if (_logDir.Length == 0)
                {
                    return;
                }

                Directory.CreateDirectory(_logDir);
                var file = Path.Combine(_logDir, $"agent-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(file, line + Environment.NewLine);
            }
        }
        catch
        {
            // 写日志失败不影响业务流程
        }
    }

    private static string Redact(string message)
    {
        var values = _redactions;
        if (values.Length == 0 || message.Length == 0)
        {
            return message;
        }

        foreach (var value in values)
        {
            message = message.Replace(value, "<redacted>", StringComparison.Ordinal);
        }

        return message;
    }
}
