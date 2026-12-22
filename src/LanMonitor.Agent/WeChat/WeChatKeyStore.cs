using System.Text;

namespace LanMonitor.Agent.WeChat;

/// <summary>主密钥的本地读取/保存。优先级：配置中的有效密钥 > 数据目录下的密钥文件。</summary>
internal static class WeChatKeyStore
{
    public static string? LoadOrAdopt(AgentOptions options)
    {
        var configured = Normalize(options.WeChatMasterKey);
        if (configured is not null)
        {
            if (!string.Equals(options.WeChatMasterKey, configured, StringComparison.Ordinal))
            {
                options.WeChatMasterKey = configured;
            }

            return configured;
        }

        try
        {
            var path = options.EffectiveWeChatKeyFile;
            if (File.Exists(path))
            {
                var raw = File.ReadAllText(path).Trim();
                var plain = SecretProtector.IsProtected(raw)
                    ? SecretProtector.UnprotectWeChatKey(raw)
                    : raw;
                var fromFile = Normalize(plain);
                if (fromFile is not null)
                {
                    options.WeChatMasterKey = fromFile;
                    if (!SecretProtector.IsProtected(raw))
                    {
                        TryProtectExistingFile(options, fromFile);
                    }

                    return fromFile;
                }
            }
        }
        catch
        {
            // 密钥文件不可读时保持未配置状态。
        }

        return null;
    }

    public static void Save(AgentOptions options, string key)
    {
        var normalized = Normalize(key)
            ?? throw new ArgumentException("wechat master key must be 64 hex chars", nameof(key));
        var path = options.EffectiveWeChatKeyFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? options.EffectiveDataDir);
        File.WriteAllText(
            path,
            SecretProtector.ProtectWeChatKey(normalized),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        options.WeChatMasterKey = normalized;
    }

    public static bool ProtectFileIfNeeded(AgentOptions options)
    {
        try
        {
            var path = options.EffectiveWeChatKeyFile;
            if (!File.Exists(path))
            {
                return false;
            }

            var raw = File.ReadAllText(path).Trim();
            if (SecretProtector.IsProtected(raw))
            {
                return false;
            }

            var plain = Normalize(raw);
            if (plain is null)
            {
                return false;
            }

            Save(options, plain);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryProtectExistingFile(AgentOptions options, string plain)
    {
        try
        {
            Save(options, plain);
        }
        catch
        {
            // 保护失败不阻断服务；下次仍可读取明文密钥文件。
        }
    }

    private static string? Normalize(string? key)
    {
        var trimmed = (key ?? "").Trim();
        if (SecretProtector.IsProtected(trimmed))
        {
            try
            {
                trimmed = SecretProtector.UnprotectWeChatKey(trimmed).Trim();
            }
            catch
            {
                return null;
            }
        }

        return WeChatCrypto.IsValidMasterKey(trimmed) ? trimmed : null;
    }
}
