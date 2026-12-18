namespace LanMonitor.Agent;

/// <summary>轻量文件日志（无第三方依赖，Release 版无控制台窗口）。</summary>
public static class AgentLog
{
    private static string _logDir = "";
    private static readonly object Gate = new();

    public static void Init(string logDir)
    {
        _logDir = logDir;
    }

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message, Exception? ex = null) =>
        Write("WARN", ex is null ? message : message + " :: " + ex.Message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : message + " :: " + ex);

    private static void Write(string level, string message)
    {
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
}
