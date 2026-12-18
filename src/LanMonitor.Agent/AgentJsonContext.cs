using System.Text.Json.Serialization;

namespace LanMonitor.Agent;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AgentConfigFile))]
[JsonSerializable(typeof(ReportPayload))]
[JsonSerializable(typeof(RequestResult))]
[JsonSerializable(typeof(RemoteSettings))]
[JsonSerializable(typeof(AgentStatePayload))]
internal partial class AgentJsonContext : JsonSerializerContext
{
}
