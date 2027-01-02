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
[JsonSerializable(typeof(MediaCapabilitiesDto))]
[JsonSerializable(typeof(MediaDeviceCapabilityDto))]
[JsonSerializable(typeof(MediaLoadedEnginesDto))]
[JsonSerializable(typeof(MediaImageGenRequestDto))]
[JsonSerializable(typeof(MediaImageGenResponseDto))]
[JsonSerializable(typeof(MediaImageDataDto))]
[JsonSerializable(typeof(List<MediaImageDataDto>))]
[JsonSerializable(typeof(MediaVideoGenRequestDto))]
[JsonSerializable(typeof(MediaVideoGenResponseDto))]
[JsonSerializable(typeof(MediaSpeechRequestDto))]
[JsonSerializable(typeof(MediaTranscriptionResponseDto))]
[JsonSerializable(typeof(MediaVerboseTranscriptionResponseDto))]
[JsonSerializable(typeof(MediaTranscriptionSegmentDto))]
[JsonSerializable(typeof(List<MediaTranscriptionSegmentDto>))]
[JsonSerializable(typeof(VisionChatRequestDto))]
[JsonSerializable(typeof(VisionChatMessageDto))]
[JsonSerializable(typeof(List<VisionChatMessageDto>))]
[JsonSerializable(typeof(VisionContentPartDto))]
[JsonSerializable(typeof(List<VisionContentPartDto>))]
[JsonSerializable(typeof(VisionImageUrlDto))]
[JsonSerializable(typeof(VisionChatResponseDto))]
[JsonSerializable(typeof(VisionChatChoiceDto))]
[JsonSerializable(typeof(List<VisionChatChoiceDto>))]
[JsonSerializable(typeof(VisionChatAssistantMsgDto))]
[JsonSerializable(typeof(MediaApiErrorEnvelopeDto))]
[JsonSerializable(typeof(MediaApiErrorDetailDto))]
[JsonSerializable(typeof(GenUiSpecDto))]
[JsonSerializable(typeof(GenUiKpiItemDto))]
[JsonSerializable(typeof(List<GenUiKpiItemDto>))]
[JsonSerializable(typeof(GenUiBarItemDto))]
[JsonSerializable(typeof(List<GenUiBarItemDto>))]
[JsonSerializable(typeof(GenUiMediaDto))]
[JsonSerializable(typeof(GenUiControlDto))]
[JsonSerializable(typeof(List<GenUiControlDto>))]
[JsonSerializable(typeof(GenUiActionDto))]
[JsonSerializable(typeof(GenUiActionPayloadDto))]
[JsonSerializable(typeof(Dictionary<string, string?>))]
[JsonSerializable(typeof(List<List<string>>))]
[JsonSerializable(typeof(SessionStreamCheckpointDto))]
[JsonSerializable(typeof(OpenAiModelsListResponseDto))]
[JsonSerializable(typeof(OpenAiModelItemDto))]
[JsonSerializable(typeof(List<OpenAiModelItemDto>))]
[JsonSerializable(typeof(GlacierVideoEpisodeDto))]
[JsonSerializable(typeof(GlacierVideoUnitDto))]
[JsonSerializable(typeof(List<GlacierVideoUnitDto>))]
[JsonSerializable(typeof(GlacierVideoThumbnailDto))]
[JsonSerializable(typeof(GlacierVideoMediaSlotDto))]
[JsonSerializable(typeof(List<GlacierVideoMediaSlotDto>))]
[JsonSerializable(typeof(GlacierVideoSceneDto))]
[JsonSerializable(typeof(List<GlacierVideoSceneDto>))]
[JsonSerializable(typeof(MemExSyncSnapshotDto))]
[JsonSerializable(typeof(MemExSyncTraceDto))]
[JsonSerializable(typeof(List<MemExSyncTraceDto>))]
[JsonSerializable(typeof(MemExSyncResponseDto))]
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

// =========================================================================
// Multimodal Media API DTOs (Glacier.Serve OpenAI-Compatible Endpoints)
// =========================================================================

