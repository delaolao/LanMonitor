using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using LanMonitor.Agent.WeChat;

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
        var options = file?.Agent ?? new AgentOptions();
        if (SecretProtector.IsProtected(options.Token))
        {
            options.Token = SecretProtector.UnprotectToken(options.Token);
        }

        if (SecretProtector.IsProtected(options.WeChatMasterKey))
        {
            options.WeChatMasterKey = SecretProtector.UnprotectWeChatKey(options.WeChatMasterKey);
        }

        return options;
    }

    /// <summary>加密配置中的 Token / 微信主密钥，并加密数据目录下的微信主密钥文件。</summary>
    public static void ProtectInPlace(string path)
    {
        var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new InvalidDataException("agent.json is not a JSON object");
        if (root["Agent"] is not JsonObject agent)
        {
            throw new InvalidDataException("agent.json has no Agent object");
        }

        var token = agent["Token"]?.GetValue<string>() ?? "";
        if (token.Length > 0 && !SecretProtector.IsProtected(token))
        {
            agent["Token"] = SecretProtector.ProtectToken(token);
        }

        var wechatKey = agent["WeChatMasterKey"]?.GetValue<string>() ?? "";
        if (wechatKey.Length > 0 && !SecretProtector.IsProtected(wechatKey))
        {
            agent["WeChatMasterKey"] = SecretProtector.ProtectWeChatKey(wechatKey);
        }

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // 文件密钥（wechat-master.key）使用单独的 entropy 保护。
        var options = Load(path);
        WeChatKeyStore.ProtectFileIfNeeded(options);
    }
}
