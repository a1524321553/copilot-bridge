using System.Text;
using System.Text.Json;
using CopilotBridge.Cli.Endpoints.Gemini;
using CopilotBridge.Cli.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace CopilotBridge.UnitTests;

public sealed class GeminiEndpointContractTests
{
    [Fact]
    public void Endpoint_set_exposes_v1beta_and_v1_generation_stream_and_count_paths()
    {
        var builder = WebApplication.CreateSlimBuilder();
        var app = builder.Build();
        app.MapGeminiGenerateContent();
        app.MapGeminiCountTokens();

        var routes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("/gemini/v1beta/models/{model}:generateContent", routes);
        Assert.Contains("/gemini/v1/models/{model}:generateContent", routes);
        Assert.Contains("/gemini/v1beta/models/{model}:streamGenerateContent", routes);
        Assert.Contains("/gemini/v1/models/{model}:streamGenerateContent", routes);
        Assert.Contains("/gemini/v1beta/models/{model}:countTokens", routes);
        Assert.Contains("/gemini/v1/models/{model}:countTokens", routes);
        Assert.Contains("/gemini/{**path}", routes);
    }

    [Fact]
    public void Error_envelope_uses_Google_fields()
    {
        var bytes = GeminiGenerateContentEndpoint.SerializeErrorBytes(
            400, "INVALID_ARGUMENT", "bad model");
        using var document = JsonDocument.Parse(bytes);
        var error = document.RootElement.GetProperty("error");
        Assert.Equal(400, error.GetProperty("code").GetInt32());
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("status").GetString());
        Assert.Equal("bad model", error.GetProperty("message").GetString());
        Assert.DoesNotContain("invalid_argument", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }
}
