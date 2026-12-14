using System.Diagnostics;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Endpoints.ClaudeCode;
using CopilotBridge.Cli.Hosting.Logging;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Models.Gemini;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Adapters.Gemini;
using CopilotBridge.Cli.Pipeline.Routing;
using CopilotBridge.Cli.Pipeline.Strategies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace CopilotBridge.Cli.Endpoints.Gemini;

/// <summary>
/// Gemini Developer API generation edge used by Gemini CLI. The Google request
/// shape is translated into the shared Anthropic IR, then the existing model
/// router selects an already implemented Copilot backend strategy.
/// </summary>
internal static class GeminiGenerateContentEndpoint
{
    public static IEndpointRouteBuilder MapGeminiGenerateContent(this IEndpointRouteBuilder app)
    {
        app.MapPost("/gemini/v1beta/models/{model}:generateContent", HandleUnaryAsync);
        app.MapPost("/gemini/v1/models/{model}:generateContent", HandleUnaryAsync);
        app.MapPost("/gemini/v1beta/models/{model}:streamGenerateContent", HandleStreamingAsync);
        app.MapPost("/gemini/v1/models/{model}:streamGenerateContent", HandleStreamingAsync);
        // Keep unsupported versions/actions client-native instead of a bare ASP.NET 404.
        app.MapPost("/gemini/{**path}", HandleUnsupportedAsync);
        return app;
    }

    private static Task HandleUnaryAsync(
        HttpContext httpCtx,
        string model,
        BridgeContext<MessagesRequest> bridgeCtx,
        IPipelineRunner<MessagesRequest> runner,
        Pipeline<MessagesRequest> pipeline,
        GeminiToIrInboundAdapter inboundAdapter,
        GeminiIrToResponseOutboundAdapter outboundAdapter,
        RequestSummaryLogger summaryLogger,
        RequestAudit audit,
        ILogger<GeminiEndpointTag> log) =>
        HandleAsync(httpCtx, model, streaming: false, bridgeCtx, runner, pipeline,
            inboundAdapter, outboundAdapter, summaryLogger, audit, log);

    private static Task HandleStreamingAsync(
        HttpContext httpCtx,
        string model,
        BridgeContext<MessagesRequest> bridgeCtx,
        IPipelineRunner<MessagesRequest> runner,
        Pipeline<MessagesRequest> pipeline,
        GeminiToIrInboundAdapter inboundAdapter,
        GeminiIrToResponseOutboundAdapter outboundAdapter,
        RequestSummaryLogger summaryLogger,
        RequestAudit audit,
        ILogger<GeminiEndpointTag> log) =>
        HandleAsync(httpCtx, model, streaming: true, bridgeCtx, runner, pipeline,
            inboundAdapter, outboundAdapter, summaryLogger, audit, log);

