using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using AntigravityGateway.Services;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Endpoints;

public static partial class OpenAiEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void MapOpenAiEndpoints(this WebApplication app)
    {
        app.MapGet("/v1beta/openai/models", HandleListModelsAsync)
            .WithTags("OpenAI API")
            .WithName("OpenAiListModels")
            .WithSummary("List models")
            .Produces<OpenAiModelListResponse>(StatusCodes.Status200OK);

        app.MapPost("/v1/chat/completions", HandleChatCompletionsAsync)
            .WithTags("OpenAI API")
            .WithName("OpenAiChatCompletions")
            .WithSummary("Create chat completion")
            .WithDescription("Supports `stream: false` (JSON) and `stream: true` (SSE).")
            .Accepts<OpenAiChatCompletionRequest>("application/json")
            .Produces<OpenAiChatCompletionResponse>(StatusCodes.Status200OK);

        app.MapPost("/v1/images/generations", HandleImageGenerationsAsync)
            .WithTags("OpenAI API")
            .WithName("OpenAiCreateImage")
            .WithSummary("Create image")
            .WithDescription("Chuẩn OpenAI Image Generation API (`b64_json` hoặc `url`), dùng tool `generate_image` của `agy`.")
            .Accepts<OpenAiImageGenerationRequest>("application/json")
            .Produces<OpenAiImageGenerationResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest);

        // Google AI Studio OpenAI compatibility aliases
        app.MapPost("/v1beta/openai/chat/completions", HandleChatCompletionsAsync)
            .ExcludeFromDescription();
        app.MapPost("/v1beta/openai/images/generations", HandleImageGenerationsAsync)
            .ExcludeFromDescription();
    }

    private static async Task<IResult> HandleListModelsAsync(
        IAgyCliRunner runner,
        CancellationToken ct)
    {
        var models = await runner.ListModelsAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var response = new OpenAiModelListResponse(
            Object: "list",
            Data: models.Select(m => new OpenAiModelItem(m.Id, "model", now, "google-antigravity")).ToList());

        return Results.Json(response, JsonOptions);
    }

    private static async Task HandleChatCompletionsAsync(
        HttpContext context,
        IAgyCliRunner runner,
        PromptBuilder promptBuilder,
        ConversationMatchStore matchStore,
        IOptions<AgyProxyOptions> options,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        EnsureRequestIdHeader(context);

        OpenAiChatCompletionRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<OpenAiChatCompletionRequest>(
                context.Request.Body, JsonOptions, ct);
        }
        catch (JsonException)
        {
            await WriteOpenAiErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid JSON request body.");
            return;
        }

        if (req is null || req.Messages is null || req.Messages.Count == 0)
        {
            await WriteOpenAiErrorAsync(context, StatusCodes.Status400BadRequest, "'messages' must be a non-empty array.");
            return;
        }

        string model;
        try
        {
            model = options.Value.NormalizeModelName(req.Model);
        }
        catch (ArgumentException ex)
        {
            await WriteOpenAiErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message);
            return;
        }

        var fullPrompt = promptBuilder.BuildFromOpenAiRequest(req, startIndex: 0);
        var fullImages = req.Messages.SelectMany(m => m.ExtractImages()).ToList();

        var jsonSchema = options.Value.EnableJsonSchemaResponseFormat ? req.GetResponseJsonSchema() : null;
        var agent = options.Value.SelectChatAgent(fullImages.Count > 0, jsonSchema);
        var wantsJson = req.WantsJson();
        var outputFormat = wantsJson ? req.GetResponseJsonSchema() ?? "json" : null;

        string? conversationId = null;
        var prompt = fullPrompt;
        var images = fullImages;
        string? scopeHash = null;
        string? lastInputChainHash = null;

        // store: false is a single-use request. It never resumes nor registers a conversation, so the one it creates
        // belongs to it alone and can be deleted afterwards.
        var isSingleUse = req.Store == false;

        if (options.Value.EnableAutoConversationDelta && !isSingleUse)
        {
            var systemParts = req.Messages
                .Where(m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(m.Role, "developer", StringComparison.OrdinalIgnoreCase))
                .Select(m => m.GetTextContent())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
            var nonSystem = req.Messages
                .Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(m.Role, "developer", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (nonSystem.Count > 0)
            {
                var systemText = string.Join("\n", systemParts);
                var chainHashes = ConversationMatchStore.ComputeOpenAiChainHashes(nonSystem);
                lastInputChainHash = chainHashes[^1];

                scopeHash = ConversationMatchStore.ComputeScopeHash(model, systemText, req.Tools, agent, outputFormat);
                var match = matchStore.FindLongestMatch(scopeHash, chainHashes);
                if (match is null && !PromptBuilder.HasActiveTools(req))
                {
                    // tool_choice "none" may continue a conversation that knows the tools, but a conversation
                    // started this way never received the schemas, so register it as one without tools.
                    scopeHash = ConversationMatchStore.ComputeScopeHash(model, systemText, agent: agent, outputFormat: outputFormat);
                    match = matchStore.FindLongestMatch(scopeHash, chainHashes);
                }

                if (match is not null)
                {
                    conversationId = match.ConversationId;
                    prompt = promptBuilder.BuildFromOpenAiRequest(req, startIndex: match.MatchedMessageCount);
                    images = nonSystem.Skip(match.MatchedMessageCount).SelectMany(m => m.ExtractImages()).ToList();
                }
            }
        }

        var agyRequest = new AgyRunRequest(
            Prompt: prompt,
            Model: model,
            ConversationId: conversationId,
            JsonSchema: jsonSchema,
            Images: images,
            FallbackPrompt: conversationId is not null ? fullPrompt : null,
            FallbackImages: conversationId is not null ? fullImages : null,
            Agent: agent);

        using var singleUseCleanup = new SingleUseConversationCleanup(
            runner, loggerFactory.CreateLogger(nameof(SingleUseConversationCleanup)), isSingleUse);

        var completionId = $"chatcmpl-{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var allowedToolNames = req.Tools?
            .Select(t => t.Function?.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToList();
        var hasTools = allowedToolNames is { Count: > 0 };

        if (!req.Stream)
        {
            var result = await runner.RunAsync(agyRequest, ct);
            singleUseCleanup.CreatedConversationId = result.ConversationId;
            if (!result.IsSuccess)
            {
                await WriteOpenAiUpstreamErrorAsync(
                    context,
                    result.ErrorKind,
                    result.RetryAfterSeconds,
                    result.ErrorMessage ?? "agy CLI returned an error.");
                return;
            }

            // A tool call is not the answer yet, so only plain answers are reduced to JSON.
            var hasToolCalls = hasTools && OpenAiToolCallParser.Parse(result.ResponseText, allowedToolNames).ToolCalls.Count > 0;
            if (wantsJson && !hasToolCalls)
            {
                result = result with { ResponseText = JsonAnswer.Clean(result.ResponseText) };
            }

            var promptTokens = result.Usage?.PromptTokens > 0
                ? result.Usage.PromptTokens
                : PromptBuilder.EstimateTokens(fullPrompt);
            var completionTokens = result.Usage?.OutputTokens > 0
                ? result.Usage.OutputTokens
                : PromptBuilder.EstimateTokens(result.ResponseText);
            var promptDetails = result.Usage?.CacheReadTokens > 0
                ? new OpenAiPromptTokensDetails(result.Usage.CacheReadTokens)
                : null;

            var responseMessage = new OpenAiResponseMessage("assistant", result.ResponseText);
            var finishReason = "stop";
            string? recordedAssistantText = result.ResponseText;
            List<OpenAiToolCall>? recordedToolCalls = null;

            if (hasTools)
            {
                var parsed = OpenAiToolCallParser.Parse(result.ResponseText, allowedToolNames);
                if (parsed.ToolCalls.Count > 0)
                {
                    recordedAssistantText = string.IsNullOrWhiteSpace(parsed.CleanContent) ? null : parsed.CleanContent;
                    recordedToolCalls = parsed.ToolCalls;
                    responseMessage = new OpenAiResponseMessage(
                        "assistant",
                        recordedAssistantText,
                        parsed.ToolCalls);
                    finishReason = "tool_calls";
                }
            }

            if (scopeHash is not null && lastInputChainHash is not null && !string.IsNullOrWhiteSpace(result.ConversationId))
            {
                var finalChainHash = ConversationMatchStore.AppendOpenAiAssistantHash(
                    lastInputChainHash, recordedAssistantText, recordedToolCalls);
                matchStore.RecordTurn(scopeHash, finalChainHash, result.ConversationId);
                context.Response.Headers["X-Conversation-Id"] = result.ConversationId;
            }

            if (!string.IsNullOrWhiteSpace(result.WorkerId))
            {
                context.Response.Headers["X-Worker-Id"] = result.WorkerId;
            }

            var response = new OpenAiChatCompletionResponse(
                Id: completionId,
                Object: "chat.completion",
                Created: created,
                Model: model,
                Choices:
                [
                    new OpenAiChoice(
                        Index: 0,
                        Message: responseMessage,
                        FinishReason: finishReason)
                ],
                Usage: new OpenAiUsage(promptTokens, completionTokens, promptTokens + completionTokens, promptDetails));

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(JsonSerializer.Serialize(response, JsonOptions), ct);
            return;
        }

        // SSE Streaming mode
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.Connection = "keep-alive";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        var roleChunk = new OpenAiChatCompletionChunk(
            completionId, "chat.completion.chunk", created, model,
            [new OpenAiChunkChoice(0, new OpenAiDelta(Role: "assistant"), null)]);
        await WriteSseAsync(context.Response, JsonSerializer.Serialize(roleChunk, JsonOptions), ct);

        // Tool calls and JSON answers are only usable once complete.
        if (hasTools || wantsJson)
        {
            var fullBuffer = new StringBuilder();
            string? resolvedConversationId = conversationId;
            var streamSucceeded = false;

            await foreach (var evt in runner.StreamAsync(agyRequest, ct))
            {
                if (!string.IsNullOrEmpty(evt.ConversationId))
                {
                    resolvedConversationId = evt.ConversationId;
                    singleUseCleanup.CreatedConversationId = evt.ConversationId;
                }

                if (evt.Type == AgyEventType.Error)
                {
                    await WriteOpenAiStreamErrorAsync(context.Response, evt, ct);
                    return;
                }

                if (evt.Type == AgyEventType.TextDelta && !string.IsNullOrEmpty(evt.TextDelta))
                {
                    streamSucceeded = true;
                    fullBuffer.Append(evt.TextDelta);
                }
                else if (evt.Type == AgyEventType.Result)
                {
                    streamSucceeded = string.Equals(evt.Status, "SUCCESS", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(evt.Status);
                    if (fullBuffer.Length == 0 && !string.IsNullOrEmpty(evt.FullResponse))
                    {
                        fullBuffer.Append(evt.FullResponse);
                    }
                }
            }

            var parsed = OpenAiToolCallParser.Parse(fullBuffer.ToString(), allowedToolNames);
            if (wantsJson && parsed.ToolCalls.Count == 0)
            {
                var answer = JsonAnswer.Clean(fullBuffer.ToString());
                fullBuffer.Clear().Append(answer);
                parsed = parsed with { CleanContent = answer };
            }

            if (!string.IsNullOrWhiteSpace(parsed.CleanContent))
            {
                var textChunk = new OpenAiChatCompletionChunk(
                    completionId, "chat.completion.chunk", created, model,
                    [new OpenAiChunkChoice(0, new OpenAiDelta(Content: parsed.CleanContent), null)]);
                await WriteSseAsync(context.Response, JsonSerializer.Serialize(textChunk, JsonOptions), ct);
            }

            if (streamSucceeded && scopeHash is not null && lastInputChainHash is not null && !string.IsNullOrWhiteSpace(resolvedConversationId))
            {
                var recordedContent = parsed.ToolCalls.Count > 0 && string.IsNullOrWhiteSpace(parsed.CleanContent)
                    ? null
                    : (parsed.ToolCalls.Count > 0 ? parsed.CleanContent : fullBuffer.ToString());
                var finalChainHash = ConversationMatchStore.AppendOpenAiAssistantHash(
                    lastInputChainHash, recordedContent, parsed.ToolCalls.Count > 0 ? parsed.ToolCalls : null);
                matchStore.RecordTurn(scopeHash, finalChainHash, resolvedConversationId);
            }

            if (parsed.ToolCalls.Count > 0)
            {
                var indexedCalls = parsed.ToolCalls.Select((call, idx) => call with { Index = idx }).ToList();
                var toolChunk = new OpenAiChatCompletionChunk(
                    completionId, "chat.completion.chunk", created, model,
                    [new OpenAiChunkChoice(0, new OpenAiDelta(ToolCalls: indexedCalls), null)]);
                await WriteSseAsync(context.Response, JsonSerializer.Serialize(toolChunk, JsonOptions), ct);

                var toolStopChunk = new OpenAiChatCompletionChunk(
                    completionId, "chat.completion.chunk", created, model,
                    [new OpenAiChunkChoice(0, new OpenAiDelta(), "tool_calls")]);
                await WriteSseAsync(context.Response, JsonSerializer.Serialize(toolStopChunk, JsonOptions), ct);
                await WriteSseAsync(context.Response, "[DONE]", ct);
                return;
            }

            var doneChunk = new OpenAiChatCompletionChunk(
                completionId, "chat.completion.chunk", created, model,
                [new OpenAiChunkChoice(0, new OpenAiDelta(), "stop")]);
            await WriteSseAsync(context.Response, JsonSerializer.Serialize(doneChunk, JsonOptions), ct);
            await WriteSseAsync(context.Response, "[DONE]", ct);
            return;
        }

        var emittedAnyText = false;
        var streamedBuffer = new StringBuilder();
        string? streamedConversationId = conversationId;
        var streamedSucceeded = false;

        await foreach (var evt in runner.StreamAsync(agyRequest, ct))
        {
            if (!string.IsNullOrEmpty(evt.ConversationId))
            {
                streamedConversationId = evt.ConversationId;
                singleUseCleanup.CreatedConversationId = evt.ConversationId;
            }

            if (evt.Type == AgyEventType.Error)
            {
                await WriteOpenAiStreamErrorAsync(context.Response, evt, ct);
                return;
            }

            if (evt.Type == AgyEventType.TextDelta && !string.IsNullOrEmpty(evt.TextDelta))
            {
                emittedAnyText = true;
                streamedSucceeded = true;
                streamedBuffer.Append(evt.TextDelta);
                var deltaChunk = new OpenAiChatCompletionChunk(
                    completionId, "chat.completion.chunk", created, model,
                    [new OpenAiChunkChoice(0, new OpenAiDelta(Content: evt.TextDelta), null)]);
                await WriteSseAsync(context.Response, JsonSerializer.Serialize(deltaChunk, JsonOptions), ct);
            }
            else if (evt.Type == AgyEventType.Result)
            {
                streamedSucceeded = string.Equals(evt.Status, "SUCCESS", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(evt.Status);
                if (!emittedAnyText && !string.IsNullOrEmpty(evt.FullResponse))
                {
                    streamedBuffer.Append(evt.FullResponse);
                    var fallbackChunk = new OpenAiChatCompletionChunk(
                        completionId, "chat.completion.chunk", created, model,
                        [new OpenAiChunkChoice(0, new OpenAiDelta(Content: evt.FullResponse), null)]);
                    await WriteSseAsync(context.Response, JsonSerializer.Serialize(fallbackChunk, JsonOptions), ct);
                }
            }
        }

        if (streamedSucceeded && scopeHash is not null && lastInputChainHash is not null && !string.IsNullOrWhiteSpace(streamedConversationId))
        {
            var finalChainHash = ConversationMatchStore.AppendOpenAiAssistantHash(lastInputChainHash, streamedBuffer.ToString());
            matchStore.RecordTurn(scopeHash, finalChainHash, streamedConversationId);
        }

        var stopChunk = new OpenAiChatCompletionChunk(
            completionId, "chat.completion.chunk", created, model,
            [new OpenAiChunkChoice(0, new OpenAiDelta(), "stop")]);
        await WriteSseAsync(context.Response, JsonSerializer.Serialize(stopChunk, JsonOptions), ct);
        await WriteSseAsync(context.Response, "[DONE]", ct);
    }

    private static async Task HandleImageGenerationsAsync(
        HttpContext context,
        IAgyCliRunner runner,
        IOptions<AgyProxyOptions> options,
        IWebHostEnvironment env,
        CancellationToken ct)
    {
        OpenAiImageGenerationRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<OpenAiImageGenerationRequest>(
                context.Request.Body, JsonOptions, ct);
        }
        catch (JsonException)
        {
            await WriteOpenAiErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid JSON request body.");
            return;
        }

        if (req is null || string.IsNullOrWhiteSpace(req.Prompt))
        {
            await WriteOpenAiErrorAsync(context, StatusCodes.Status400BadRequest, "'prompt' is required.");
            return;
        }

        string model;
        try
        {
            model = options.Value.NormalizeModelName(req.Model);
        }
        catch (ArgumentException ex)
        {
            await WriteOpenAiErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message);
            return;
        }

        var count = Math.Clamp(req.N ?? 1, 1, 4);
        var returnUrl = string.Equals(req.ResponseFormat, "url", StringComparison.OrdinalIgnoreCase);
        var sizeHint = string.IsNullOrWhiteSpace(req.Size) ? "" : $" Target size/aspect ratio: {req.Size.Trim()}.";
        var qualityHint = string.IsNullOrWhiteSpace(req.Quality) ? "" : $" Quality: {req.Quality.Trim()}.";

        // Collect optional reference images for image-to-image editing
        var referenceImages = new List<ImageAttachment>();
        if (req.Images is { Count: > 0 })
        {
            foreach (var img in req.Images)
            {
                if (!string.IsNullOrWhiteSpace(img.Data))
                {
                    referenceImages.Add(new ImageAttachment(img.ResolvedMimeType, img.Data.Trim()));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(req.SourceImageUrl))
        {
            var localRef = await LoadGeneratedReferenceImageAsync(req.SourceImageUrl, env, ct);
            if (localRef is not null)
            {
                referenceImages.Add(localRef);
            }
        }

        var isEditMode = referenceImages.Count > 0;
        var dataItems = new List<OpenAiImageData>(count);
        string? lastWorkerId = null;
        for (var i = 0; i < count; i++)
        {
            var agyPrompt = isEditMode
                ? $"Use the generate_image tool to EDIT the attached reference image(s) according to this instruction: {req.Prompt.Trim()}.{sizeHint}{qualityHint}\n" +
                  "Pass the attached reference image file path(s) into the image editing/generation tool so the original subject and composition are preserved while applying the requested changes.\n" +
                  "Reply ONLY with the exact saved output image file path."
                : $"Use the generate_image tool to generate an image matching this prompt: {req.Prompt.Trim()}.{sizeHint}{qualityHint}\n" +
                  "Reply ONLY with the exact saved image file path.";

            var result = await runner.RunAsync(
                new AgyRunRequest(
                    agyPrompt,
                    model,
                    TimeoutSeconds: Math.Max(options.Value.RequestTimeoutSeconds, 180),
                    Images: isEditMode ? referenceImages : null,
                    Agent: options.Value.UseLeanChatAgent ? AgyWorkerAgent.LeanAgent.Image : null),
                ct);
            if (!result.IsSuccess)
            {
                await WriteOpenAiErrorAsync(context,
                    result.ErrorKind == AgyErrorKind.Timeout ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway,
                    result.ErrorMessage ?? "agy CLI image generation failed.");
                return;
            }

            lastWorkerId = result.WorkerId ?? lastWorkerId;

            var imageData = await runner.GetGeneratedImageAsync(result.ResponseText, result.ConversationId, result.WorkerId, ct);
            if (imageData is null)
            {
                await WriteOpenAiErrorAsync(context, StatusCodes.Status502BadGateway,
                    "agy CLI did not return a valid generated image file.");
                return;
            }

            var bytes = imageData.Bytes;
            if (returnUrl)
            {
                var genDir = GetGeneratedImagesDirectory();
                Directory.CreateDirectory(genDir);

                var ext = string.IsNullOrWhiteSpace(imageData.FileExtension) ? ".png" : imageData.FileExtension;
                var fileName = $"{Guid.NewGuid():N}{ext}";
                await File.WriteAllBytesAsync(Path.Combine(genDir, fileName), bytes, ct);

                var baseUrl = $"{context.Request.Scheme}://{context.Request.Host}";
                dataItems.Add(new OpenAiImageData(Url: $"{baseUrl}/_generated/{fileName}", RevisedPrompt: req.Prompt.Trim()));
            }
            else
            {
                dataItems.Add(new OpenAiImageData(B64Json: Convert.ToBase64String(bytes), RevisedPrompt: req.Prompt.Trim()));
            }
        }

        var response = new OpenAiImageGenerationResponse(
            Created: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Data: dataItems);

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";
        if (!string.IsNullOrWhiteSpace(lastWorkerId))
        {
            context.Response.Headers["X-Agy-Worker"] = lastWorkerId;
        }
        await context.Response.WriteAsync(JsonSerializer.Serialize(response, JsonOptions), ct);
    }

    internal static string GetGeneratedImagesDirectory() =>
        Path.Combine(Path.GetTempPath(), "AntigravityGateway", "generated");

    private static async Task<ImageAttachment?> LoadGeneratedReferenceImageAsync(
        string sourceImageUrl,
        IWebHostEnvironment env,
        CancellationToken ct)
    {
        var pathPart = sourceImageUrl.Trim();
        if (Uri.TryCreate(pathPart, UriKind.Absolute, out var uri))
        {
            pathPart = uri.AbsolutePath;
        }

        const string prefix = "/_generated/";
        if (!pathPart.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var fileName = Path.GetFileName(pathPart[prefix.Length..]);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        // Check new temp generated folder first, fallback to legacy wwwroot/_generated
        var genDir = Path.GetFullPath(GetGeneratedImagesDirectory());
        var fullPath = Path.GetFullPath(Path.Combine(genDir, fileName));
        if (!fullPath.StartsWith(genDir, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
        {
            var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
            var legacyDir = Path.GetFullPath(Path.Combine(webRoot, "_generated"));
            var legacyPath = Path.GetFullPath(Path.Combine(legacyDir, fileName));
            if (!legacyPath.StartsWith(legacyDir, StringComparison.OrdinalIgnoreCase) || !File.Exists(legacyPath))
            {
                return null;
            }
            fullPath = legacyPath;
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, ct);
        var mime = Path.GetExtension(fullPath).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "image/png"
        };

        return new ImageAttachment(mime, Convert.ToBase64String(bytes));
    }

    private static async Task WriteSseAsync(HttpResponse response, string data, CancellationToken ct)
    {
        await response.WriteAsync($"data: {data}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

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

    private static (int StatusCode, string Type, string Code) MapOpenAiError(AgyErrorKind? errorKind) =>
        errorKind switch
        {
            AgyErrorKind.QuotaExceeded => (StatusCodes.Status429TooManyRequests, "rate_limit_error", "rate_limit_exceeded"),
            AgyErrorKind.TransportUnavailable => (StatusCodes.Status503ServiceUnavailable, "server_error", "service_unavailable"),
            AgyErrorKind.Timeout => (StatusCodes.Status504GatewayTimeout, "server_error", "timeout"),
            _ => (StatusCodes.Status502BadGateway, "server_error", "upstream_error")
        };

    /// <summary>
    /// Reports a failure after the SSE response has started (its 200 status is already sent), so a truncated
    /// answer is not mistaken for a complete one.
    /// </summary>
    private static Task WriteOpenAiStreamErrorAsync(HttpResponse response, AgyStreamEvent evt, CancellationToken ct)
    {
        var (_, type, code) = MapOpenAiError(evt.ErrorKind);
        var payload = new { error = new { message = evt.ErrorMessage ?? "agy CLI stream error.", type, code } };
        return WriteSseAsync(response, JsonSerializer.Serialize(payload, JsonOptions), ct);
    }

    private static Task WriteOpenAiUpstreamErrorAsync(
        HttpContext context,
        AgyErrorKind? errorKind,
        int? retryAfterSeconds,
        string message)
    {
        var (statusCode, type, code) = MapOpenAiError(errorKind);

        if (retryAfterSeconds is > 0 && statusCode is StatusCodes.Status429TooManyRequests or StatusCodes.Status503ServiceUnavailable)
        {
            context.Response.Headers.RetryAfter = retryAfterSeconds.Value.ToString();
        }

        return WriteOpenAiErrorAsync(context, statusCode, message, type, code);
    }

    private static async Task WriteOpenAiErrorAsync(
        HttpContext context,
        int statusCode,
        string message,
        string? type = null,
        string? code = null)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            error = new
            {
                message,
                type = type ?? (statusCode >= 500 ? "server_error" : "invalid_request_error"),
                code
            }
        };
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }
}
