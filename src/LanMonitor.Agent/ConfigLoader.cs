using System.Text.Json;

namespace LanMonitor.Agent;

public sealed class AgentConfigFile
{
    public AgentOptions Agent { get; set; } = new();
}

public static class ConfigLoader
{
    public static string ResolvePath()
    {
        var env = Environment.GetEnvironmentVariable("LANMONITOR_CONFIG");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env);
        }

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var installed = Path.Combine(programData, "wpscloudkit", "agent.json");
        if (File.Exists(installed))
        {
            return installed;
        }

        return Path.Combine(AppContext.BaseDirectory, "agent.json");
    }

    public static AgentOptions Load(string path)
    {
        var json = File.ReadAllText(path);
        var file = JsonSerializer.Deserialize(json, AgentJsonContext.Default.AgentConfigFile);
        return file?.Agent ?? new AgentOptions();
    }
}
