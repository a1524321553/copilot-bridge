using System.Text.Json;
using System.Text.Json.Serialization;

namespace CopilotBridge.Cli.Models.Gemini;

/// <summary>
/// The Gemini Developer API subset emitted by Gemini CLI through
/// <c>@google/genai</c> 1.30.0. Every property pins its Google wire name because
/// the bridge's single source-generated JSON context otherwise uses snake_case.
/// </summary>
internal sealed record GeminiGenerateContentRequest
{
    [JsonPropertyName("contents")]
    public required IReadOnlyList<GeminiContent> Contents { get; init; }

    [JsonPropertyName("systemInstruction")]
    public GeminiContent? SystemInstruction { get; init; }

    [JsonPropertyName("tools")]
    public IReadOnlyList<GeminiTool>? Tools { get; init; }

    [JsonPropertyName("toolConfig")]
    public GeminiToolConfig? ToolConfig { get; init; }

    [JsonPropertyName("generationConfig")]
    public GeminiGenerationConfig? GenerationConfig { get; init; }

    [JsonPropertyName("safetySettings")]
    public JsonElement? SafetySettings { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }

    /// <summary>The route model; it does not appear in the Google request body.</summary>
    [JsonIgnore]
    public string Model { get; init; } = "";

    /// <summary>Whether the path used <c>streamGenerateContent</c>.</summary>
    [JsonIgnore]
    public bool Stream { get; init; }
}

