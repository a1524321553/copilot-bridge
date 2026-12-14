using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Models.Gemini;
using CopilotBridge.Cli.Pipeline.Adapters.ClaudeCode;
using CopilotBridge.Cli.Pipeline.Strategies;
using CopilotBridge.Cli.Pipeline.Strategies.Codex;
using Microsoft.Extensions.Logging;

namespace CopilotBridge.Cli.Pipeline.Adapters.Gemini;

/// <summary>
/// Gemini client-edge outbound translator: Anthropic response IR → Google
/// GenerateContent JSON/SSE. Tool argument fragments are buffered until block
/// stop so Gemini never sees an invalid partial JSON object.
/// </summary>
internal sealed class GeminiIrToResponseOutboundAdapter
    : IClientOutboundAdapter<MessagesRequest>
{
    private readonly BridgeContext<MessagesRequest> _ctx;
    private readonly ILogger<GeminiIrToResponseOutboundAdapter> _log;

    public GeminiIrToResponseOutboundAdapter(
        BridgeContext<MessagesRequest> ctx,
        ILogger<GeminiIrToResponseOutboundAdapter> log)
    {
        _ctx = ctx;
        _log = log;
    }

    public string Name => "GeminiIrToResponseOutbound";

    public async IAsyncEnumerable<SseItem<string>> AdaptStreamAsync(
        IAsyncEnumerable<SseItem<string>> irStream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        _log.LogDebug("adapter {Name}: streaming IR→Gemini", Name);
        var translator = new AnthropicToGeminiStream(_ctx.Request.Body.Model);

        await foreach (var item in irStream.WithCancellation(ct))
        {
            if (StreamKeepAlive.IsInjected(item))
            {
                yield return item;
                continue;
            }
            if (NativeResponsesEventCarrier.IsPrivate(item))
                continue;
            foreach (var response in translator.Translate(item))
                yield return new SseItem<string>(Serialize(response));
        }

        foreach (var response in translator.Flush())
            yield return new SseItem<string>(Serialize(response));
    }

    public ValueTask<byte[]> AdaptBufferedAsync(byte[] irBody, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(irBody);
        var response = ConvertBuffered(document.RootElement, _ctx.Request.Body.Model);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            response, JsonContext.Default.GeminiGenerateContentResponse);
        _log.LogDebug("adapter {Name}: buffered IR→Gemini bytes={Bytes}", Name, bytes.Length);
        return ValueTask.FromResult(bytes);
    }

    internal static GeminiGenerateContentResponse ConvertBuffered(
        JsonElement root,
        string fallbackModel)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Anthropic response IR must be a JSON object.");

        var parts = new List<GeminiPart>();
        string? pendingReasoningCarrier = null;
        if (root.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var type = ReadString(block, "type");
                switch (type)
                {
                    case "text":
                        if (ReadString(block, "text") is { } text)
                        {
                            parts.Add(new GeminiPart
                            {
                                Text = text,
                                ThoughtSignature = pendingReasoningCarrier,
                            });
                            pendingReasoningCarrier = null;
                        }
                        break;
                    case "thinking":
                        parts.Add(new GeminiPart
                        {
                            Text = ReadString(block, "thinking") ?? "",
                            Thought = true,
                            ThoughtSignature = ReadString(block, "signature"),
                        });
                        break;
                    case "redacted_thinking":
                        pendingReasoningCarrier = ReadReasoningCarrier(block)
                            ?? pendingReasoningCarrier;
                        break;
                    case "tool_use":
                        var input = block.TryGetProperty("input", out var inputElement)
                            && inputElement.ValueKind == JsonValueKind.Object
                                ? inputElement.Clone()
                                : EmptyObject();
                        parts.Add(new GeminiPart
                        {
                            FunctionCall = new GeminiFunctionCall
                            {
                                Id = ReadString(block, "id"),
                                Name = ReadString(block, "name") ?? "unknown_tool",
                                Args = input,
                            },
                            ThoughtSignature = pendingReasoningCarrier,
                        });
                        pendingReasoningCarrier = null;
                        break;
                }
            }
        }

        var usage = ReadUsage(root);
        var model = ReadString(root, "model") ?? fallbackModel;
        return new GeminiGenerateContentResponse
        {
            ResponseId = ReadString(root, "id") ?? "response_bridge",
            ModelVersion = model,
            Candidates =
            [
                new GeminiCandidate
                {
                    Index = 0,
                    Content = new GeminiContent { Role = "model", Parts = parts },
                    FinishReason = MapFinishReason(ReadString(root, "stop_reason")),
                },
            ],
            UsageMetadata = usage,
        };
    }

    private static string Serialize(GeminiGenerateContentResponse response) =>
        JsonSerializer.Serialize(response, JsonContext.Default.GeminiGenerateContentResponse);

    private static GeminiUsageMetadata? ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage)
            || usage.ValueKind != JsonValueKind.Object)
            return null;

        var input = ReadInt(usage, "input_tokens") ?? 0;
        var output = ReadInt(usage, "output_tokens") ?? 0;
        var cached = ReadInt(usage, "cache_read_input_tokens") ?? 0;
        var reasoning = ReadInt(usage, "reasoning_output_tokens") ?? 0;
        reasoning = Math.Clamp(reasoning, 0, output);
        return BuildUsage(input, output, cached, reasoning);
    }

    private static GeminiUsageMetadata BuildUsage(int input, int output, int cached, int reasoning) =>
        new()
        {
            PromptTokenCount = input,
            CandidatesTokenCount = Math.Max(0, output - reasoning),
            CachedContentTokenCount = cached > 0 ? cached : null,
            ThoughtsTokenCount = reasoning > 0 ? reasoning : null,
            TotalTokenCount = input + output,
        };

    private static string MapFinishReason(string? stopReason) => stopReason switch
    {
        "max_tokens" => "MAX_TOKENS",
        "refusal" => "SAFETY",
        "error" => "OTHER",
        _ => "STOP",
    };

    private static string? ReadReasoningCarrier(JsonElement block)
    {
        if (block.TryGetProperty(ClaudeReasoningEnvelope.Marker, out var item)
            && item.ValueKind == JsonValueKind.Object)
        {
            var origin = ReadString(block, ClaudeReasoningEnvelope.OriginMarker);
            return ClaudeReasoningEnvelope.TryFold(item, origin, out var folded)
                ? folded
                : null;
        }
        return ReadString(block, "data");
    }

    private static string? ReadString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadInt(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.TryGetInt32(out var number)
            ? number
            : null;

    private static JsonElement EmptyObject()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    /// <summary>Stateful Anthropic SSE → Gemini response-chunk translator.</summary>
    private sealed class AnthropicToGeminiStream
    {
        private readonly string _fallbackModel;
        private readonly Dictionary<int, BlockState> _blocks = new();
        private string _responseId = "response_bridge";
        private string? _model;
        private string? _stopReason;
        private int _inputTokens;
        private int _outputTokens;
        private int _cachedTokens;
        private int _reasoningTokens;
        private bool _terminalEmitted;
        private string? _pendingReasoningCarrier;

        public AnthropicToGeminiStream(string fallbackModel)
        {
            _fallbackModel = fallbackModel;
        }

        public IEnumerable<GeminiGenerateContentResponse> Translate(SseItem<string> item)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(item.Data);
            }
            catch (JsonException)
            {
                yield break;
            }

            using (document)
            {
                var root = document.RootElement;
                var type = ReadString(root, "type") ?? item.EventType;
                switch (type)
                {
                    case "message_start":
                        ReadMessageStart(root);
                        break;
                    case "content_block_start":
                        foreach (var response in StartBlock(root)) yield return response;
                        break;
                    case "content_block_delta":
                        foreach (var response in AddDelta(root)) yield return response;
                        break;
                    case "content_block_stop":
                        foreach (var response in StopBlock(root)) yield return response;
                        break;
                    case "message_delta":
                        ReadMessageDelta(root);
                        break;
                    case "message_stop":
                        foreach (var index in _blocks.Keys.Order().ToArray())
                        {
                            foreach (var response in EmitBlock(index)) yield return response;
                        }
                        foreach (var response in EmitTerminal()) yield return response;
                        break;
                }
            }
        }

        public IEnumerable<GeminiGenerateContentResponse> Flush()
        {
            if (_terminalEmitted) yield break;
            foreach (var index in _blocks.Keys.Order().ToArray())
            {
                foreach (var response in EmitBlock(index))
                    yield return response;
            }
            throw new InvalidDataException(
                "Anthropic response IR ended before the required message_stop event.");
        }

        private void ReadMessageStart(JsonElement root)
        {
            if (!root.TryGetProperty("message", out var message)
                || message.ValueKind != JsonValueKind.Object)
                return;
            _responseId = ReadString(message, "id") ?? _responseId;
            _model = ReadString(message, "model") ?? _model;
            if (message.TryGetProperty("usage", out var usage)
                && usage.ValueKind == JsonValueKind.Object)
            {
                _inputTokens = ReadInt(usage, "input_tokens") ?? _inputTokens;
                _outputTokens = ReadInt(usage, "output_tokens") ?? _outputTokens;
                _cachedTokens = ReadInt(usage, "cache_read_input_tokens") ?? _cachedTokens;
                _reasoningTokens = ReadInt(usage, "reasoning_output_tokens") ?? _reasoningTokens;
            }
        }

        private IEnumerable<GeminiGenerateContentResponse> StartBlock(JsonElement root)
        {
            if (!root.TryGetProperty("index", out var indexElement)
                || !indexElement.TryGetInt32(out var index)
                || !root.TryGetProperty("content_block", out var block)
                || block.ValueKind != JsonValueKind.Object)
                yield break;

            var state = new BlockState
            {
                Type = ReadString(block, "type") ?? "unknown",
                Id = ReadString(block, "id"),
                Name = ReadString(block, "name"),
                Signature = ReadString(block, "signature"),
                Data = ReadReasoningCarrier(block),
            };
            if (ReadString(block, "text") is { Length: > 0 } initialText)
            {
                state.Text.Append(initialText);
                if (state.Type == "text")
                    yield return Chunk(new GeminiPart { Text = initialText });
            }
            if (ReadString(block, "thinking") is { Length: > 0 } initialThinking)
                state.Text.Append(initialThinking);
            if (block.TryGetProperty("input", out var input)
                && input.ValueKind == JsonValueKind.Object
                && input.EnumerateObject().Any())
                state.InitialInput = input.GetRawText();
            _blocks[index] = state;
        }

        private IEnumerable<GeminiGenerateContentResponse> AddDelta(JsonElement root)
        {
            if (!root.TryGetProperty("index", out var indexElement)
                || !indexElement.TryGetInt32(out var index)
                || !_blocks.TryGetValue(index, out var state)
                || !root.TryGetProperty("delta", out var delta)
                || delta.ValueKind != JsonValueKind.Object)
                yield break;

            switch (ReadString(delta, "type"))
            {
                case "text_delta":
                    if (ReadString(delta, "text") is { } text)
                    {
                        state.Text.Append(text);
                        if (text.Length > 0) yield return Chunk(new GeminiPart { Text = text });
                    }
                    break;
                case "thinking_delta":
                    if (ReadString(delta, "thinking") is { } thinking)
                        state.Text.Append(thinking);
                    break;
                case "signature_delta":
                    state.Signature = ReadString(delta, "signature") ?? state.Signature;
                    break;
                case "input_json_delta":
                    if (ReadString(delta, "partial_json") is { } partial)
                        state.Input.Append(partial);
                    break;
            }
        }

        private IEnumerable<GeminiGenerateContentResponse> StopBlock(JsonElement root)
        {
            if (!root.TryGetProperty("index", out var indexElement)
                || !indexElement.TryGetInt32(out var index))
                yield break;
            foreach (var response in EmitBlock(index))
                yield return response;
        }

        private IEnumerable<GeminiGenerateContentResponse> EmitBlock(int index)
        {
            if (!_blocks.Remove(index, out var state)) yield break;
            switch (state.Type)
            {
                case "tool_use":
                    var raw = state.Input.Length > 0
                        ? state.Input.ToString()
                        : state.InitialInput ?? "{}";
                    JsonElement args;
                    try
                    {
                        using var argsDocument = JsonDocument.Parse(raw);
                        if (argsDocument.RootElement.ValueKind != JsonValueKind.Object)
                            throw new JsonException("Tool arguments must be a JSON object.");
                        args = argsDocument.RootElement.Clone();
                    }
                    catch (JsonException ex)
                    {
                        throw new JsonException(
                            $"IR tool arguments for '{state.Name ?? "unknown_tool"}' were not complete JSON.", ex);
                    }
                    yield return Chunk(new GeminiPart
                    {
                        FunctionCall = new GeminiFunctionCall
                        {
                            Id = state.Id,
                            Name = state.Name ?? "unknown_tool",
                            Args = args,
                        },
                    });
                    break;
                case "thinking":
                    yield return Chunk(new GeminiPart
                    {
                        Text = state.Text.ToString(),
                        Thought = true,
                        ThoughtSignature = state.Signature,
                    });
                    break;
                case "redacted_thinking" when !string.IsNullOrEmpty(state.Data):
                    _pendingReasoningCarrier = state.Data;
                    break;
            }
        }

        private void ReadMessageDelta(JsonElement root)
        {
            if (root.TryGetProperty("delta", out var delta)
                && delta.ValueKind == JsonValueKind.Object)
                _stopReason = ReadString(delta, "stop_reason") ?? _stopReason;
            if (root.TryGetProperty("usage", out var usage)
                && usage.ValueKind == JsonValueKind.Object)
            {
                _inputTokens = ReadInt(usage, "input_tokens") ?? _inputTokens;
                _outputTokens = ReadInt(usage, "output_tokens") ?? _outputTokens;
                _cachedTokens = ReadInt(usage, "cache_read_input_tokens") ?? _cachedTokens;
                _reasoningTokens = ReadInt(usage, "reasoning_output_tokens") ?? _reasoningTokens;
            }
        }

        private IEnumerable<GeminiGenerateContentResponse> EmitTerminal()
        {
            if (_terminalEmitted) yield break;
            _terminalEmitted = true;
            _reasoningTokens = Math.Clamp(_reasoningTokens, 0, _outputTokens);
            yield return new GeminiGenerateContentResponse
            {
                ResponseId = _responseId,
                ModelVersion = _model ?? _fallbackModel,
                Candidates =
                [
                    new GeminiCandidate
                    {
                        Index = 0,
                        Content = new GeminiContent { Role = "model", Parts = [] },
                        FinishReason = MapFinishReason(_stopReason),
                    },
                ],
                UsageMetadata = BuildUsage(
                    _inputTokens, _outputTokens, _cachedTokens, _reasoningTokens),
            };
        }

        private GeminiGenerateContentResponse Chunk(GeminiPart part)
        {
            if (part.Thought != true && _pendingReasoningCarrier is { } carrier)
            {
                part = part with { ThoughtSignature = carrier };
                _pendingReasoningCarrier = null;
            }
            return new GeminiGenerateContentResponse
            {
                ResponseId = _responseId,
                ModelVersion = _model ?? _fallbackModel,
                Candidates =
                [
                    new GeminiCandidate
                    {
                        Index = 0,
                        Content = new GeminiContent { Role = "model", Parts = [part] },
                    },
                ],
            };
        }

        private sealed class BlockState
        {
            public required string Type { get; init; }
            public string? Id { get; init; }
            public string? Name { get; init; }
            public string? Signature { get; set; }
            public string? Data { get; init; }
            public string? InitialInput { get; set; }
            public StringBuilder Text { get; } = new();
            public StringBuilder Input { get; } = new();
        }
    }
}
