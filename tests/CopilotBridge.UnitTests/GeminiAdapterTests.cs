using System.Net.ServerSentEvents;
using System.Text.Json;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Models.Gemini;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Adapters.ClaudeCode;
using CopilotBridge.Cli.Pipeline.Adapters.Gemini;
using CopilotBridge.Cli.Pipeline.Strategies;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CopilotBridge.UnitTests;

/// <summary>Contract tests for the Gemini client edge; no live backend facts.</summary>
public sealed class GeminiAdapterTests
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    [Fact]
    public async Task Request_fixture_maps_text_image_tools_results_and_generation_contract()
    {
        var json = File.ReadAllBytes(Path.Combine(Fixtures, "gemini-request-toolcall.json"));
        var request = JsonSerializer.Deserialize(
            json, JsonContext.Default.GeminiGenerateContentRequest)! with
        {
            Model = "gpt-6.2-sol",
            Stream = true,
        };

        var ir = await Inbound().AdaptAsync(request, new Dictionary<string, string>(), default);

        Assert.Equal("gpt-6.2-sol", ir.Model);
        Assert.True(ir.Stream);
        Assert.Equal(4096, ir.MaxTokens);
        Assert.Equal("Use tools when needed.", ir.System![0].Text);
        Assert.IsType<TextBlockParam>(ir.Messages[0].Content[0]);
        var image = Assert.IsType<ImageBlockParam>(ir.Messages[0].Content[1]);
        var source = Assert.IsType<Base64ImageSource>(image.Source);
        Assert.Equal("image/png", source.MediaType);
        Assert.Equal("iVBORw0KGgo=", source.Data);

        var call = Assert.IsType<ToolUseBlockParam>(ir.Messages[1].Content.Single());
        Assert.Equal("call_read_1", call.Id);
        Assert.Equal("README.md", call.Input.GetProperty("path").GetString());
        var result = Assert.IsType<ToolResultBlockParam>(ir.Messages[2].Content.Single());
        Assert.Equal("call_read_1", result.ToolUseId);
        Assert.Equal("hello", result.Content!.Value.GetString());

        var tool = Assert.Single(ir.Tools!);
        Assert.Equal("read_file", tool.Name);
        Assert.Equal("string", tool.InputSchema!.Properties!.Value
            .GetProperty("path").GetProperty("type").GetString());
        Assert.Equal(new[] { "path" }, tool.InputSchema.Required);
        Assert.IsType<ToolChoiceAuto>(ir.ToolChoice);
        Assert.Equal("high", ir.OutputConfig!.Effort);
        Assert.Equal("object", ir.OutputConfig.Format!.Schema.GetProperty("type").GetString());
        Assert.IsType<ThinkingConfigAdaptive>(ir.Thinking);
        Assert.Equal(new[] { "STOP" }, ir.StopSequences);
    }

    [Fact]
    public async Task Legacy_idless_call_and_response_receive_the_same_deterministic_id()
    {
        var request = new GeminiGenerateContentRequest
        {
            Model = "gpt-6.2-sol",
            Contents =
            [
                new GeminiContent
                {
                    Role = "model",
                    Parts =
                    [
                        new GeminiPart
                        {
                            FunctionCall = new GeminiFunctionCall
                            {
                                Name = "read_file",
                                Args = Object("""{"path":"a.txt"}"""),
                            },
                        },
                    ],
                },
                new GeminiContent
                {
                    Role = "user",
                    Parts =
                    [
                        new GeminiPart
                        {
                            FunctionResponse = new GeminiFunctionResponse
                            {
                                Name = "read_file",
                                Response = Object("""{"output":"ok"}"""),
                            },
                        },
                    ],
                },
            ],
        };

        var ir = await Inbound().AdaptAsync(request, new Dictionary<string, string>(), default);
        var call = Assert.IsType<ToolUseBlockParam>(ir.Messages[0].Content.Single());
        var result = Assert.IsType<ToolResultBlockParam>(ir.Messages[1].Content.Single());
        Assert.Equal("gemini_call_0_0", call.Id);
        Assert.Equal(call.Id, result.ToolUseId);
    }

    [Fact]
    public async Task Folded_reasoning_signature_reconstructs_the_responses_provider_carrier()
    {
        using var reasoning = JsonDocument.Parse(
            """{"type":"reasoning","id":"rs_1","encrypted_content":"blob","summary":[]}""");
        Assert.True(ClaudeReasoningEnvelope.TryFold(
            reasoning.RootElement, "gpt-6.2-sol", out var folded));

        var request = new GeminiGenerateContentRequest
        {
            Model = "gpt-6.2-sol",
            Contents =
            [
                new GeminiContent
                {
                    Role = "model",
                    Parts =
                    [
                        new GeminiPart
                        {
                            ThoughtSignature = folded,
                            FunctionCall = new GeminiFunctionCall
                            {
                                Id = "call_1",
                                Name = "read_file",
                                Args = Object("""{"path":"a.txt"}"""),
                            },
                        },
                    ],
                },
            ],
        };

        var ir = await Inbound().AdaptAsync(request, new Dictionary<string, string>(), default);
        Assert.Equal(2, ir.Messages[0].Content.Count);
        var block = Assert.IsType<RedactedThinkingBlockParam>(ir.Messages[0].Content[0]);
        Assert.Equal("blob", block.Data);
        Assert.NotNull(block.ProviderExtensions);
        Assert.IsType<ToolUseBlockParam>(ir.Messages[0].Content[1]);
    }

    [Fact]
    public void Buffered_reasoning_carrier_rides_the_retained_function_call_part()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "id":"msg_1","model":"gpt-6.2-sol","stop_reason":"tool_use",
              "content":[
                {
                  "type":"redacted_thinking","data":"blob",
                  "bridge_reasoning_item":{"type":"reasoning","id":"rs_1","encrypted_content":"blob","summary":[]},
                  "bridge_reasoning_origin":"gpt-6.2-sol"
                },
                {"type":"tool_use","id":"call_1","name":"read_file","input":{"path":"a"}}
              ],
              "usage":{"input_tokens":10,"output_tokens":5}
            }
            """);

        var response = GeminiIrToResponseOutboundAdapter.ConvertBuffered(
            document.RootElement, "fallback");
        var part = Assert.Single(Assert.Single(response.Candidates!).Content!.Parts);
        Assert.NotNull(part.FunctionCall);
        Assert.StartsWith(ClaudeReasoningEnvelope.LegacyV1Prefix, part.ThoughtSignature!);
        Assert.False(part.Thought == true);
    }

    [Fact]
    public async Task Unsupported_file_part_is_rejected_instead_of_becoming_text()
    {
        var request = new GeminiGenerateContentRequest
        {
            Model = "gpt-6.2-sol",
            Contents =
            [
                new GeminiContent
                {
                    Role = "user",
                    Parts =
                    [
                        new GeminiPart
                        {
                            FileData = new GeminiFileData
                            {
                                FileUri = "https://example.test/a.pdf",
                                MimeType = "application/pdf",
                            },
                        },
                    ],
                },
            ],
        };

        var error = await Assert.ThrowsAsync<GeminiRequestException>(async () =>
            await Inbound().AdaptAsync(request, new Dictionary<string, string>(), default));
        Assert.Contains("fileData", error.Message);
    }

    [Fact]
    public void Buffered_response_maps_parts_finish_reason_and_usage()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "id":"msg_1","model":"gpt-6.2-sol","stop_reason":"max_tokens",
              "content":[
                {"type":"text","text":"hello"},
                {"type":"thinking","thinking":"ponder","signature":"sig"},
                {"type":"tool_use","id":"call_1","name":"read_file","input":{"path":"a"}}
              ],
              "usage":{"input_tokens":100,"output_tokens":30,"cache_read_input_tokens":20,"reasoning_output_tokens":10}
            }
            """);

        var response = GeminiIrToResponseOutboundAdapter.ConvertBuffered(
            document.RootElement, "fallback");
        var candidate = Assert.Single(response.Candidates!);
        Assert.Equal("MAX_TOKENS", candidate.FinishReason);
        Assert.Equal("hello", candidate.Content!.Parts[0].Text);
        Assert.True(candidate.Content.Parts[1].Thought);
        Assert.Equal("sig", candidate.Content.Parts[1].ThoughtSignature);
        Assert.Equal("call_1", candidate.Content.Parts[2].FunctionCall!.Id);
        Assert.Equal(100, response.UsageMetadata!.PromptTokenCount);
        Assert.Equal(20, response.UsageMetadata.CandidatesTokenCount);
        Assert.Equal(10, response.UsageMetadata.ThoughtsTokenCount);
        Assert.Equal(130, response.UsageMetadata.TotalTokenCount);
    }

    [Fact]
    public async Task Stream_buffers_tool_argument_fragments_until_complete_object()
    {
        var context = new BridgeContext<MessagesRequest>
        {
            Request = new BridgeRequest<MessagesRequest>
            {
                Method = "POST",
                Path = "/gemini/v1beta/models/gpt-6.2-sol:streamGenerateContent",
                Body = new MessagesRequest
                {
                    Model = "gpt-6.2-sol",
                    Messages = [],
                    Stream = true,
                },
                Headers = new Dictionary<string, string>(),
            },
            Response = new BridgeResponse(),
        };
        var adapter = new GeminiIrToResponseOutboundAdapter(
            context, NullLogger<GeminiIrToResponseOutboundAdapter>.Instance);

        var output = new List<SseItem<string>>();
        await foreach (var item in adapter.AdaptStreamAsync(ToolStream(), default))
            output.Add(item);

        var functionChunks = output.Select(ParseResponse)
            .Where(response => response.Candidates?[0].Content?.Parts
                .Any(part => part.FunctionCall is not null) == true)
            .ToList();
        var functionChunk = Assert.Single(functionChunks);
        var call = Assert.Single(functionChunk.Candidates![0].Content!.Parts).FunctionCall!;
        Assert.Equal("call_1", call.Id);
        Assert.Equal("a.txt", call.Args!.Value.GetProperty("path").GetString());
        Assert.DoesNotContain(output, item => item.Data.Contains("{\"path\"", StringComparison.Ordinal)
            && !item.Data.Contains("a.txt", StringComparison.Ordinal));
        Assert.Equal("STOP", ParseResponse(output[^1]).Candidates![0].FinishReason);
    }

    [Fact]
    public async Task Stream_preserves_bridge_keepalive_activity_without_model_content()
    {
        var context = new BridgeContext<MessagesRequest>
        {
            Request = new BridgeRequest<MessagesRequest>
            {
                Method = "POST",
                Path = "/gemini/v1beta/models/gpt-6.2-sol:streamGenerateContent",
                Body = new MessagesRequest { Model = "gpt-6.2-sol", Messages = [], Stream = true },
                Headers = new Dictionary<string, string>(),
            },
            Response = new BridgeResponse(),
        };
        var adapter = new GeminiIrToResponseOutboundAdapter(
            context, NullLogger<GeminiIrToResponseOutboundAdapter>.Instance);

        var output = new List<SseItem<string>>();
        await foreach (var item in adapter.AdaptStreamAsync(KeepaliveStream(), default))
            output.Add(item);

        Assert.True(StreamKeepAlive.IsInjected(output[0]));
        Assert.Equal("{\"type\":\"ping\"}", output[0].Data);
    }

    [Fact]
    public void Gemini_response_serialization_uses_Google_camelCase_names()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new GeminiCountTokensResponse { TotalTokens = 42 },
            JsonContext.Default.GeminiCountTokensResponse);
        var json = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"totalTokens\":42", json);
        Assert.DoesNotContain("total_tokens", json, StringComparison.Ordinal);
    }

    private static GeminiToIrInboundAdapter Inbound() =>
        new(NullLogger<GeminiToIrInboundAdapter>.Instance);

    private static JsonElement Object(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static GeminiGenerateContentResponse ParseResponse(SseItem<string> item) =>
        JsonSerializer.Deserialize(
            item.Data, JsonContext.Default.GeminiGenerateContentResponse)!;

    private static async IAsyncEnumerable<SseItem<string>> ToolStream()
    {
        yield return new(
            """{"type":"message_start","message":{"id":"msg_1","model":"gpt-6.2-sol","content":[],"usage":{"input_tokens":10,"output_tokens":0}}}""",
            "message_start");
        yield return new(
            """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"call_1","name":"read_file","input":{}}}""",
            "content_block_start");
        yield return new(
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"path\":"}}""",
            "content_block_delta");
        yield return new(
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"\"a.txt\"}"}}""",
            "content_block_delta");
        yield return new(
            """{"type":"content_block_stop","index":0}""",
            "content_block_stop");
        yield return new(
            """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"input_tokens":10,"output_tokens":5}}""",
            "message_delta");
        yield return new("""{"type":"message_stop"}""", "message_stop");
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<SseItem<string>> KeepaliveStream()
    {
        yield return StreamKeepAlive.Ping();
        yield return new(
            """{"type":"message_start","message":{"id":"msg_1","model":"gpt-6.2-sol","content":[],"usage":{"input_tokens":1,"output_tokens":0}}}""",
            "message_start");
        yield return new(
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"input_tokens":1,"output_tokens":0}}""",
            "message_delta");
        yield return new("""{"type":"message_stop"}""", "message_stop");
        await Task.CompletedTask;
    }
}