public sealed class MediaApiErrorEnvelopeDto
{
    [JsonPropertyName("error")]
    public MediaApiErrorDetailDto? Error { get; set; }
}

public sealed class MediaApiErrorDetailDto
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }
}

public sealed class MediaCapabilitiesDto
{
    [JsonPropertyName("topology")] public string Topology { get; set; } = "";
    [JsonPropertyName("dit_device")] public string DitDevice { get; set; } = "";
    [JsonPropertyName("vae_device")] public string VaeDevice { get; set; } = "";
    [JsonPropertyName("text_encoder_device")] public string TextEncoderDevice { get; set; } = "";
    [JsonPropertyName("supports_concurrent_stage_overlap")] public bool SupportsConcurrentStageOverlap { get; set; }
    [JsonPropertyName("requires_dit_eviction_before_vae")] public bool RequiresDitEvictionBeforeVae { get; set; }
    [JsonPropertyName("recommend_async_block_streaming")] public bool RecommendAsyncBlockStreaming { get; set; }
    [JsonPropertyName("rationale")] public string Rationale { get; set; } = "";
    [JsonPropertyName("primary_gpu")] public MediaDeviceCapabilityDto? PrimaryGpu { get; set; }
    [JsonPropertyName("secondary_gpu")] public MediaDeviceCapabilityDto? SecondaryGpu { get; set; }
    [JsonPropertyName("engines")] public MediaLoadedEnginesDto Engines { get; set; } = new();
}

public sealed class MediaDeviceCapabilityDto
{
    [JsonPropertyName("backend")] public string Backend { get; set; } = "";
    [JsonPropertyName("device_name")] public string DeviceName { get; set; } = "";
    [JsonPropertyName("arch")] public string Arch { get; set; } = "";
    [JsonPropertyName("total_vram_bytes")] public ulong TotalVramBytes { get; set; }
    [JsonPropertyName("safe_available_bytes")] public ulong SafeAvailableBytes { get; set; }
    [JsonPropertyName("is_integrated_apu")] public bool IsIntegratedApu { get; set; }
    [JsonPropertyName("wmma_available")] public bool WmmaAvailable { get; set; }
    [JsonPropertyName("mma_q8_available")] public bool MmaQ8Available { get; set; }
    [JsonPropertyName("warp_size")] public int WarpSize { get; set; }
}

public sealed class MediaLoadedEnginesDto
{
    [JsonPropertyName("tts_loaded")] public bool TtsLoaded { get; set; }
    [JsonPropertyName("tts_model")] public string? TtsModel { get; set; }
    [JsonPropertyName("tts_backend")] public string? TtsBackend { get; set; }
    [JsonPropertyName("tts_neural")] public bool TtsNeural { get; set; }
    [JsonPropertyName("tts_sample_rate")] public int? TtsSampleRate { get; set; }
    [JsonPropertyName("tts_voices")] public List<string>? TtsVoices { get; set; }

    [JsonPropertyName("stt_loaded")] public bool SttLoaded { get; set; }
    [JsonPropertyName("stt_model")] public string? SttModel { get; set; }
    [JsonPropertyName("stt_backend")] public string? SttBackend { get; set; }
    [JsonPropertyName("stt_local")] public bool SttLocal { get; set; }

    [JsonPropertyName("image_loaded")] public bool ImageLoaded { get; set; }
    [JsonPropertyName("image_model")] public string? ImageModel { get; set; }
    [JsonPropertyName("image_backend")] public string? ImageBackend { get; set; }

    [JsonPropertyName("video_loaded")] public bool VideoLoaded { get; set; }
    [JsonPropertyName("video_model")] public string? VideoModel { get; set; }
    [JsonPropertyName("video_backend")] public string? VideoBackend { get; set; }
    [JsonPropertyName("video_has_audio")] public bool? VideoHasAudio { get; set; }

    [JsonPropertyName("embeddings_loaded")] public bool EmbeddingsLoaded { get; set; }
    [JsonPropertyName("embeddings_model")] public string? EmbeddingsModel { get; set; }
    [JsonPropertyName("embeddings_backend")] public string? EmbeddingsBackend { get; set; }
    [JsonPropertyName("embeddings_dimensions")] public int? EmbeddingsDimensions { get; set; }
    [JsonPropertyName("embeddings_supports_images")] public bool EmbeddingsSupportsImages { get; set; }
    [JsonPropertyName("embeddings_supports_audio")] public bool EmbeddingsSupportsAudio { get; set; }
}

