using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Endpoints.ClaudeCode;
using CopilotBridge.Cli.Hosting.Logging;
using CopilotBridge.Cli.Hosting.Options;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Models.Gemini;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Adapters.Gemini;
using CopilotBridge.Cli.Pipeline.Routing;
using CopilotBridge.Cli.Pipeline.Strategies.Codex;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace CopilotBridge.Cli.Endpoints.Gemini;

/// <summary>Route-aware Gemini <c>countTokens</c> adapter.</summary>
internal static class GeminiCountTokensEndpoint
{
    public static IEndpointRouteBuilder MapGeminiCountTokens(this IEndpointRouteBuilder app)
    {
        app.MapPost("/gemini/v1beta/models/{model}:countTokens", HandleAsync);
        app.MapPost("/gemini/v1/models/{model}:countTokens", HandleAsync);
        return app;
    }

    private static async Task HandleAsync(
        HttpContext httpCtx,
        string model,
        ICopilotClient copilot,
        ModelRoutePlanner routePlanner,
        BridgeContext<MessagesRequest> bridgeCtx,
        CodexModelProfileCatalog codexProfiles,
        ResponsesAdmissionEstimator estimator,
        IOptions<CcToResponsesOptions> ccOptions,
        GeminiToIrInboundAdapter inboundAdapter,
        RequestSummaryLogger summaryLogger,
        RequestAudit audit)
    {
        var ct = httpCtx.RequestAborted;
        var sw = Stopwatch.StartNew();
        var seq = BridgeIoSeq.Next();
        var traceId = BridgeIoSeq.BuildTraceId(seq, DateTime.UtcNow);
        using var _traceScope = Serilog.Context.LogContext.PushProperty("ReqTrace", traceId);

        var responseStatus = StatusCodes.Status500InternalServerError;
        byte[] responseBody = [];
        string? endpointError = null;
        var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inboundHeaders = SnapshotAndRedact(httpCtx.Request.Headers);
        var summary = new RequestSummary
        {
            Kind = "gemini_count_tokens",
            RequestedModel = model,
            ResolvedModel = model,
        };

        try
        {
            GeminiCountTokensRequest? clientBody;
            using (var inbound = await InboundBody.ReadPooledAsync(httpCtx.Request.Body, ct)
                       .ConfigureAwait(false))
            {
                audit.RecordInbound(seq, traceId, httpCtx.Request.Method,
                    httpCtx.Request.Path.Value ?? "", inboundHeaders, inbound.Memory);
                try
                {
                    clientBody = JsonSerializer.Deserialize(
                        inbound.Memory.Span, JsonContext.Default.GeminiCountTokensRequest);
                }
                catch (JsonException ex)
                {
                    throw new GeminiRequestException(
                        "Invalid Gemini countTokens body: " + ex.Message);
                }
            }
            if (clientBody is null)
                throw new GeminiRequestException("Gemini countTokens body must be a JSON object.");
            if (clientBody.Extensions is { Count: > 0 })
                throw new GeminiRequestException(
                    $"Unsupported Gemini countTokens field '{clientBody.Extensions.Keys.First()}'.");

            var irBody = await inboundAdapter.AdaptAsync(
                GeminiToIrInboundAdapter.FromCountRequest(clientBody, model),
                inboundHeaders, ct);
            irBody = irBody with { Stream = null };

            bridgeCtx.Request = new BridgeRequest<MessagesRequest>
            {
                Method = httpCtx.Request.Method,
                Path = httpCtx.Request.Path.Value ?? "",
                Body = irBody,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            };
            bridgeCtx.Response = new BridgeResponse();
            bridgeCtx.Ct = ct;
            bridgeCtx.TraceId = traceId;
            bridgeCtx.InboundBetas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var target = routePlanner.Plan(bridgeCtx);
            summary.ResolvedModel = bridgeCtx.Request.Body.Model;
            summary.TargetVendor = target.Vendor.ToString();
            summary.TargetEndpoint = "/v1/messages/count_tokens";

            byte[] upstreamBody = target.Vendor switch
            {
                BackendVendor.CopilotAnthropic => JsonSerializer.SerializeToUtf8Bytes(
                    bridgeCtx.Request.Body, JsonContext.Default.MessagesRequest),
                BackendVendor.CopilotResponses => ResponsesRequestBuilder.Build(
                    bridgeCtx.Request.Body,
                    codexProfiles,
                    filterRecursiveAgentTool: ccOptions.Value.PreventRecursiveAgentDelegation
                                              && bridgeCtx.IsClaudeCodeSubagent).Body,
                _ => throw new GeminiRequestException(
                    $"countTokens does not support target backend {target.Vendor}; choose an existing Anthropic or Responses model."),
            };

            audit.RecordUpstreamRequest(
                seq, traceId, "POST", "/v1/messages/count_tokens",
                bridgeCtx.Request.Headers, upstreamBody, upstreamBody.Length);

            using var upstream = await copilot.PostCountTokensAsync(upstreamBody, ct);
            var upstreamHeaders = Snapshot(upstream.Headers, upstream.Content.Headers);
            var raw = await upstream.Content.ReadAsByteArrayAsync(ct);
            responseStatus = (int)upstream.StatusCode;
            audit.RecordUpstreamResponse(
                seq, traceId, responseStatus, upstreamHeaders, raw, raw.Length);

            if (!upstream.IsSuccessStatusCode)
            {
                var detail = raw.Length == 0
                    ? $"Copilot returned HTTP {responseStatus}."
                    : Encoding.UTF8.GetString(raw);
                responseBody = await GeminiGenerateContentEndpoint.WriteErrorAsync(
                    httpCtx, responseStatus, StatusFor(responseStatus), detail, ct);
                responseHeaders["Content-Type"] = "application/json";
                return;
            }

            if (!CountTokensResponseParser.TryParse(raw, out var rawCount, out var parseError))
                throw new InvalidOperationException(
                    "Invalid Copilot count_tokens response: " + parseError);

            var returnedCount = rawCount;
            if (target.Vendor == BackendVendor.CopilotResponses)
            {
                var estimate = estimator.Estimate(bridgeCtx.Request.Body.Model, rawCount);
                returnedCount = estimate.InputTokens;
                summary.RawCountInputTokens = rawCount;
                summary.CountCalibrationId = estimate.CalibrationId;
                summary.CountCalibrationReserve = estimate.Reserve;
            }

            summary.ReturnedCountInputTokens = returnedCount;
            summary.Usage.InputTokens = returnedCount;
            responseBody = JsonSerializer.SerializeToUtf8Bytes(
                new GeminiCountTokensResponse { TotalTokens = returnedCount },
                JsonContext.Default.GeminiCountTokensResponse);
            responseStatus = StatusCodes.Status200OK;
            responseHeaders["Content-Type"] = "application/json";
            httpCtx.Response.StatusCode = responseStatus;
            httpCtx.Response.ContentType = "application/json";
            httpCtx.Response.ContentLength = responseBody.Length;
            await httpCtx.Response.Body.WriteAsync(responseBody, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            endpointError = "cancelled by client";
            summary.Error = endpointError;
            throw;
        }
        catch (Exception ex) when (ex is GeminiRequestException or UnknownModelException)
        {
            endpointError = ex.Message;
            summary.Error = ex.Message;
            responseStatus = StatusCodes.Status400BadRequest;
            if (!httpCtx.Response.HasStarted)
            {
                responseBody = await GeminiGenerateContentEndpoint.WriteErrorAsync(
                    httpCtx, responseStatus, "INVALID_ARGUMENT", ex.Message, CancellationToken.None);
                responseHeaders["Content-Type"] = "application/json";
            }
        }
        catch (Exception ex)
        {
            endpointError = ex.Message;
            summary.Error = $"{ex.GetType().Name}: {ex.Message}";
            responseStatus = StatusCodes.Status502BadGateway;
            if (!httpCtx.Response.HasStarted)
            {
                responseBody = await GeminiGenerateContentEndpoint.WriteErrorAsync(
                    httpCtx, responseStatus, "INTERNAL", ex.Message, CancellationToken.None);
                responseHeaders["Content-Type"] = "application/json";
            }
        }
        finally
        {
            sw.Stop();
            summary.StatusCode = responseStatus;
            summary.DurationMs = sw.ElapsedMilliseconds;
            summaryLogger.Log(summary);
            audit.RecordInboundResponse(
                seq, traceId, responseStatus, responseHeaders,
                responseBody, responseBody.Length,
                error: endpointError, durationMs: sw.ElapsedMilliseconds);
        }
    }

    private static string StatusFor(int code) => code switch
    {
        400 => "INVALID_ARGUMENT",
        401 => "UNAUTHENTICATED",
        403 => "PERMISSION_DENIED",
        404 => "NOT_FOUND",
        429 => "RESOURCE_EXHAUSTED",
        504 => "DEADLINE_EXCEEDED",
        _ => "INTERNAL",
    };

    private static Dictionary<string, string> SnapshotAndRedact(IHeaderDictionary headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
            result[header.Key] = header.Key.Equals("x-goog-api-key", StringComparison.OrdinalIgnoreCase)
                ? "[redacted]"
                : header.Value.ToString();
        return result;
    }

    private static Dictionary<string, string> Snapshot(
        System.Net.Http.Headers.HttpResponseHeaders headers,
        System.Net.Http.Headers.HttpContentHeaders contentHeaders)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers) result[header.Key] = string.Join(',', header.Value);
        foreach (var header in contentHeaders) result[header.Key] = string.Join(',', header.Value);
        return result;
    }
}
