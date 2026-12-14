using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Glacier.Studio.Services;

namespace Glacier.Studio.Serialization;

public sealed class StudioPreferencesPayload
{
    public int UiZoomPercent { get; set; } = 100;
    public string? ActiveWorkspaceRoot { get; set; }
    public List<string>? Projects { get; set; }
    public string Theme { get; set; } = "dark";
    public string AccentPreset { get; set; } = StudioThemeService.DefaultAccentPresetId;
    public bool IsCompactHudMode { get; set; } = false;
    public int FontSizePx { get; set; } = 14;
    public bool ShowThinkingByDefault { get; set; } = false;
    public bool AutoExpandToolCards { get; set; } = false;
    public int MaxAgentTurns { get; set; } = 50;
    public int MaxTokens { get; set; } = 16384;
    public bool RequireDestructiveApproval { get; set; } = true;
    public bool? EnableThinkingMode { get; set; }
    public bool? PreferTeamDispatchMode { get; set; }
    public bool EnableNpuMemoryEmbeddings { get; set; } = false;
    public List<RemoteNodeProfile> RemoteNodes { get; set; } = new();
    public string? ActiveRemoteNodeId { get; set; }
    public StrixTeamConfig? StrixTeam { get; set; }
}

public sealed class StudioEncryptedSecretsPayload
{
    public int Version { get; set; } = 2;
    public Dictionary<string, string> EncryptedProviderKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class McpJsonRpcRequest
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; set; } = "2.0";

    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("method")]
    public string Method { get; set; } = "";

    [JsonPropertyName("params")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Params { get; set; }
}

public sealed class McpJsonRpcNotification
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; set; } = "2.0";

    [JsonPropertyName("method")]
    public string Method { get; set; } = "";

    [JsonPropertyName("params")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Params { get; set; }
}

public sealed class McpInitializeParams
{
    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; set; } = "2024-11-05";

    [JsonPropertyName("capabilities")]
    public McpCapabilities Capabilities { get; set; } = new();

    [JsonPropertyName("clientInfo")]
    public McpClientInfo ClientInfo { get; set; } = new();
}

public sealed class McpCapabilities
{
    [JsonPropertyName("tools")]
    public McpToolsCapability Tools { get; set; } = new();
}

public sealed class McpToolsCapability
{
    [JsonPropertyName("listChanged")]
    public bool ListChanged { get; set; }
}

public sealed class McpClientInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "Glacier.Studio";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.5.0";
}

public sealed class McpEmptyParams
{
}

public sealed class McpCallToolParams
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("arguments")]
    public JsonElement Arguments { get; set; }
}

public sealed class McpToolErrorResponse
{
    [JsonPropertyName("error")]
    public bool Error { get; set; } = true;

    [JsonPropertyName("server")]
    public string Server { get; set; } = "";

    [JsonPropertyName("tool")]
    public string Tool { get; set; } = "";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";
}

public sealed class ChatCompletionRequestDto
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = "";

    [JsonPropertyName("messages")]
    public List<ChatRequestMessageDto> Messages { get; set; } = new();

    [JsonPropertyName("temperature")]
    public float Temperature { get; set; }

    [JsonPropertyName("repetition_penalty")]
    public float RepetitionPenalty { get; set; }

    [JsonPropertyName("max_tokens")]
    public int MaxTokens { get; set; }

    [JsonPropertyName("stream")]
    public bool Stream { get; set; }

    [JsonPropertyName("tools")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<OpenAiToolDefinitionDto>? Tools { get; set; }

    [JsonPropertyName("tool_choice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolChoice { get; set; }
}

public sealed class ChatRequestMessageDto
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "";

    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("tool_call_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolCallId { get; set; }

    [JsonPropertyName("tool_calls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ChatRequestToolCallDto>? ToolCalls { get; set; }
}

public sealed class ChatRequestToolCallDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("type")]
    public string Type { get; set; } = "function";

    [JsonPropertyName("function")]
    public ChatRequestFunctionCallDto Function { get; set; } = new();
}

public sealed class ChatRequestFunctionCallDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("arguments")]
    public string Arguments { get; set; } = "{}";
}

public sealed class OpenAiToolDefinitionDto
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "function";

    [JsonPropertyName("function")]
    public OpenAiFunctionSpecDto Function { get; set; } = new();
}

public sealed class OpenAiFunctionSpecDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    [JsonPropertyName("parameters")]
    public OpenAiToolParametersDto Parameters { get; set; } = new();
}

public sealed class OpenAiToolParametersDto
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "object";

    [JsonPropertyName("properties")]
    public Dictionary<string, OpenAiToolPropertyDto> Properties { get; set; } = new();

    [JsonPropertyName("required")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Required { get; set; }
}

public sealed class OpenAiToolPropertyDto
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "string";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";
}

public sealed class FetchWebUrlArgsDto
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";
}

public sealed class SearchWebArgsDto
{
    [JsonPropertyName("query")]
    public string Query { get; set; } = "";
}

public sealed class RawToolArgsDto
{
    [JsonPropertyName("raw")]
    public string Raw { get; set; } = "";
}