    private static async Task HandleAsync(
        HttpContext httpCtx,
        string model,
        bool streaming,
        BridgeContext<MessagesRequest> bridgeCtx,
        IPipelineRunner<MessagesRequest> runner,
        Pipeline<MessagesRequest> pipeline,
        GeminiToIrInboundAdapter inboundAdapter,
        GeminiIrToResponseOutboundAdapter outboundAdapter,
        RequestSummaryLogger summaryLogger,
        RequestAudit audit,
        ILogger<GeminiEndpointTag> log)
    {
        var ct = httpCtx.RequestAborted;
        var sw = Stopwatch.StartNew();
        var seq = BridgeIoSeq.Next();
        var traceId = BridgeIoSeq.BuildTraceId(seq, DateTime.UtcNow);
        using var _traceScope = Serilog.Context.LogContext.PushProperty("ReqTrace", traceId);

        var inboundHeaders = SnapshotAndRedact(httpCtx.Request.Headers);
        var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var responseStatus = StatusCodes.Status500InternalServerError;
        byte[] responseBody = [];
        List<CapturedSseEvent>? capturedEvents = null;
        string? endpointError = null;
        BridgeResponse? pipelineResponse = null;
        var summary = new RequestSummary
        {
            Kind = streaming ? "gemini_stream" : "gemini_generate",
            RequestedModel = model,
            ResolvedModel = model,
            Streaming = streaming,
        };

        log.LogDebug("Gemini endpoint enter model={Model} streaming={Streaming}", model, streaming);
        try
        {
            GeminiGenerateContentRequest? clientBody;
            using (var inbound = await InboundBody.ReadPooledAsync(httpCtx.Request.Body, ct)
                       .ConfigureAwait(false))
            {
                audit.RecordInbound(seq, traceId, httpCtx.Request.Method,
                    httpCtx.Request.Path.Value ?? "", inboundHeaders, inbound.Memory);
                try
                {
                    clientBody = JsonSerializer.Deserialize(
                        inbound.Memory.Span, JsonContext.Default.GeminiGenerateContentRequest);
                }
                catch (JsonException ex)
                {
                    throw new GeminiRequestException("Invalid Gemini request body: " + ex.Message);
                }
            }
            if (clientBody is null)
                throw new GeminiRequestException("Gemini request body must be a JSON object.");

            clientBody = clientBody with { Model = model, Stream = streaming };
            var irBody = await inboundAdapter.AdaptAsync(clientBody, inboundHeaders, ct);
            bridgeCtx.Request = new BridgeRequest<MessagesRequest>
            {
                Method = httpCtx.Request.Method,
                Path = httpCtx.Request.Path.Value ?? "",
                Body = irBody,
                // Gemini client headers (notably x-goog-api-key) are downstream-only.
                // Upstream strategies build the official Copilot header set.
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            };
            bridgeCtx.Response = new BridgeResponse();
            bridgeCtx.Ct = ct;
            bridgeCtx.TraceId = traceId;

            await runner.RunAsync(pipeline);
            pipelineResponse = bridgeCtx.Response;
            summary.ResolvedModel = bridgeCtx.Request.Body.Model;
            summary.TargetVendor = bridgeCtx.Target?.Vendor.ToString();
            summary.TargetEndpoint = bridgeCtx.Target?.Endpoint;
            summary.OutboundEffort = bridgeCtx.Response.OutboundEffortCoerced
                ?? bridgeCtx.Request.Body.OutputConfig?.Effort;
            summary.MaxTokens = bridgeCtx.Request.Body.MaxTokens > 0
                ? bridgeCtx.Request.Body.MaxTokens
                : null;

            AuditUpstreamRequest(audit, seq, traceId, bridgeCtx);

            if (bridgeCtx.Response.BufferedUpstreamFault is { } bufferedFault)
                throw bufferedFault;

            responseStatus = bridgeCtx.Response.Status;
            if (responseStatus is < 200 or >= 300)
            {
                var detail = bridgeCtx.Response.BufferedBody is { Length: > 0 } failedBody
                    ? Encoding.UTF8.GetString(failedBody)
                    : $"Copilot returned HTTP {responseStatus}.";
                responseBody = await WriteErrorAsync(
                    httpCtx, responseStatus, StatusFor(responseStatus), detail, ct);
                responseHeaders["Content-Type"] = "application/json";
                return;
            }

            if (bridgeCtx.Response.Mode == ResponseMode.Streaming
                && bridgeCtx.Response.EventStream is not null)
            {
                httpCtx.Response.StatusCode = responseStatus;
                httpCtx.Response.ContentType = "text/event-stream";
                responseHeaders["Content-Type"] = "text/event-stream";
                capturedEvents = audit.NewEventList();
                try
                {
                    var clientStream = outboundAdapter.AdaptStreamAsync(
                        bridgeCtx.Response.EventStream, ct);
                    await foreach (var item in clientStream.WithCancellation(ct))
                    {
                        capturedEvents?.Add(new CapturedSseEvent(
                            EventType: null, Data: item.Data,
                            Filtered: false, Injected: StreamKeepAlive.IsInjected(item)));
                        await WriteSseDataAsync(httpCtx.Response, item.Data, ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    endpointError = ex.Message;
                    var errorJson = SerializeError(
                        StatusCodes.Status502BadGateway, "INTERNAL", ex.Message);
                    capturedEvents?.Add(new CapturedSseEvent(
                        EventType: null, Data: errorJson,
                        Filtered: false, Injected: true));
                    await WriteSseDataAsync(httpCtx.Response, errorJson, CancellationToken.None);
                }
            }
            else if (bridgeCtx.Response.BufferedBody is { } buffered)
            {
                var outBody = await outboundAdapter.AdaptBufferedAsync(buffered, ct);
                if (streaming)
                {
                    httpCtx.Response.StatusCode = responseStatus;
                    httpCtx.Response.ContentType = "text/event-stream";
                    responseHeaders["Content-Type"] = "text/event-stream";
                    var json = Encoding.UTF8.GetString(outBody);
                    capturedEvents = audit.NewEventList();
                    capturedEvents?.Add(new CapturedSseEvent(
                        EventType: null, Data: json, Filtered: false, Injected: false));
                    await WriteSseDataAsync(httpCtx.Response, json, ct);
                }
                else
                {
                    responseBody = outBody;
                    httpCtx.Response.StatusCode = responseStatus;
                    httpCtx.Response.ContentType = "application/json";
                    httpCtx.Response.ContentLength = outBody.Length;
                    responseHeaders["Content-Type"] = "application/json";
                    await httpCtx.Response.Body.WriteAsync(outBody, ct);
                }
            }
            else
            {
                throw new InvalidOperationException("The pipeline returned no Gemini response body.");
            }

            summary.ResponseLeakDetected = bridgeCtx.ResponseLeakDetected;
            summary.RunawayDetected = bridgeCtx.RunawayDetected;
            summary.ToolInputInvalidDetected = bridgeCtx.ToolInputInvalidDetected;
            summary.PoisonedToolResults = bridgeCtx.PoisonedToolResults;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            endpointError = "cancelled by client";
            summary.Error = endpointError;
            throw;
        }
        catch (GeminiRequestException ex)
        {
            endpointError = ex.Message;
            summary.Error = ex.Message;
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status400BadRequest;
                responseBody = await WriteErrorAsync(
                    httpCtx, responseStatus, "INVALID_ARGUMENT", ex.Message, CancellationToken.None);
                responseHeaders["Content-Type"] = "application/json";
            }
        }
        catch (UnknownModelException ex)
        {
            endpointError = ex.Message;
            summary.Error = ex.Message;
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status400BadRequest;
                responseBody = await WriteErrorAsync(
                    httpCtx, responseStatus, "INVALID_ARGUMENT", ex.Message, CancellationToken.None);
                responseHeaders["Content-Type"] = "application/json";
            }
        }
        catch (InvalidOperationException ex) when (
            ex.Message.StartsWith("No strategy matched target ", StringComparison.Ordinal))
        {
            endpointError = ex.Message;
            summary.Error = ex.Message;
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status400BadRequest;
                responseBody = await WriteErrorAsync(
                    httpCtx, responseStatus, "INVALID_ARGUMENT",
                    ex.Message + " Choose a model already supported by this bridge.",
                    CancellationToken.None);
                responseHeaders["Content-Type"] = "application/json";
            }
        }
        catch (UpstreamTimeoutException ex)
        {
            endpointError = ex.Message;
            summary.Error = $"{ex.GetType().Name}: {ex.Message}";
            summary.UpstreamTimeout = UpstreamTimeoutException.PhaseLabel(ex.Phase);
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status504GatewayTimeout;
                responseBody = await WriteErrorAsync(
                    httpCtx, responseStatus, "DEADLINE_EXCEEDED", ex.Message, CancellationToken.None);
                responseHeaders["Content-Type"] = "application/json";
            }
        }
        catch (Exception ex)
        {
            endpointError = ex.Message;
            summary.Error = $"{ex.GetType().Name}: {ex.Message}";
            log.LogError(ex, "Gemini endpoint failed");
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status502BadGateway;
                responseBody = await WriteErrorAsync(
                    httpCtx, responseStatus, "INTERNAL", ex.Message, CancellationToken.None);
                responseHeaders["Content-Type"] = "application/json";
            }
            else
            {
                responseStatus = httpCtx.Response.StatusCode;
            }
        }
        finally
        {
            sw.Stop();
            summary.StatusCode = responseStatus;
            summary.DurationMs = sw.ElapsedMilliseconds;
            summary.Error ??= endpointError;
            summaryLogger.Log(summary);

            if (pipelineResponse is not null)
            {
                var upstreamBody = pipelineResponse.RawUpstreamRespBytesOrNull() ?? [];
                audit.RecordUpstreamResponse(
                    seq, traceId, pipelineResponse.Status,
                    pipelineResponse.Headers, upstreamBody, upstreamBody.Length,
                    error: endpointError);
            }
            audit.RecordInboundResponse(
                seq, traceId, responseStatus, responseHeaders,
                responseBody, responseBody.Length,
                events: capturedEvents, error: endpointError,
                durationMs: sw.ElapsedMilliseconds);
        }
    }

    private static void AuditUpstreamRequest(
        RequestAudit audit, int seq, string traceId,
        BridgeContext<MessagesRequest> bridgeCtx)
    {
        var body = bridgeCtx.Response.UpstreamWireBody ?? [];
        audit.RecordUpstreamRequest(
            seq, traceId, "POST", bridgeCtx.Target?.Endpoint ?? "unknown",
            bridgeCtx.Request.Headers, body, body.Length);
    }

    private static async Task HandleUnsupportedAsync(HttpContext context, string path)
    {
        var message = $"Unsupported Gemini API path '/gemini/{path}'.";
        await WriteErrorAsync(
            context, StatusCodes.Status404NotFound, "NOT_FOUND", message, context.RequestAborted);
    }

    internal static byte[] SerializeErrorBytes(int code, string status, string message) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new GeminiErrorResponse
            {
                Error = new GeminiError { Code = code, Status = status, Message = message },
            },
            JsonContext.Default.GeminiErrorResponse);

    internal static string SerializeError(int code, string status, string message) =>
        JsonSerializer.Serialize(
            new GeminiErrorResponse
            {
                Error = new GeminiError { Code = code, Status = status, Message = message },
            },
            JsonContext.Default.GeminiErrorResponse);

    internal static async Task<byte[]> WriteErrorAsync(
        HttpContext context, int code, string status, string message, CancellationToken ct)
    {
        var bytes = SerializeErrorBytes(code, status, message);
        context.Response.StatusCode = code;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, ct);
        return bytes;
    }

    private static async Task WriteSseDataAsync(
        HttpResponse response, string data, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes("data: " + data + "\n\n");
        await response.Body.WriteAsync(bytes, ct);
        await response.Body.FlushAsync(ct);
    }

    private static string StatusFor(int code) => code switch
    {
        400 => "INVALID_ARGUMENT",
        401 => "UNAUTHENTICATED",
        403 => "PERMISSION_DENIED",
        404 => "NOT_FOUND",
        429 => "RESOURCE_EXHAUSTED",
        504 => "DEADLINE_EXCEEDED",
        _ when code >= 500 => "INTERNAL",
        _ => "UNKNOWN",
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
}

internal sealed class GeminiEndpointTag;
