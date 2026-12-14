using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Gemini;
using CopilotBridge.Cli.Pipeline.Adapters.Gemini;
using CopilotBridge.Cli.Pipeline.Routing;
using CopilotBridge.Cli.Pipeline.Strategies.Codex;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CopilotBridge.UnitTests.Invariant;

/// <summary>
/// Captured-shape regression from the first real Gemini CLI behavior run
/// (2026-12-02): Google wraps tool output under response.output, while Copilot
/// Responses rejects an object-valued function_call_output.output.
/// </summary>
public sealed class GeminiResponsesRoundTripTests
{
    [Fact]
    public async Task Captured_function_response_wrapper_becomes_matching_string_output()
    {
        var path = Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "gemini-request-function-response-capture.json");
        var request = JsonSerializer.Deserialize(
            File.ReadAllBytes(path), JsonContext.Default.GeminiGenerateContentRequest)! with
        {
            Model = "gpt-6.2-sol",
            Stream = true,
        };
        var adapter = new GeminiToIrInboundAdapter(
            NullLogger<GeminiToIrInboundAdapter>.Instance);

        var ir = await adapter.AdaptAsync(request, new Dictionary<string, string>(), default);
        var wire = JsonNode.Parse(
            ResponsesRequestBuilder.Build(ir, new CodexModelProfileCatalog()).Body)!.AsObject();
        var items = wire["input"]!.AsArray();
        var call = items.Select(static item => item!.AsObject())
            .Single(item => (string?)item["type"] == "function_call");
        var output = items.Select(static item => item!.AsObject())
            .Single(item => (string?)item["type"] == "function_call_output");

        Assert.Equal("call_capture_1", (string?)call["call_id"]);
        Assert.Equal((string?)call["call_id"], (string?)output["call_id"]);
        Assert.Equal(JsonValueKind.String, output["output"]!.GetValueKind());
        Assert.Equal(
            "<untrusted_context>\nOutput: (empty)\n</untrusted_context>",
            (string?)output["output"]);
    }
}