public sealed class FallbackToolArgumentsDto
{
    [JsonPropertyName("raw")]
    public string Raw { get; set; } = "";

    [JsonPropertyName("command")]
    public string Command { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("arguments")]
    public string Arguments { get; set; } = "";
}

[JsonSerializable(typeof(StudioSession))]
[JsonSerializable(typeof(List<StudioSession>))]
[JsonSerializable(typeof(ChatMessage))]
[JsonSerializable(typeof(List<ChatMessage>))]
[JsonSerializable(typeof(AgentToolCallRecord))]
[JsonSerializable(typeof(List<AgentToolCallRecord>))]
[JsonSerializable(typeof(StudioWorkingMemory))]
[JsonSerializable(typeof(StudioPreferencesPayload))]
[JsonSerializable(typeof(StudioEncryptedSecretsPayload))]
[JsonSerializable(typeof(RemoteNodeProfile))]
[JsonSerializable(typeof(List<RemoteNodeProfile>))]
[JsonSerializable(typeof(StrixTeamConfig))]
[JsonSerializable(typeof(StrixTeamTaskInput))]
[JsonSerializable(typeof(PendingToolApproval))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
[JsonSerializable(typeof(McpServerDefinition))]
[JsonSerializable(typeof(McpToolDefinition))]
[JsonSerializable(typeof(ToolParameterSchema))]
[JsonSerializable(typeof(McpJsonRpcRequest))]
[JsonSerializable(typeof(McpJsonRpcNotification))]
[JsonSerializable(typeof(McpInitializeParams))]
[JsonSerializable(typeof(McpCapabilities))]
[JsonSerializable(typeof(McpToolsCapability))]
[JsonSerializable(typeof(McpClientInfo))]
[JsonSerializable(typeof(McpEmptyParams))]
[JsonSerializable(typeof(McpCallToolParams))]
[JsonSerializable(typeof(McpToolErrorResponse))]
[JsonSerializable(typeof(ChatCompletionRequestDto))]
[JsonSerializable(typeof(ChatRequestMessageDto))]
[JsonSerializable(typeof(List<ChatRequestMessageDto>))]
[JsonSerializable(typeof(ChatRequestToolCallDto))]
[JsonSerializable(typeof(ChatRequestFunctionCallDto))]
[JsonSerializable(typeof(OpenAiToolDefinitionDto))]
[JsonSerializable(typeof(List<OpenAiToolDefinitionDto>))]
[JsonSerializable(typeof(OpenAiFunctionSpecDto))]
[JsonSerializable(typeof(OpenAiToolParametersDto))]
[JsonSerializable(typeof(OpenAiToolPropertyDto))]
[JsonSerializable(typeof(FetchWebUrlArgsDto))]
[JsonSerializable(typeof(SearchWebArgsDto))]
[JsonSerializable(typeof(RawToolArgsDto))]
[JsonSerializable(typeof(FallbackToolArgumentsDto))]
[JsonSerializable(typeof(StudioHeadlessEvent))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class StudioJsonContext : JsonSerializerContext
{
    public static StudioJsonContext Indented { get; } = new(new JsonSerializerOptions(Default?.Options ?? new JsonSerializerOptions())
    {
        WriteIndented = true
    });
}

public sealed class StudioHeadlessEvent
{
    [JsonPropertyName("schema_version")]
    public string SchemaVersion { get; set; } = "1.0";

    [JsonPropertyName("event")]
    public string Event { get; set; } = "";

    [JsonPropertyName("timestamp_utc")]
    public string TimestampUtc { get; set; } = "";

    [JsonPropertyName("step")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Step { get; set; }

    [JsonPropertyName("role")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Role { get; set; }

    [JsonPropertyName("tool")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tool { get; set; }

    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; set; }

    [JsonPropertyName("success")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Success { get; set; }

    [JsonPropertyName("exit_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExitCode { get; set; }

    [JsonPropertyName("session_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionId { get; set; }

    [JsonPropertyName("workspace_root")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspaceRoot { get; set; }

    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    [JsonPropertyName("read_only")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReadOnly { get; set; }

    [JsonPropertyName("auto_approve")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutoApprove { get; set; }

    [JsonPropertyName("prompt_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PromptTokens { get; set; }

    [JsonPropertyName("completion_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CompletionTokens { get; set; }

    [JsonPropertyName("total_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TotalTokens { get; set; }

    [JsonPropertyName("cached_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CachedTokens { get; set; }

    [JsonPropertyName("thinking_content")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThinkingContent { get; set; }

    [JsonPropertyName("finish_reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FinishReason { get; set; }

    [JsonPropertyName("truncated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Truncated { get; set; }

    [JsonPropertyName("elapsed_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ElapsedMs { get; set; }

    [JsonPropertyName("tokens_per_second")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TokensPerSecond { get; set; }

    [JsonPropertyName("strix_member")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StrixMember { get; set; }

    [JsonPropertyName("turns_used")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TurnsUsed { get; set; }

    [JsonPropertyName("tool_call_count")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ToolCallCount { get; set; }

    [JsonPropertyName("arguments")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolArguments { get; set; }

    [JsonPropertyName("duration_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DurationMs { get; set; }
}
