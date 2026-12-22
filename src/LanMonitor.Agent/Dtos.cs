using System.Text.Json.Serialization;

namespace LanMonitor.Agent;

public sealed class ReportPayload
{
    [JsonPropertyName("agent_id")] public string AgentId { get; set; } = "";
    [JsonPropertyName("batch_id")] public string BatchId { get; set; } = "";
    [JsonPropertyName("window_start")] public string WindowStart { get; set; } = "";
    [JsonPropertyName("window_end")] public string WindowEnd { get; set; } = "";
    [JsonPropertyName("files")] public List<FilePayload> Files { get; set; } = new();
    [JsonPropertyName("web")] public List<WebPayload> Web { get; set; } = new();
    [JsonPropertyName("apps")] public List<AppPayload> Apps { get; set; } = new();
}

public sealed class FilePayload
{
    [JsonPropertyName("ts")] public string Ts { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("app")] public string App { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
}

public sealed class WebPayload
{
    [JsonPropertyName("ts")] public string Ts { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("browser")] public string Browser { get; set; } = "";
    [JsonPropertyName("profile")] public string Profile { get; set; } = "";
}

public sealed class AppPayload
{
    [JsonPropertyName("ts")] public string Ts { get; set; } = "";
    [JsonPropertyName("process")] public string Process { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("active_seconds")] public int ActiveSeconds { get; set; }
}

/// <summary>文件请求结果回执（meta/preview/download 共用，空字段不输出）。</summary>
public sealed class RequestResult
{
    [JsonPropertyName("status")] public string Status { get; set; } = "";

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }

    [JsonPropertyName("mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; set; }

    [JsonPropertyName("size")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Size { get; set; }

    [JsonPropertyName("sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sha256 { get; set; }

    [JsonPropertyName("returned_bytes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ReturnedBytes { get; set; }

    [JsonPropertyName("truncated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Truncated { get; set; }

    [JsonPropertyName("last_write_utc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastWriteUtc { get; set; }

    [JsonPropertyName("created_utc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedUtc { get; set; }
}

/// <summary>Agent 当前生效的文件请求相关配置，上报给服务端用于界面显示。</summary>
public sealed class AgentStatePayload
{
    [JsonPropertyName("allowedRoots")] public string[] AllowedRoots { get; set; } = Array.Empty<string>();
    [JsonPropertyName("requirePathInHistory")] public bool RequirePathInHistory { get; set; }
    [JsonPropertyName("historyLookbackDays")] public int HistoryLookbackDays { get; set; }
}

public sealed class WechatUploadPayload
{
    [JsonPropertyName("messages")] public List<WechatMessagePayload> Messages { get; set; } = new();
}

public sealed class WechatMessagePayload
{
    [JsonPropertyName("accountWxid")] public string AccountWxid { get; set; } = "";
    [JsonPropertyName("chatId")] public string ChatId { get; set; } = "";
    [JsonPropertyName("chatName")] public string ChatName { get; set; } = "";
    [JsonPropertyName("senderWxid")] public string SenderWxid { get; set; } = "";
    [JsonPropertyName("senderName")] public string SenderName { get; set; } = "";
    [JsonPropertyName("direction")] public string Direction { get; set; } = "";
    [JsonPropertyName("msgType")] public int MsgType { get; set; } = 1;
    [JsonPropertyName("content")] public string Content { get; set; } = "";
    [JsonPropertyName("sentAt")] public string SentAt { get; set; } = "";
    [JsonPropertyName("msgUid")] public string MsgUid { get; set; } = "";
}