internal sealed record GeminiCountTokensRequest
{
    [JsonPropertyName("contents")]
    public required IReadOnlyList<GeminiContent> Contents { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

internal sealed record GeminiContent
{
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    [JsonPropertyName("parts")]
    public required IReadOnlyList<GeminiPart> Parts { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

/// <summary>
/// Google models a content part as a one-of object rather than a discriminated
/// union. The bridge keeps the CLI-used members typed and captures the remaining
/// members so the inbound adapter can reject semantic payloads it cannot carry.
/// </summary>
internal sealed record GeminiPart
{
    [JsonPropertyName("text")]
    public string? Text { get; init; }

    [JsonPropertyName("thought")]
    public bool? Thought { get; init; }

    [JsonPropertyName("thoughtSignature")]
    public string? ThoughtSignature { get; init; }

    [JsonPropertyName("inlineData")]
    public GeminiBlob? InlineData { get; init; }

    [JsonPropertyName("fileData")]
    public GeminiFileData? FileData { get; init; }

    [JsonPropertyName("functionCall")]
    public GeminiFunctionCall? FunctionCall { get; init; }

    [JsonPropertyName("functionResponse")]
    public GeminiFunctionResponse? FunctionResponse { get; init; }

    [JsonPropertyName("executableCode")]
    public JsonElement? ExecutableCode { get; init; }

    [JsonPropertyName("codeExecutionResult")]
    public JsonElement? CodeExecutionResult { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

internal sealed record GeminiBlob
{
    [JsonPropertyName("mimeType")]
    public required string MimeType { get; init; }

    [JsonPropertyName("data")]
    public required string Data { get; init; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }
}

internal sealed record GeminiFileData
{
    [JsonPropertyName("fileUri")]
    public string? FileUri { get; init; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; init; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }
}

internal sealed record GeminiFunctionCall
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("args")]
    public JsonElement? Args { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

internal sealed record GeminiFunctionResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("response")]
    public JsonElement? Response { get; init; }

    [JsonPropertyName("parts")]
    public JsonElement? Parts { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

internal sealed record GeminiTool
{
    [JsonPropertyName("functionDeclarations")]
    public IReadOnlyList<GeminiFunctionDeclaration>? FunctionDeclarations { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

internal sealed record GeminiFunctionDeclaration
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("parameters")]
    public JsonElement? Parameters { get; init; }

    [JsonPropertyName("parametersJsonSchema")]
    public JsonElement? ParametersJsonSchema { get; init; }

    [JsonPropertyName("response")]
    public JsonElement? Response { get; init; }

    [JsonPropertyName("responseJsonSchema")]
    public JsonElement? ResponseJsonSchema { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

internal sealed record GeminiToolConfig
{
    [JsonPropertyName("functionCallingConfig")]
    public GeminiFunctionCallingConfig? FunctionCallingConfig { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

internal sealed record GeminiFunctionCallingConfig
{
    [JsonPropertyName("mode")]
    public string? Mode { get; init; }

    [JsonPropertyName("allowedFunctionNames")]
    public IReadOnlyList<string>? AllowedFunctionNames { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

internal sealed record GeminiGenerationConfig
{
    [JsonPropertyName("temperature")]
    public double? Temperature { get; init; }

    [JsonPropertyName("topP")]
    public double? TopP { get; init; }

    [JsonPropertyName("topK")]
    public int? TopK { get; init; }

    [JsonPropertyName("candidateCount")]
    public int? CandidateCount { get; init; }

    [JsonPropertyName("maxOutputTokens")]
    public int? MaxOutputTokens { get; init; }

    [JsonPropertyName("stopSequences")]
    public IReadOnlyList<string>? StopSequences { get; init; }

    [JsonPropertyName("responseMimeType")]
    public string? ResponseMimeType { get; init; }

    [JsonPropertyName("responseSchema")]
    public JsonElement? ResponseSchema { get; init; }

    [JsonPropertyName("responseJsonSchema")]
    public JsonElement? ResponseJsonSchema { get; init; }

    [JsonPropertyName("thinkingConfig")]
    public GeminiThinkingConfig? ThinkingConfig { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

internal sealed record GeminiThinkingConfig
{
    [JsonPropertyName("includeThoughts")]
    public bool? IncludeThoughts { get; init; }

    [JsonPropertyName("thinkingBudget")]
    public int? ThinkingBudget { get; init; }

    [JsonPropertyName("thinkingLevel")]
    public string? ThinkingLevel { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

internal sealed record GeminiGenerateContentResponse
{
    [JsonPropertyName("candidates")]
    public IReadOnlyList<GeminiCandidate>? Candidates { get; init; }

    [JsonPropertyName("modelVersion")]
    public string? ModelVersion { get; init; }

    [JsonPropertyName("responseId")]
    public string? ResponseId { get; init; }

    [JsonPropertyName("usageMetadata")]
    public GeminiUsageMetadata? UsageMetadata { get; init; }
}

internal sealed record GeminiCandidate
{
    [JsonPropertyName("content")]
    public GeminiContent? Content { get; init; }

    [JsonPropertyName("finishReason")]
    public string? FinishReason { get; init; }

    [JsonPropertyName("index")]
    public int? Index { get; init; }
}

internal sealed record GeminiUsageMetadata
{
    [JsonPropertyName("promptTokenCount")]
    public int? PromptTokenCount { get; init; }

    [JsonPropertyName("candidatesTokenCount")]
    public int? CandidatesTokenCount { get; init; }

    [JsonPropertyName("cachedContentTokenCount")]
    public int? CachedContentTokenCount { get; init; }

    [JsonPropertyName("thoughtsTokenCount")]
    public int? ThoughtsTokenCount { get; init; }

    [JsonPropertyName("totalTokenCount")]
    public int? TotalTokenCount { get; init; }
}

internal sealed record GeminiCountTokensResponse
{
    [JsonPropertyName("totalTokens")]
    public int TotalTokens { get; init; }

    [JsonPropertyName("cachedContentTokenCount")]
    public int? CachedContentTokenCount { get; init; }
}

internal sealed record GeminiErrorResponse
{
    [JsonPropertyName("error")]
    public required GeminiError Error { get; init; }
}

internal sealed record GeminiError
{
    [JsonPropertyName("code")]
    public int Code { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }
}
