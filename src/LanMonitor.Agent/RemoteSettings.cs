using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanMonitor.Agent;

/// <summary>服务端下发的终端设置（经文件请求轮询通道携带），持久化到数据目录，覆盖本地配置对应项。</summary>
public sealed class RemoteSettings
{
    [JsonPropertyName("version")] public int Version { get; set; }

    [JsonPropertyName("allowedRoots")]
    public string[]? AllowedRoots { get; set; }

    [JsonPropertyName("requirePathInHistory")]
    public bool? RequirePathInHistory { get; set; }

    [JsonPropertyName("historyLookbackDays")]
    public int? HistoryLookbackDays { get; set; }
}

public static class RemoteSettingsStore
{
    public static string FilePath(string dataDir) => Path.Combine(dataDir, "remote-settings.json");

    public static RemoteSettings? Load(string dataDir)
    {
        try
        {
            var path = FilePath(dataDir);
            if (!File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize(
                File.ReadAllText(path),
                AgentJsonContext.Default.RemoteSettings);
        }
        catch (Exception ex)
        {
            AgentLog.Warn("load remote settings failed: " + ex.Message);
            return null;
        }
    }

    public static void Apply(RemoteSettings settings, AgentOptions options)
    {
        var fr = options.FileRequests;
        if (settings.AllowedRoots is not null)
        {
            fr.AllowedRoots = settings.AllowedRoots
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r.Trim())
                .ToArray();
        }

        if (settings.RequirePathInHistory.HasValue)
        {
            fr.RequirePathInHistory = settings.RequirePathInHistory.Value;
        }

        if (settings.HistoryLookbackDays.HasValue)
        {
            fr.HistoryLookbackDays = Math.Max(1, settings.HistoryLookbackDays.Value);
        }
    }

    public static void Save(string dataDir, RemoteSettings settings)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(
                FilePath(dataDir),
                JsonSerializer.Serialize(settings, AgentJsonContext.Default.RemoteSettings));
        }
        catch (Exception ex)
        {
            AgentLog.Warn("save remote settings failed: " + ex.Message);
        }
    }
}
