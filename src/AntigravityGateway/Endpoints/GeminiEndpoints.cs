using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using AntigravityGateway.Services;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Endpoints;

public static class GeminiEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void MapGeminiEndpoints(this WebApplication app)
    {
        app.MapGet("/v1beta/models", HandleListModelsGeminiAsync)
            .WithTags("Gemini API")
            .WithName("GeminiListModels")
            .WithSummary("List models")
            .Produces<GeminiModelListResponse>(StatusCodes.Status200OK);

        app.MapGet("/v1beta/models/{model}", HandleGetModelAsync)
            .WithTags("Gemini API")
            .WithName("GeminiGetModel")
            .WithSummary("Get model")
            .Produces<GeminiModelInfo>(StatusCodes.Status200OK)
            .Produces<GeminiErrorResponse>(StatusCodes.Status400BadRequest);

        app.MapPost("/v1beta/models/{*modelAction}", HandleModelActionAsync)
            .WithTags("Gemini API")
            .WithName("GeminiModelAction")
            .WithSummary("Generate content")
            .WithDescription("`modelAction`: `{model}:generateContent` · `{model}:streamGenerateContent?alt=sse` · `{model}:countTokens`")
            .Accepts<GeminiGenerateContentRequest>("application/json")
            .Produces<GeminiGenerateContentResponse>(StatusCodes.Status200OK)
            .Produces<GeminiErrorResponse>(StatusCodes.Status400BadRequest);

        // /v1 compatibility aliases (active at runtime, hidden from docs to avoid clutter)
        app.MapGet("/v1/models", HandleListModelsV1Async).ExcludeFromDescription();
        app.MapGet("/v1/models/{model}", HandleGetModelAsync).ExcludeFromDescription();
        app.MapPost("/v1/models/{*modelAction}", HandleModelActionAsync).ExcludeFromDescription();
    }

    private static async Task<IResult> HandleListModelsGeminiAsync(
        IAgyCliRunner runner,
        CancellationToken ct)
    {
        var models = await runner.ListModelsAsync(ct);
        return Results.Json(BuildGeminiModelList(models), JsonOptions);
    }

    private static async Task<IResult> HandleListModelsV1Async(
        HttpRequest request,
        IAgyCliRunner runner,
        CancellationToken ct)
    {
        var models = await runner.ListModelsAsync(ct);

        // Disambiguate OpenAI SDK calling GET /v1/models with Bearer auth vs Google AI Studio client
        var hasBearer = request.Headers.TryGetValue("Authorization", out var auth) &&
                        auth.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
        var hasGoogleAuth = request.Headers.ContainsKey("x-goog-api-key") || request.Query.ContainsKey("key");

        if (hasBearer && !hasGoogleAuth)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var openAiList = new OpenAiModelListResponse(
                Object: "list",
                Data: models.Select(m => new OpenAiModelItem(m.Id, "model", now, "google-antigravity")).ToList());
            return Results.Json(openAiList, JsonOptions);
        }

        return Results.Json(BuildGeminiModelList(models), JsonOptions);
    }

    private static async Task<IResult> HandleGetModelAsync(
        [Description("Tên model của agy (vd: gemini-4-hydrogen-medium)")] string model,
        IAgyCliRunner runner,
        IOptions<AgyProxyOptions> options,
        CancellationToken ct)
    {
        string normalized;
        try
        {
            normalized = options.Value.NormalizeModelName(model);
        }
        catch (ArgumentException ex)
        {
            return GeminiError(StatusCodes.Status400BadRequest, ex.Message, "INVALID_ARGUMENT");
        }

        var models = await runner.ListModelsAsync(ct);
        var match = models.FirstOrDefault(m => string.Equals(m.Id, normalized, StringComparison.OrdinalIgnoreCase));
        var descriptor = match ?? new AgyModelDescriptor(normalized, normalized);

        return Results.Json(ToGeminiModelInfo(descriptor), JsonOptions);
    }

    private static async Task HandleModelActionAsync(
        [Description("Định dạng {model}:{action}, vd: gemini-4-hydrogen-medium:generateContent")] string modelAction,
        HttpContext context,
        IAgyCliRunner runner,
        PromptBuilder promptBuilder,
        ConversationMatchStore matchStore,
        IOptions<AgyProxyOptions> options,
        CancellationToken ct)
    {
        EnsureRequestIdHeader(context);

        var decoded = Uri.UnescapeDataString(modelAction);
        var colonIdx = decoded.LastIndexOf(':');
        if (colonIdx <= 0 || colonIdx >= decoded.Length - 1)
        {
            await WriteGeminiErrorAsync(context, StatusCodes.Status400BadRequest,
                $"Expected '/models/{{model}}:{{action}}', got '{decoded}'.", "INVALID_ARGUMENT");
            return;
        }

        var rawModel = decoded[..colonIdx];
        var action = decoded[(colonIdx + 1)..];

        string model;
        try
        {
            model = options.Value.NormalizeModelName(rawModel);
        }
        catch (ArgumentException ex)
        {
            await WriteGeminiErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message, "INVALID_ARGUMENT");
            return;
        }

        switch (action)
        {
            case "generateContent":
                await HandleGenerateContentAsync(model, context, runner, promptBuilder, matchStore, options.Value, ct);
                break;

            case "streamGenerateContent":
                await HandleStreamGenerateContentAsync(model, context, runner, promptBuilder, matchStore, options.Value, ct);
                break;

            case "countTokens":
                await HandleCountTokensAsync(context, ct);
                break;

            default:
                await WriteGeminiErrorAsync(context, StatusCodes.Status404NotFound,
                    $"Unsupported model action ':{action}'.", "NOT_FOUND");
                break;
        }
    }

    private static async Task HandleGenerateContentAsync(
        string model,
        HttpContext context,
        IAgyCliRunner runner,
        PromptBuilder promptBuilder,
        ConversationMatchStore matchStore,
        AgyProxyOptions options,
        CancellationToken ct)
    {
        var req = await ReadJsonBodyAsync<GeminiGenerateContentRequest>(context, ct);
        if (req is null)
        {
            await WriteGeminiErrorAsync(context, StatusCodes.Status400BadRequest,
                "Invalid JSON request body.", "INVALID_ARGUMENT");
            return;
        }

        var fullPrompt = promptBuilder.BuildFromGeminiRequest(req, startIndex: 0);
        var fullImages = PromptBuilder.ExtractGeminiImages(req, startIndex: 0);
        if (string.IsNullOrWhiteSpace(fullPrompt) && fullImages.Count == 0)
        {
            await WriteGeminiErrorAsync(context, StatusCodes.Status400BadRequest,
                "Request must contain non-empty 'contents'.", "INVALID_ARGUMENT");
            return;
        }

        if (string.IsNullOrWhiteSpace(fullPrompt))
        {
            fullPrompt = "Describe the attached image(s).";
        }

        var (agyRequest, scopeHash, lastInputChainHash) = BuildGeminiAgyRequest(
            req, model, fullPrompt, fullImages, promptBuilder, matchStore, options);

        var result = await runner.RunAsync(agyRequest, ct);

        if (!result.IsSuccess)
        {
            var (code, status) = MapGeminiError(result.ErrorKind);
            if (result.RetryAfterSeconds is > 0 && code is StatusCodes.Status429TooManyRequests or StatusCodes.Status503ServiceUnavailable)
            {
                context.Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString();
            }

            await WriteGeminiErrorAsync(context, code, result.ErrorMessage ?? "agy CLI returned an error.", status);
            return;
        }

        if (req.GenerationConfig?.WantsJson() == true)
        {
            result = result with { ResponseText = JsonAnswer.Clean(result.ResponseText) };
        }

        if (scopeHash is not null && lastInputChainHash is not null && !string.IsNullOrWhiteSpace(result.ConversationId))
        {
            var finalChainHash = ConversationMatchStore.AppendGeminiModelHash(lastInputChainHash, result.ResponseText);
            matchStore.RecordTurn(scopeHash, finalChainHash, result.ConversationId);
            context.Response.Headers["X-Conversation-Id"] = result.ConversationId;
        }

        if (!string.IsNullOrWhiteSpace(result.WorkerId))
        {
            context.Response.Headers["X-Worker-Id"] = result.WorkerId;
        }

        var response = new GeminiGenerateContentResponse
        {
            Candidates =
            [
                new GeminiCandidate
                {
                    Index = 0,
                    FinishReason = "STOP",
                    Content = new GeminiContent
                    {
                        Role = "model",
                        Parts = [new GeminiPart { Text = result.ResponseText }]
                    }
                }
            ],
            UsageMetadata = ToUsageMetadata(result.Usage, fullPrompt, result.ResponseText),
            ModelVersion = model
        };

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(JsonSerializer.Serialize(response, JsonOptions), ct);
    }

    private static async Task HandleStreamGenerateContentAsync(
        string model,
        HttpContext context,
        IAgyCliRunner runner,
        PromptBuilder promptBuilder,
        ConversationMatchStore matchStore,
        AgyProxyOptions options,
        CancellationToken ct)
    {
        var req = await ReadJsonBodyAsync<GeminiGenerateContentRequest>(context, ct);
        if (req is null)
        {
            await WriteGeminiErrorAsync(context, StatusCodes.Status400BadRequest,
                "Invalid JSON request body.", "INVALID_ARGUMENT");
            return;
        }

        var fullPrompt = promptBuilder.BuildFromGeminiRequest(req, startIndex: 0);
        var fullImages = PromptBuilder.ExtractGeminiImages(req, startIndex: 0);
        if (string.IsNullOrWhiteSpace(fullPrompt) && fullImages.Count == 0)
        {
            await WriteGeminiErrorAsync(context, StatusCodes.Status400BadRequest,
                "Request must contain non-empty 'contents'.", "INVALID_ARGUMENT");
            return;
        }

        if (string.IsNullOrWhiteSpace(fullPrompt))
        {
            fullPrompt = "Describe the attached image(s).";
        }

        var alt = context.Request.Query["alt"].ToString();
        var isSse = string.Equals(alt, "sse", StringComparison.OrdinalIgnoreCase);
        var (agyRequest, scopeHash, lastInputChainHash) = BuildGeminiAgyRequest(
            req, model, fullPrompt, fullImages, promptBuilder, matchStore, options);

        if (isSse)
        {
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers.Connection = "keep-alive";
            context.Response.Headers["X-Accel-Buffering"] = "no";
        }
        else
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync("[\n", ct);
        }

        // A JSON answer is only usable once complete, and is cleaned before it is sent.
        var wantsJson = req.GenerationConfig?.WantsJson() == true;
        var accumulated = new StringBuilder();
        var emittedAnyChunk = false;
        AgyTokenUsage? finalUsage = null;
        string? resolvedConversationId = agyRequest.ConversationId;
        var streamSucceeded = false;

        await foreach (var evt in runner.StreamAsync(agyRequest, ct))
        {
            if (!string.IsNullOrEmpty(evt.ConversationId))
            {
                resolvedConversationId = evt.ConversationId;
            }

            if (evt.Usage is not null || evt.Type == AgyEventType.Result)
            {
                finalUsage = evt.Usage;
            }

            if (evt.Type == AgyEventType.TextDelta && !string.IsNullOrEmpty(evt.TextDelta))
            {
                streamSucceeded = true;
                accumulated.Append(evt.TextDelta);
                if (wantsJson)
                {
                    continue;
                }

                var chunk = new GeminiGenerateContentResponse
                {
                    Candidates =
                    [
                        new GeminiCandidate
                        {
                            Index = 0,
                            Content = new GeminiContent
                            {
                                Role = "model",
                                Parts = [new GeminiPart { Text = evt.TextDelta }]
                            }
                        }
                    ],
                    ModelVersion = model
                };

                await WriteStreamChunkAsync(context.Response, chunk, isSse, emittedAnyChunk, ct);
                emittedAnyChunk = true;
            }
            else if (evt.Type == AgyEventType.Result)
            {
                streamSucceeded = string.Equals(evt.Status, "SUCCESS", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(evt.Status);
                // If agy returned final response without prior deltas, emit it now
                var remainingText = (!emittedAnyChunk && !string.IsNullOrEmpty(evt.FullResponse))
                    ? evt.FullResponse
                    : string.Empty;

                if (wantsJson)
                {
                    remainingText = JsonAnswer.Clean(accumulated.Length > 0 ? accumulated.ToString() : evt.FullResponse ?? string.Empty);
                    accumulated.Clear();
                }

                if (!string.IsNullOrEmpty(remainingText))
                {
                    accumulated.Append(remainingText);
                }

                var finalChunk = new GeminiGenerateContentResponse
                {
                    Candidates =
                    [
                        new GeminiCandidate
                        {
                            Index = 0,
                            FinishReason = "STOP",
                            Content = new GeminiContent
                            {
                                Role = "model",
                                Parts = [new GeminiPart { Text = remainingText }]
                            }
                        }
                    ],
                    UsageMetadata = ToUsageMetadata(finalUsage, fullPrompt, accumulated.ToString()),
                    ModelVersion = model
                };

                await WriteStreamChunkAsync(context.Response, finalChunk, isSse, emittedAnyChunk, ct);
                emittedAnyChunk = true;
            }
            else if (evt.Type == AgyEventType.Error)
            {
                var (errCode, errStatus) = MapGeminiError(evt.ErrorKind);
                var errPayload = new GeminiErrorResponse(
                    new GeminiErrorDetail(errCode, evt.ErrorMessage ?? "agy CLI stream error.", errStatus));
                var errJson = JsonSerializer.Serialize(errPayload, JsonOptions);
                if (isSse)
                {
                    await context.Response.WriteAsync($"data: {errJson}\r\n\r\n", ct);
                }
                else
                {
                    if (emittedAnyChunk) await context.Response.WriteAsync(",\n", ct);
                    await context.Response.WriteAsync(errJson, ct);
                }
                await context.Response.Body.FlushAsync(ct);
                emittedAnyChunk = true;
            }
        }

        if (streamSucceeded && scopeHash is not null && lastInputChainHash is not null && !string.IsNullOrWhiteSpace(resolvedConversationId))
        {
            var finalChainHash = ConversationMatchStore.AppendGeminiModelHash(lastInputChainHash, accumulated.ToString());
            matchStore.RecordTurn(scopeHash, finalChainHash, resolvedConversationId);
        }

        if (!isSse)
        {
            await context.Response.WriteAsync("\n]", ct);
            await context.Response.Body.FlushAsync(ct);
        }
    }

    private static async Task HandleCountTokensAsync(HttpContext context, CancellationToken ct)
    {
        var req = await ReadJsonBodyAsync<GeminiCountTokensRequest>(context, ct);
        if (req is null)
        {
            await WriteGeminiErrorAsync(context, StatusCodes.Status400BadRequest,
                "Invalid JSON request body.", "INVALID_ARGUMENT");
            return;
        }

        var sb = new StringBuilder();
        var contents = req.Contents ?? req.GenerateContentRequest?.Contents ?? [];
        foreach (var content in contents)
        {
            sb.AppendLine(PromptBuilder.ExtractPartsText(content.Parts));
        }

        var sys = req.GenerateContentRequest?.SystemInstruction ?? req.GenerateContentRequest?.SystemInstructionSnake;
        if (sys is not null)
        {
            sb.AppendLine(PromptBuilder.ExtractPartsText(sys.Parts));
        }

        var response = new GeminiCountTokensResponse(PromptBuilder.EstimateTokens(sb.ToString()));
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(JsonSerializer.Serialize(response, JsonOptions), ct);
    }

    private static async Task WriteStreamChunkAsync(
        HttpResponse response,
        GeminiGenerateContentResponse chunk,
        bool isSse,
        bool emittedAnyChunk,
        CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(chunk, JsonOptions);
        if (isSse)
        {
            await response.WriteAsync($"data: {json}\r\n\r\n", ct);
        }
        else
        {
            if (emittedAnyChunk)
            {
                await response.WriteAsync(",\n", ct);
            }
            await response.WriteAsync(json, ct);
        }

        await response.Body.FlushAsync(ct);
    }

    private static GeminiUsageMetadata ToUsageMetadata(AgyTokenUsage? usage, string prompt, string output)
    {
        if (usage is not null && usage.TotalTokens > 0)
        {
            return new GeminiUsageMetadata
            {
                PromptTokenCount = usage.PromptTokens,
                CandidatesTokenCount = usage.OutputTokens,
                TotalTokenCount = usage.TotalTokens + usage.CacheReadTokens,
                ThoughtsTokenCount = usage.ThinkingTokens,
                CachedContentTokenCount = usage.CacheReadTokens
            };
        }

        var promptTokens = PromptBuilder.EstimateTokens(prompt);
        var outputTokens = PromptBuilder.EstimateTokens(output);
        return new GeminiUsageMetadata
        {
            PromptTokenCount = promptTokens,
            CandidatesTokenCount = outputTokens,
            TotalTokenCount = promptTokens + outputTokens
        };
    }

    private static (AgyRunRequest Request, string? ScopeHash, string? LastInputChainHash) BuildGeminiAgyRequest(
        GeminiGenerateContentRequest req,
        string model,
        string fullPrompt,
        List<ImageAttachment> fullImages,
        PromptBuilder promptBuilder,
        ConversationMatchStore matchStore,
        AgyProxyOptions options)
    {
        var schema = req.GenerationConfig?.GetSchema();
        var cliSchema = options.EnableJsonSchemaResponseFormat ? schema : null;
        var agent = options.SelectChatAgent(fullImages.Count > 0, cliSchema);
        var outputFormat = req.GenerationConfig?.WantsJson() == true ? schema ?? "json" : null;
        string? conversationId = null;
        var prompt = fullPrompt;
        var images = fullImages;
        string? scopeHash = null;
        string? lastInputChainHash = null;

        if (options.EnableAutoConversationDelta && req.Contents is { Count: > 0 })
        {
            var sysInstruction = req.SystemInstruction ?? req.SystemInstructionSnake;
            var sysText = PromptBuilder.ExtractPartsText(sysInstruction?.Parts);
            scopeHash = ConversationMatchStore.ComputeScopeHash(model, sysText, agent: agent, outputFormat: outputFormat);
            var chainHashes = ConversationMatchStore.ComputeGeminiChainHashes(req.Contents);
            lastInputChainHash = chainHashes[^1];

            var match = matchStore.FindLongestMatch(scopeHash, chainHashes);
            if (match is not null)
            {
                conversationId = match.ConversationId;
                var deltaPrompt = promptBuilder.BuildFromGeminiRequest(req, startIndex: match.MatchedMessageCount);
                prompt = string.IsNullOrWhiteSpace(deltaPrompt) ? fullPrompt : deltaPrompt;
                images = PromptBuilder.ExtractGeminiImages(req, startIndex: match.MatchedMessageCount);
            }
        }

        var agyRequest = new AgyRunRequest(
            Prompt: prompt,
            Model: model,
            ConversationId: conversationId,
            JsonSchema: cliSchema,
            Images: images,
            FallbackPrompt: conversationId is not null ? fullPrompt : null,
            FallbackImages: conversationId is not null ? fullImages : null,
            Agent: agent);

        return (agyRequest, scopeHash, lastInputChainHash);
    }

    private static (int Code, string Status) MapGeminiError(AgyErrorKind? kind) =>
        kind switch
        {
            AgyErrorKind.QuotaExceeded => (StatusCodes.Status429TooManyRequests, "RESOURCE_EXHAUSTED"),
            AgyErrorKind.TransportUnavailable => (StatusCodes.Status503ServiceUnavailable, "UNAVAILABLE"),
            AgyErrorKind.Timeout => (StatusCodes.Status504GatewayTimeout, "DEADLINE_EXCEEDED"),
            _ => (StatusCodes.Status502BadGateway, "INTERNAL")
        };

    private static void EnsureRequestIdHeader(HttpContext context)
    {
        if (!context.Response.Headers.ContainsKey("X-Request-Id"))
        {
            var incoming = context.Request.Headers["X-Request-Id"].FirstOrDefault();
            var requestId = !string.IsNullOrWhiteSpace(incoming)
                ? incoming.Trim()
                : $"req-{Guid.NewGuid():N}";
            context.Response.Headers["X-Request-Id"] = requestId;
        }
    }

    private static GeminiModelListResponse BuildGeminiModelList(IReadOnlyList<AgyModelDescriptor> models) =>
        new() { Models = models.Select(ToGeminiModelInfo).ToList() };

    private static GeminiModelInfo ToGeminiModelInfo(AgyModelDescriptor descriptor) =>
        new()
        {
            Name = $"models/{descriptor.Id}",
            BaseModelId = descriptor.Id,
            Version = "001",
            DisplayName = descriptor.DisplayName,
            Description = $"Antigravity CLI model ({descriptor.Id}) exposed via Google AI Studio Gemini API."
        };

    private static async Task<T?> ReadJsonBodyAsync<T>(HttpContext context, CancellationToken ct)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(context.Request.Body, JsonOptions, ct);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static IResult GeminiError(int code, string message, string status) =>
        Results.Json(new GeminiErrorResponse(new GeminiErrorDetail(code, message, status)), JsonOptions, statusCode: code);

    private static async Task WriteGeminiErrorAsync(HttpContext context, int code, string message, string status)
    {
        context.Response.StatusCode = code;
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = new GeminiErrorResponse(new GeminiErrorDetail(code, message, status));
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }
}
