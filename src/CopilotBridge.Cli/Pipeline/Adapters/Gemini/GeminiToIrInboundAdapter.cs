using System.Text.Json;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Models.Gemini;
using CopilotBridge.Cli.Pipeline.Adapters.ClaudeCode;
using CopilotBridge.Cli.Pipeline.Strategies.Codex;
using Microsoft.Extensions.Logging;

namespace CopilotBridge.Cli.Pipeline.Adapters.Gemini;

/// <summary>
/// Gemini client-edge inbound translator: Google GenerateContent request → the
/// bridge's Anthropic-shaped IR. The model and streaming mode are supplied by
/// the route and stored on the parsed request as non-wire properties.
/// </summary>
internal sealed class GeminiToIrInboundAdapter
    : IClientInboundAdapter<GeminiGenerateContentRequest, MessagesRequest>
{
    private readonly ILogger<GeminiToIrInboundAdapter> _log;

    public GeminiToIrInboundAdapter(ILogger<GeminiToIrInboundAdapter> log)
    {
        _log = log;
    }

    public string Name => "GeminiToIrInbound";

    public ValueTask<MessagesRequest> AdaptAsync(
        GeminiGenerateContentRequest clientBody,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(clientBody.Model))
            throw new GeminiRequestException("The Gemini route did not supply a model identifier.");
        if (clientBody.Contents.Count == 0)
            throw new GeminiRequestException("Gemini request contents must not be empty.");
        if (clientBody.Extensions is { Count: > 0 })
            throw new GeminiRequestException(
                $"Unsupported Gemini request field '{clientBody.Extensions.Keys.First()}'.");
        if (clientBody.SafetySettings is not null)
            throw new GeminiRequestException(
                "Gemini safetySettings cannot be represented on the selected Copilot backend.");
        if (clientBody.GenerationConfig?.CandidateCount is > 1)
            throw new GeminiRequestException("candidateCount greater than 1 is not supported by this bridge.");
        if (clientBody.GenerationConfig?.Extensions is { Count: > 0 } generationExtras)
            throw new GeminiRequestException(
                $"Unsupported generationConfig field '{generationExtras.Keys.First()}'.");
        if (clientBody.GenerationConfig?.ThinkingConfig?.Extensions is { Count: > 0 } thinkingExtras)
            throw new GeminiRequestException(
                $"Unsupported thinkingConfig field '{thinkingExtras.Keys.First()}'.");
        if (clientBody.ToolConfig?.Extensions is { Count: > 0 } toolConfigExtras)
            throw new GeminiRequestException(
                $"Unsupported toolConfig field '{toolConfigExtras.Keys.First()}'.");
        if (clientBody.ToolConfig?.FunctionCallingConfig?.Extensions is { Count: > 0 } callingExtras)
            throw new GeminiRequestException(
                $"Unsupported functionCallingConfig field '{callingExtras.Keys.First()}'.");

        var pendingCalls = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
        var messages = new List<MessageParam>(clientBody.Contents.Count);
        for (var messageIndex = 0; messageIndex < clientBody.Contents.Count; messageIndex++)
        {
            var content = clientBody.Contents[messageIndex];
            if (content.Extensions is { Count: > 0 })
                throw new GeminiRequestException(
                    $"Unsupported Gemini content field '{content.Extensions.Keys.First()}' at contents[{messageIndex}].");
            var role = content.Role switch
            {
                null or "user" => Role.User,
                "model" => Role.Assistant,
                _ => throw new GeminiRequestException(
                    $"Unsupported Gemini content role '{content.Role}' at contents[{messageIndex}]."),
            };

            var blocks = new List<ContentBlockParam>(content.Parts.Count);
            for (var partIndex = 0; partIndex < content.Parts.Count; partIndex++)
            {
                var part = content.Parts[partIndex];
                if (part.Thought != true
                    && !string.IsNullOrEmpty(part.ThoughtSignature)
                    && DecodeReasoningCarrier(
                        part.ThoughtSignature, messageIndex, partIndex) is { } carrier)
                    blocks.Add(carrier);
                blocks.Add(ConvertPart(part, messageIndex, partIndex, pendingCalls));
            }

            if (blocks.Count == 0)
                throw new GeminiRequestException($"contents[{messageIndex}].parts must not be empty.");

            messages.Add(new MessageParam { Role = role, Content = blocks });
        }

        var generation = clientBody.GenerationConfig;
        var outputFormat = BuildOutputFormat(generation);
        var effort = MapThinkingLevel(generation?.ThinkingConfig?.ThinkingLevel);

        var result = new MessagesRequest
        {
            Model = clientBody.Model,
            MaxTokens = generation?.MaxOutputTokens ?? 0,
            Messages = messages,
            System = ConvertSystem(clientBody.SystemInstruction),
            Tools = ConvertTools(clientBody.Tools),
            ToolChoice = ConvertToolChoice(clientBody.ToolConfig),
            Thinking = ConvertThinking(generation?.ThinkingConfig),
            OutputConfig = effort is null && outputFormat is null
                ? null
                : new OutputConfig { Effort = effort, Format = outputFormat },
            StopSequences = generation?.StopSequences,
            Stream = clientBody.Stream,
            Temperature = generation?.Temperature,
        };

        _log.LogDebug(
            "adapter {Name}: Gemini→IR model={Model} messages={Messages} tools={Tools} stream={Stream}",
            Name, result.Model, result.Messages.Count, result.Tools?.Count ?? 0, result.Stream == true);
        return ValueTask.FromResult(result);
    }

    internal static GeminiGenerateContentRequest FromCountRequest(
        GeminiCountTokensRequest request,
        string model) => new()
        {
            Model = model,
            Stream = false,
            Contents = request.Contents,
        };

    private static ContentBlockParam ConvertPart(
        GeminiPart part,
        int messageIndex,
        int partIndex,
        Dictionary<string, Queue<string>> pendingCalls)
    {
        if (part.Extensions is { Count: > 0 })
            throw UnsupportedPart(messageIndex, partIndex, part.Extensions.Keys.First());
        if (part.FileData is not null)
            throw UnsupportedPart(messageIndex, partIndex, "fileData");
        if (part.ExecutableCode is not null)
            throw UnsupportedPart(messageIndex, partIndex, "executableCode");
        if (part.CodeExecutionResult is not null)
            throw UnsupportedPart(messageIndex, partIndex, "codeExecutionResult");

        var payloadCount = (part.Text is not null ? 1 : 0)
            + (part.InlineData is not null ? 1 : 0)
            + (part.FunctionCall is not null ? 1 : 0)
            + (part.FunctionResponse is not null ? 1 : 0);
        if (payloadCount != 1)
            throw new GeminiRequestException(
                $"contents[{messageIndex}].parts[{partIndex}] must contain exactly one supported payload.");

        if (part.Text is { } text)
        {
            if (part.Thought == true)
            {
                if (!string.IsNullOrEmpty(part.ThoughtSignature))
                {
                    if (text.Length == 0)
                    {
                        if (DecodeReasoningCarrier(
                                part.ThoughtSignature, messageIndex, partIndex) is { } carrier)
                            return carrier;
                    }
                    return text.Length == 0
                        ? new RedactedThinkingBlockParam { Data = part.ThoughtSignature }
                        : new ThinkingBlockParam
                        {
                            Thinking = text,
                            Signature = part.ThoughtSignature,
                        };
                }

                // A visible thought without an opaque carrier is still meaningful
                // context. Represent it as ordinary text rather than inventing a
                // signature the backend could mistake for replayable state.
                return new TextBlockParam { Text = text };
            }

            return new TextBlockParam { Text = text };
        }

        if (part.InlineData is { } blob)
        {
            if (!blob.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new GeminiRequestException(
                    $"Unsupported inlineData MIME type '{blob.MimeType}' at contents[{messageIndex}].parts[{partIndex}]; only images are supported.");

            return new ImageBlockParam
            {
                Source = new Base64ImageSource
                {
                    MediaType = blob.MimeType,
                    Data = blob.Data,
                },
            };
        }

        if (part.FunctionCall is { } call)
        {
            if (call.Extensions is { Count: > 0 })
                throw UnsupportedPart(messageIndex, partIndex,
                    "functionCall." + call.Extensions.Keys.First());
            if (string.IsNullOrWhiteSpace(call.Name))
                throw new GeminiRequestException(
                    $"functionCall.name is required at contents[{messageIndex}].parts[{partIndex}].");
            var id = string.IsNullOrWhiteSpace(call.Id)
                ? $"gemini_call_{messageIndex}_{partIndex}"
                : call.Id;
            if (!pendingCalls.TryGetValue(call.Name, out var queue))
                pendingCalls[call.Name] = queue = new Queue<string>();
            queue.Enqueue(id);

            var input = call.Args is { } args && args.ValueKind != JsonValueKind.Null
                ? args.Clone()
                : EmptyObject();
            if (input.ValueKind != JsonValueKind.Object)
                throw new GeminiRequestException(
                    $"functionCall.args must be a JSON object at contents[{messageIndex}].parts[{partIndex}].");
            return new ToolUseBlockParam { Id = id, Name = call.Name, Input = input };
        }

        var response = part.FunctionResponse!;
        if (response.Extensions is { Count: > 0 })
            throw UnsupportedPart(messageIndex, partIndex,
                "functionResponse." + response.Extensions.Keys.First());
        if (response.Parts is not null)
            throw new GeminiRequestException(
                $"Multimodal functionResponse.parts is not supported at contents[{messageIndex}].parts[{partIndex}].");
        if (string.IsNullOrWhiteSpace(response.Name))
            throw new GeminiRequestException(
                $"functionResponse.name is required at contents[{messageIndex}].parts[{partIndex}].");

        var responseId = response.Id;
        if (string.IsNullOrWhiteSpace(responseId)
            && pendingCalls.TryGetValue(response.Name, out var pending)
            && pending.Count > 0)
            responseId = pending.Dequeue();
        responseId ??= $"gemini_response_{messageIndex}_{partIndex}";

        var responseValue = response.Response;
        var isError = responseValue is { ValueKind: JsonValueKind.Object } responseObject
            && responseObject.TryGetProperty("error", out _);
        var result = NormalizeFunctionOutput(responseValue);
        return new ToolResultBlockParam
        {
            ToolUseId = responseId,
            Content = result,
            IsError = isError ? true : null,
        };
    }

    private static IReadOnlyList<TextBlockParam>? ConvertSystem(GeminiContent? system)
    {
        if (system is null) return null;
        if (system.Extensions is { Count: > 0 })
            throw new GeminiRequestException(
                $"Unsupported systemInstruction field '{system.Extensions.Keys.First()}'.");
        var blocks = new List<TextBlockParam>(system.Parts.Count);
        for (var i = 0; i < system.Parts.Count; i++)
        {
            var part = system.Parts[i];
            if (part.Text is null
                || part.InlineData is not null
                || part.FileData is not null
                || part.FunctionCall is not null
                || part.FunctionResponse is not null
                || part.ExecutableCode is not null
                || part.CodeExecutionResult is not null
                || part.Extensions is { Count: > 0 })
                throw new GeminiRequestException(
                    $"systemInstruction.parts[{i}] must be a text part.");
            blocks.Add(new TextBlockParam { Text = part.Text });
        }
        return blocks.Count == 0 ? null : blocks;
    }

    private static IReadOnlyList<Tool>? ConvertTools(IReadOnlyList<GeminiTool>? source)
    {
        if (source is null) return null;
        var tools = new List<Tool>();
        for (var toolIndex = 0; toolIndex < source.Count; toolIndex++)
        {
            var group = source[toolIndex];
            if (group.Extensions is { Count: > 0 })
                throw new GeminiRequestException(
                    $"Unsupported Gemini server tool '{group.Extensions.Keys.First()}' at tools[{toolIndex}].");
            if (group.FunctionDeclarations is null) continue;

            foreach (var declaration in group.FunctionDeclarations)
            {
                if (declaration.Extensions is { Count: > 0 })
                    throw new GeminiRequestException(
                        $"Unsupported field '{declaration.Extensions.Keys.First()}' on function '{declaration.Name}'.");
                if (string.IsNullOrWhiteSpace(declaration.Name))
                    throw new GeminiRequestException("Function declaration name must not be empty.");
                tools.Add(new Tool
                {
                    Name = declaration.Name,
                    Description = declaration.Description,
                    InputSchema = ConvertInputSchema(declaration),
                });
            }
        }
        return tools.Count == 0 ? null : tools;
    }

    private static InputSchema ConvertInputSchema(GeminiFunctionDeclaration declaration)
    {
        var schema = declaration.ParametersJsonSchema ?? declaration.Parameters;
        if (schema is null || schema.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return new InputSchema();
        if (schema.Value.ValueKind != JsonValueKind.Object)
            throw new GeminiRequestException(
                $"Function '{declaration.Name}' parameters must be a JSON object schema.");

        var root = schema.Value;
        var type = root.TryGetProperty("type", out var typeElement)
            && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()?.ToLowerInvariant() ?? "object"
                : "object";
        JsonElement? properties = root.TryGetProperty("properties", out var propertyElement)
            ? propertyElement.Clone()
            : null;
        IReadOnlyList<string>? required = null;
        if (root.TryGetProperty("required", out var requiredElement))
        {
            if (requiredElement.ValueKind != JsonValueKind.Array)
                throw new GeminiRequestException(
                    $"Function '{declaration.Name}' schema.required must be an array.");
            required = requiredElement.EnumerateArray()
                .Select(static item => item.ValueKind == JsonValueKind.String
                    ? item.GetString()!
                    : throw new GeminiRequestException("Function schema.required entries must be strings."))
                .ToArray();
        }

        return new InputSchema { Type = type, Properties = properties, Required = required };
    }

    private static ToolChoice? ConvertToolChoice(GeminiToolConfig? config)
    {
        var calling = config?.FunctionCallingConfig;
        if (calling is null) return null;
        return calling.Mode?.ToUpperInvariant() switch
        {
            null or "AUTO" or "VALIDATED" or "MODE_UNSPECIFIED" => new ToolChoiceAuto(),
            "NONE" => new ToolChoiceNone(),
            "ANY" when calling.AllowedFunctionNames is [var only] =>
                new ToolChoiceTool { Name = only },
            "ANY" => new ToolChoiceAny(),
            var mode => throw new GeminiRequestException(
                $"Unsupported functionCallingConfig.mode '{mode}'."),
        };
    }

    private static ThinkingConfig? ConvertThinking(GeminiThinkingConfig? config)
    {
        if (config is null) return null;
        if (config.ThinkingBudget == 0) return new ThinkingConfigDisabled();
        if (config.ThinkingBudget is > 0 and var budget)
            return new ThinkingConfigEnabled
            {
                BudgetTokens = budget,
                Display = config.IncludeThoughts == false ? "omitted" : null,
            };
        return new ThinkingConfigAdaptive
        {
            Display = config.IncludeThoughts == false ? "omitted" : null,
        };
    }

    private static string? MapThinkingLevel(string? level) => level?.ToUpperInvariant() switch
    {
        null or "THINKING_LEVEL_UNSPECIFIED" => null,
        "LOW" => "low",
        "HIGH" => "high",
        var other => throw new GeminiRequestException($"Unsupported thinkingLevel '{other}'."),
    };

    private static JsonOutputFormat? BuildOutputFormat(GeminiGenerationConfig? config)
    {
        if (config is null) return null;
        var schema = config.ResponseJsonSchema ?? config.ResponseSchema;
        if (schema is null) return null;
        if (!string.Equals(config.ResponseMimeType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw new GeminiRequestException(
                "responseJsonSchema/responseSchema requires responseMimeType 'application/json'.");
        return new JsonOutputFormat { Schema = schema.Value.Clone() };
    }

    private static GeminiRequestException UnsupportedPart(int messageIndex, int partIndex, string member) =>
        new($"Unsupported Gemini content member '{member}' at contents[{messageIndex}].parts[{partIndex}].");

    private static RedactedThinkingBlockParam? DecodeReasoningCarrier(
        string signature, int messageIndex, int partIndex)
    {
        var unfold = ClaudeReasoningEnvelope.TryUnfold(
            signature, out var encryptedContent, out var bag, out var origin);
        if (unfold == ClaudeReasoningUnfold.Invalid)
            throw new GeminiRequestException(
                $"Invalid bridge reasoning carrier at contents[{messageIndex}].parts[{partIndex}].");
        return unfold == ClaudeReasoningUnfold.Valid
            ? new RedactedThinkingBlockParam
            {
                Data = encryptedContent,
                ProviderExtensions = ClaudeReasoningEnvelope.WithOrigin(bag, origin),
            }
            : null;
    }

    private static JsonElement EmptyObject()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Google wraps tool output in <c>functionResponse.response.output</c> while
    /// Responses requires <c>function_call_output.output</c> to be a string or a
    /// content-item array. Gemini CLI's ordinary tools return strings; other JSON
    /// values are encoded as strings so an object never reaches the Responses wire.
    /// Multimodal function responses use the separate <c>parts</c> field and are
    /// rejected earlier until that contract is implemented.
    /// </summary>
    private static JsonElement NormalizeFunctionOutput(JsonElement? response)
    {
        if (response is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return JsonString("");
        if (value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("output", out var output))
            value = output;
        return value.ValueKind == JsonValueKind.String
            ? value.Clone()
            : JsonString(value.GetRawText());
    }

    private static JsonElement JsonString(string value)
    {
        using var document = JsonDocument.Parse(CodexJson.EncodeString(value));
        return document.RootElement.Clone();
    }
}