public sealed class MediaImageGenRequestDto
{
    [JsonPropertyName("model")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Model { get; set; }
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = "";
    [JsonPropertyName("negative_prompt")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NegativePrompt { get; set; }
    [JsonPropertyName("size")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Size { get; set; }
    [JsonPropertyName("n")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? N { get; set; }
    [JsonPropertyName("steps")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Steps { get; set; }
    [JsonPropertyName("cfg_scale")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? CfgScale { get; set; }
    [JsonPropertyName("seed")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Seed { get; set; }
    [JsonPropertyName("solver")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Solver { get; set; }
    [JsonPropertyName("response_format")] public string ResponseFormat { get; set; } = "b64_json";
}

public sealed class MediaImageGenResponseDto
{
    [JsonPropertyName("created")] public long Created { get; set; }
    [JsonPropertyName("data")] public List<MediaImageDataDto> Data { get; set; } = new();
}

public sealed class MediaImageDataDto
{
    [JsonPropertyName("b64_json")] public string? B64Json { get; set; }
    [JsonPropertyName("format")] public string? Format { get; set; }
    [JsonPropertyName("width")] public int? Width { get; set; }
    [JsonPropertyName("height")] public int? Height { get; set; }
    [JsonPropertyName("revised_prompt")] public string? RevisedPrompt { get; set; }
}

public sealed class MediaVideoGenRequestDto
{
    [JsonPropertyName("model")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Model { get; set; }
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = "";
    [JsonPropertyName("negative_prompt")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NegativePrompt { get; set; }
    [JsonPropertyName("width")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Width { get; set; }
    [JsonPropertyName("height")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Height { get; set; }
    [JsonPropertyName("num_frames")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? NumFrames { get; set; }
    [JsonPropertyName("duration_sec")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? DurationSec { get; set; }
    [JsonPropertyName("fps")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Fps { get; set; }
    [JsonPropertyName("steps")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Steps { get; set; }
    [JsonPropertyName("cfg_scale")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? CfgScale { get; set; }
    [JsonPropertyName("seed")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Seed { get; set; }
    [JsonPropertyName("format")] public string Format { get; set; } = "mp4";
    [JsonPropertyName("first_frame_b64")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FirstFrameB64 { get; set; }
    [JsonPropertyName("last_frame_b64")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastFrameB64 { get; set; }
    [JsonPropertyName("strength")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? Strength { get; set; }
    [JsonPropertyName("upscale")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Upscale { get; set; }
    [JsonPropertyName("preset")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Preset { get; set; }
    [JsonPropertyName("shift")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? Shift { get; set; }
    [JsonPropertyName("motion_frames")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MotionFrames { get; set; }
    [JsonPropertyName("light_vae_path")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LightVaePath { get; set; }
    [JsonPropertyName("response_format")] public string ResponseFormat { get; set; } = "b64_json";
}

public sealed class MediaVideoGenResponseDto
{
    [JsonPropertyName("created")] public long Created { get; set; }
    [JsonPropertyName("format")] public string Format { get; set; } = "mp4";
    [JsonPropertyName("mime_type")] public string MimeType { get; set; } = "video/mp4";
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("num_frames")] public int NumFrames { get; set; }
    [JsonPropertyName("fps")] public int Fps { get; set; }
    [JsonPropertyName("elapsed_ms")] public long ElapsedMs { get; set; }
    [JsonPropertyName("b64_json")] public string B64Json { get; set; } = "";
    [JsonPropertyName("has_audio")] public bool? HasAudio { get; set; }
    [JsonPropertyName("audio_b64")] public string? AudioB64 { get; set; }
    [JsonPropertyName("audio_sample_rate")] public int? AudioSampleRate { get; set; }
    [JsonPropertyName("audio_channels")] public int? AudioChannels { get; set; }
}

public sealed class MediaSpeechRequestDto
{
    [JsonPropertyName("model")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Model { get; set; }
    [JsonPropertyName("input")] public string Input { get; set; } = "";
    [JsonPropertyName("voice")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Voice { get; set; }
    [JsonPropertyName("speed")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? Speed { get; set; }
    [JsonPropertyName("response_format")] public string ResponseFormat { get; set; } = "wav";
    [JsonPropertyName("instructions")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Instructions { get; set; }
    [JsonPropertyName("reference_audio_b64")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ReferenceAudioB64 { get; set; }
    [JsonPropertyName("reference_text")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ReferenceText { get; set; }
}

public sealed class MediaTranscriptionResponseDto
{
    [JsonPropertyName("text")] public string Text { get; set; } = "";
}

public sealed class MediaVerboseTranscriptionResponseDto
{
    [JsonPropertyName("task")] public string Task { get; set; } = "transcribe";
    [JsonPropertyName("language")] public string? Language { get; set; }
    [JsonPropertyName("duration")] public double? Duration { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("segments")] public List<MediaTranscriptionSegmentDto>? Segments { get; set; }
}

public sealed class MediaTranscriptionSegmentDto
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("start")] public double Start { get; set; }
    [JsonPropertyName("end")] public double End { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("confidence")] public float Confidence { get; set; } = 1.0f;
}

public sealed class VisionChatRequestDto
{
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("messages")] public List<VisionChatMessageDto> Messages { get; set; } = new();
    [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; } = 512;
    [JsonPropertyName("temperature")] public float Temperature { get; set; } = 0.2f;
    [JsonPropertyName("stream")] public bool Stream { get; set; }
}

public sealed class VisionChatMessageDto
{
    [JsonPropertyName("role")] public string Role { get; set; } = "user";
    [JsonPropertyName("content")] public List<VisionContentPartDto> Content { get; set; } = new();
}

public sealed class VisionContentPartDto
{
    [JsonPropertyName("type")] public string Type { get; set; } = "text";
    [JsonPropertyName("text")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Text { get; set; }
    [JsonPropertyName("image_url")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public VisionImageUrlDto? ImageUrl { get; set; }
}

public sealed class VisionImageUrlDto
{
    [JsonPropertyName("url")] public string Url { get; set; } = "";
}

public sealed class VisionChatResponseDto
{
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("choices")] public List<VisionChatChoiceDto> Choices { get; set; } = new();
}

public sealed class VisionChatChoiceDto
{
    [JsonPropertyName("message")] public VisionChatAssistantMsgDto? Message { get; set; }
}

public sealed class VisionChatAssistantMsgDto
{
    [JsonPropertyName("content")] public string? Content { get; set; }
}

// =========================================================================
// Safe Declarative Generative UI (GenUI) DTOs
// =========================================================================

public sealed class GenUiSpecDto
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("subtitle")] public string? Subtitle { get; set; }
    [JsonPropertyName("unit")] public string? Unit { get; set; }
    [JsonPropertyName("orientation")] public string? Orientation { get; set; }
    [JsonPropertyName("items")] public List<GenUiKpiItemDto>? Items { get; set; }
    [JsonPropertyName("columns")] public List<string>? Columns { get; set; }
    [JsonPropertyName("rows")] public List<List<string>>? Rows { get; set; }
    [JsonPropertyName("bars")] public List<GenUiBarItemDto>? Bars { get; set; }
    [JsonPropertyName("media")] public GenUiMediaDto? Media { get; set; }
    [JsonPropertyName("controls")] public List<GenUiControlDto>? Controls { get; set; }
    [JsonPropertyName("action")] public GenUiActionDto? Action { get; set; }
}

public sealed class GenUiKpiItemDto
{
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("value")] public string Value { get; set; } = "";
    [JsonPropertyName("delta")] public string? Delta { get; set; }
    [JsonPropertyName("accent")] public string? Accent { get; set; }
}

public sealed class GenUiBarItemDto
{
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("value")] public double Value { get; set; }
    [JsonPropertyName("accent")] public string? Accent { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }
}

public sealed class GenUiMediaDto
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "image";
    [JsonPropertyName("mime_type")] public string? MimeType { get; set; }
    [JsonPropertyName("data_b64")] public string? DataB64 { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("caption")] public string? Caption { get; set; }
    [JsonPropertyName("prompt")] public string? Prompt { get; set; }
    [JsonPropertyName("width")] public int? Width { get; set; }
    [JsonPropertyName("height")] public int? Height { get; set; }
    [JsonPropertyName("duration_sec")] public double? DurationSec { get; set; }
    [JsonPropertyName("latency_ms")] public long? LatencyMs { get; set; }
}

public sealed class GenUiControlDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "slider";
    [JsonPropertyName("min")] public double? Min { get; set; }
    [JsonPropertyName("max")] public double? Max { get; set; }
    [JsonPropertyName("step")] public double? Step { get; set; }
    [JsonPropertyName("default_value")] public string? DefaultValue { get; set; }
    [JsonPropertyName("options")] public List<string>? Options { get; set; }
    [JsonPropertyName("unit")] public string? Unit { get; set; }
}

public sealed class GenUiActionDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "apply";
    [JsonPropertyName("label")] public string Label { get; set; } = "Apply";
    [JsonPropertyName("target")] public string Target { get; set; } = "chat";
    [JsonPropertyName("studio_mode")] public string? StudioMode { get; set; }
    [JsonPropertyName("prompt_template")] public string? PromptTemplate { get; set; }
}

public sealed class GenUiActionPayloadDto
{
    [JsonPropertyName("action_id")] public string ActionId { get; set; } = "";
    [JsonPropertyName("target")] public string Target { get; set; } = "chat";
    [JsonPropertyName("studio_mode")] public string? StudioMode { get; set; }
    [JsonPropertyName("values")] public Dictionary<string, string?> Values { get; set; } = new();
}

// =========================================================================
// Session Recovery, Models List, Storyboard Export & MemEx Sync DTOs
// =========================================================================

public sealed class SessionStreamCheckpointDto
{
    [JsonPropertyName("session_id")] public string SessionId { get; set; } = "";
    [JsonPropertyName("user_prompt")] public string UserPrompt { get; set; } = "";
    [JsonPropertyName("partial_content")] public string PartialContent { get; set; } = "";
    [JsonPropertyName("partial_thinking")] public string PartialThinking { get; set; } = "";
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("endpoint_url")] public string EndpointUrl { get; set; } = "";
    [JsonPropertyName("disconnect_reason")] public string DisconnectReason { get; set; } = "";
    [JsonPropertyName("prompt_tokens")] public int PromptTokens { get; set; }
    [JsonPropertyName("updated_utc")] public string UpdatedUtc { get; set; } = "";
}

public sealed class OpenAiModelsListResponseDto
{
    [JsonPropertyName("data")] public List<OpenAiModelItemDto> Data { get; set; } = new();
}

public sealed class OpenAiModelItemDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("owned_by")] public string? OwnedBy { get; set; }
}

public sealed class GlacierVideoEpisodeDto
{
    [JsonPropertyName("episodeKey")] public string EpisodeKey { get; set; } = "";
    [JsonPropertyName("units")] public List<GlacierVideoUnitDto> Units { get; set; } = new();
}

public sealed class GlacierVideoUnitDto
{
    [JsonPropertyName("mode")] public string Mode { get; set; } = "long";
    [JsonPropertyName("skillId")] public string SkillId { get; set; } = "glacier-storyboard";
    [JsonPropertyName("aspectRatio")] public string AspectRatio { get; set; } = "16:9";
    [JsonPropertyName("episodeId")] public string EpisodeId { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("episodeSlug")] public string EpisodeSlug { get; set; } = "";
    [JsonPropertyName("manifestFile")] public string ManifestFile { get; set; } = "";
    [JsonPropertyName("outFile")] public string OutFile { get; set; } = "";
    [JsonPropertyName("rate")] public string Rate { get; set; } = "+0%";
    [JsonPropertyName("thumbnail")] public GlacierVideoThumbnailDto Thumbnail { get; set; } = new();
    [JsonPropertyName("mediaSlots")] public List<GlacierVideoMediaSlotDto> MediaSlots { get; set; } = new();
    [JsonPropertyName("scenes")] public List<GlacierVideoSceneDto> Scenes { get; set; } = new();
}

public sealed class GlacierVideoThumbnailDto
{
    [JsonPropertyName("episodeBadge")] public string EpisodeBadge { get; set; } = "STUDIO";
    [JsonPropertyName("episodeAccent")] public string EpisodeAccent { get; set; } = "#06B6D4";
    [JsonPropertyName("headlineTop")] public string HeadlineTop { get; set; } = "";
    [JsonPropertyName("headlineAccent")] public string HeadlineAccent { get; set; } = "GLACIER";
    [JsonPropertyName("heroLabel")] public string HeroLabel { get; set; } = "STORYBOARD";
    [JsonPropertyName("heroValue")] public string HeroValue { get; set; } = "6 SHOTS";
    [JsonPropertyName("heroDelta")] public string HeroDelta { get; set; } = "PURE .NET 10";
    [JsonPropertyName("footerPill")] public string FooterPill { get; set; } = "GLACIER STUDIO";
}

public sealed class GlacierVideoMediaSlotDto
{
    [JsonPropertyName("slotId")] public string SlotId { get; set; } = "";
    [JsonPropertyName("sceneId")] public string SceneId { get; set; } = "";
    [JsonPropertyName("backend")] public string Backend { get; set; } = "ltx2_av";
    [JsonPropertyName("width")] public int Width { get; set; } = 1024;
    [JsonPropertyName("height")] public int Height { get; set; } = 640;
    [JsonPropertyName("prompt")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Prompt { get; set; }
    [JsonPropertyName("motion")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Motion { get; set; }
    [JsonPropertyName("durationSec")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? DurationSec { get; set; }
    [JsonPropertyName("caption")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Caption { get; set; }
    [JsonPropertyName("script")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Script { get; set; }
    [JsonPropertyName("view")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? View { get; set; }
}

public sealed class GlacierVideoSceneDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("depthTier")] public string DepthTier { get; set; } = "CORE";
    [JsonPropertyName("chapterTitle")] public string ChapterTitle { get; set; } = "";
    [JsonPropertyName("visualSlotId")] public string VisualSlotId { get; set; } = "";
    [JsonPropertyName("beatLabel")] public string BeatLabel { get; set; } = "";
    [JsonPropertyName("headline")] public string Headline { get; set; } = "";
    [JsonPropertyName("subheadline")] public string Subheadline { get; set; } = "";
    [JsonPropertyName("style")] public string Style { get; set; } = "Clear narrator";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("audioCue")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AudioCue { get; set; }
    [JsonPropertyName("padSec")] public float PadSec { get; set; } = 0.35f;
}

public sealed class MemExSyncSnapshotDto
{
    [JsonPropertyName("agent_id")] public string AgentId { get; set; } = "";
    [JsonPropertyName("workspace_key")] public string WorkspaceKey { get; set; } = "";
    [JsonPropertyName("sent_utc")] public string SentUtc { get; set; } = "";
    [JsonPropertyName("since_utc")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SinceUtc { get; set; }
    [JsonPropertyName("traces")] public List<MemExSyncTraceDto> Traces { get; set; } = new();
}

public sealed class MemExSyncTraceDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "raw";
    [JsonPropertyName("content")] public string Content { get; set; } = "";
    [JsonPropertyName("timestamp_us")] public long TimestampUs { get; set; }
    [JsonPropertyName("origin_agent")] public string OriginAgent { get; set; } = "";
    [JsonPropertyName("entities")] public List<string> Entities { get; set; } = new();
    [JsonPropertyName("base_importance")] public float BaseImportance { get; set; } = 1.5f;
}

public sealed class MemExSyncResponseDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("server_utc")] public string? ServerUtc { get; set; }
    [JsonPropertyName("accepted_count")] public int AcceptedCount { get; set; }
    [JsonPropertyName("traces")] public List<MemExSyncTraceDto> Traces { get; set; } = new();
}
