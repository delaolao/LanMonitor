namespace LanMonitor.Agent;

public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    /// <summary>监控端基础地址，例如 http://192.168.1.10:9527</summary>
    public string ServerUrl { get; set; } = "http://127.0.0.1:9527";

    /// <summary>终端标识，留空时使用计算机名。</summary>
    public string AgentId { get; set; } = "";

    /// <summary>访问监控端的访问令牌。</summary>
    public string Token { get; set; } = "";

    /// <summary>本地数据目录，留空时使用 %ProgramData%\wpscloudkit\data。</summary>
    public string DataDir { get; set; } = "";

    /// <summary>每日固定上报时刻（本地时间，格式 HH:mm），与 ReportIntervalMinutes 周期上报同时生效。</summary>
    public string[] ReportTimes { get; set; } = Array.Empty<string>();

    /// <summary>周期上报间隔（分钟）；与 ReportTimes 取最近的触发时刻。</summary>
    public int ReportIntervalMinutes { get; set; } = 5;

    /// <summary>采集周期（分钟）。</summary>
    public int CollectIntervalMinutes { get; set; } = 15;

    /// <summary>采集窗口与上报窗口（小时），默认最近 24 小时。</summary>
    public int CollectionWindowHours { get; set; } = 24;

    /// <summary>本地缓冲保留时长（小时），超期记录会被清理。</summary>
    public int RetentionHours { get; set; } = 72;

    public bool EnableFileCollector { get; set; } = true;
    public bool EnableWebCollector { get; set; } = true;
    public bool EnableAppCollector { get; set; } = true;

    /// <summary>是否启用微信聊天文本采集（默认关闭）。</summary>
    public bool EnableWeChatCollector { get; set; } = false;

    /// <summary>WeChat 4.x 数据根目录（xwechat_files 的绝对路径）；留空时自动探测常见路径。</summary>
    public string WeChatDataDir { get; set; } = "";

    /// <summary>指定微信账号目录/wxid；留空时从 global_config 或最近活跃账号自动选择。</summary>
    public string WeChatAccountId { get; set; } = "";

    /// <summary>微信 4.x SQLCipher 主密钥（64 个十六进制字符）。</summary>
    public string WeChatMasterKey { get; set; } = "";

    /// <summary>
    /// 未提供主密钥时，是否允许向本机 Weixin.exe 安装登录事件 Hook 以捕获主密钥。
    /// 仅在用户明确授权后开启。
    /// </summary>
    public bool EnableWeChatKeyCapture { get; set; } = false;

    /// <summary>主密钥文件路径；留空时使用数据目录下的 wechat-master.key。</summary>
    public string WeChatKeyFile { get; set; } = "";

    /// <summary>微信采集轮询间隔（秒）。</summary>
    public int WeChatPollSeconds { get; set; } = 60;

    /// <summary>前台窗口标题最大长度。</summary>
    public int WindowTitleMaxLength { get; set; } = 200;

    public FileRequestOptions FileRequests { get; set; } = new();

    public string EffectiveAgentId =>
        string.IsNullOrWhiteSpace(AgentId) ? Environment.MachineName : AgentId.Trim();

    public string EffectiveWeChatKeyFile
    {
        get
        {
            var path = string.IsNullOrWhiteSpace(WeChatKeyFile)
                ? Path.Combine(EffectiveDataDir, "wechat-master.key")
                : WeChatKeyFile;
            return Path.GetFullPath(path);
        }
    }

    public string EffectiveDataDir
    {
        get
        {
            var dir = string.IsNullOrWhiteSpace(DataDir)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "wpscloudkit",
                    "data")
                : DataDir;
            return Path.GetFullPath(dir);
        }
    }

    public TimeSpan CollectionWindow => TimeSpan.FromHours(Math.Max(1, CollectionWindowHours));
}

public sealed class FileRequestOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>拉取待处理文件请求的间隔（秒）。</summary>
    public int PollIntervalSeconds { get; set; } = 10;

    /// <summary>是否要求被请求的路径出现在近期 file_events 记录中。</summary>
    public bool RequirePathInHistory { get; set; } = true;

    public int HistoryLookbackDays { get; set; } = 7;

    public long MaxFileSizeBytes { get; set; } = 50L * 1024 * 1024;

    public int MaxPreviewBytes { get; set; } = 64 * 1024;

    public int ChunkSizeBytes { get; set; } = 1024 * 1024;

    /// <summary>允许读取的根目录白名单；为空时所有请求都会被拒绝。</summary>
    public string[] AllowedRoots { get; set; } = Array.Empty<string>();

    /// <summary>额外的敏感文件拦截通配符（内置基线拦截表始终生效）。</summary>
    public string[] BlockedPatterns { get; set; } = Array.Empty<string>();
}
