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
        IOptions<AgyProxyOptions> options,
        CancellationToken ct)
    {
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

        var prompt = promptBuilder.BuildFromOpenAiRequest(req);
        var images = req.Messages.SelectMany(m => m.ExtractImages()).ToList();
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
            var result = await runner.RunAsync(new AgyRunRequest(prompt, model, Images: images), ct);
            if (!result.IsSuccess)
            {
                await WriteOpenAiErrorAsync(context, StatusCodes.Status502BadGateway,
                    result.ErrorMessage ?? "agy CLI returned an error.");
                return;
            }

            var promptTokens = result.Usage?.InputTokens > 0
                ? result.Usage.InputTokens
                : PromptBuilder.EstimateTokens(prompt);
            var completionTokens = result.Usage?.OutputTokens > 0
                ? result.Usage.OutputTokens
                : PromptBuilder.EstimateTokens(result.ResponseText);

            var responseMessage = new OpenAiResponseMessage("assistant", result.ResponseText);
            var finishReason = "stop";
            if (hasTools)
            {
                var parsed = OpenAiToolCallParser.Parse(result.ResponseText, allowedToolNames);
                if (parsed.ToolCalls.Count > 0)
                {
                    responseMessage = new OpenAiResponseMessage(
                        "assistant",
                        string.IsNullOrWhiteSpace(parsed.CleanContent) ? null : parsed.CleanContent,
                        parsed.ToolCalls);
                    finishReason = "tool_calls";
                }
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
                Usage: new OpenAiUsage(promptTokens, completionTokens, promptTokens + completionTokens));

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

        if (hasTools)
        {
            var fullBuffer = new StringBuilder();
            await foreach (var evt in runner.StreamAsync(new AgyRunRequest(prompt, model, Images: images), ct))
            {
                if (evt.Type == AgyEventType.TextDelta && !string.IsNullOrEmpty(evt.TextDelta))
                {
                    fullBuffer.Append(evt.TextDelta);
                }
                else if (evt.Type == AgyEventType.Result && fullBuffer.Length == 0 && !string.IsNullOrEmpty(evt.FullResponse))
                {
                    fullBuffer.Append(evt.FullResponse);
                }
            }

            var parsed = OpenAiToolCallParser.Parse(fullBuffer.ToString(), allowedToolNames);
            if (!string.IsNullOrWhiteSpace(parsed.CleanContent))
            {
                var textChunk = new OpenAiChatCompletionChunk(
                    completionId, "chat.completion.chunk", created, model,
                    [new OpenAiChunkChoice(0, new OpenAiDelta(Content: parsed.CleanContent), null)]);
                await WriteSseAsync(context.Response, JsonSerializer.Serialize(textChunk, JsonOptions), ct);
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
        await foreach (var evt in runner.StreamAsync(new AgyRunRequest(prompt, model, Images: images), ct))
        {
            if (evt.Type == AgyEventType.TextDelta && !string.IsNullOrEmpty(evt.TextDelta))
            {
                emittedAnyText = true;
                var deltaChunk = new OpenAiChatCompletionChunk(
                    completionId, "chat.completion.chunk", created, model,
                    [new OpenAiChunkChoice(0, new OpenAiDelta(Content: evt.TextDelta), null)]);
                await WriteSseAsync(context.Response, JsonSerializer.Serialize(deltaChunk, JsonOptions), ct);
            }
            else if (evt.Type == AgyEventType.Result && !emittedAnyText && !string.IsNullOrEmpty(evt.FullResponse))
            {
                var fallbackChunk = new OpenAiChatCompletionChunk(
                    completionId, "chat.completion.chunk", created, model,
                    [new OpenAiChunkChoice(0, new OpenAiDelta(Content: evt.FullResponse), null)]);
                await WriteSseAsync(context.Response, JsonSerializer.Serialize(fallbackChunk, JsonOptions), ct);
            }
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
                ? $"Use the generate_image tool (or image-generator subagent) to EDIT the attached reference image(s) according to this instruction: {req.Prompt.Trim()}.{sizeHint}{qualityHint}\n" +
                  "Pass the attached reference image file path(s) into the image editing/generation tool so the original subject and composition are preserved while applying the requested changes.\n" +
                  "Reply ONLY with the exact saved output image file path."
                : $"Use the generate_image tool (or image-generator subagent) to generate an image matching this prompt: {req.Prompt.Trim()}.{sizeHint}{qualityHint}\n" +
                  "Reply ONLY with the exact saved image file path.";

            var result = await runner.RunAsync(
                new AgyRunRequest(
                    agyPrompt,
                    model,
                    TimeoutSeconds: Math.Max(options.Value.RequestTimeoutSeconds, 180),
                    Images: isEditMode ? referenceImages : null),
                ct);
            if (!result.IsSuccess)
            {
                await WriteOpenAiErrorAsync(context, StatusCodes.Status502BadGateway,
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

    private static async Task WriteOpenAiErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            error = new
            {
                message,
                type = statusCode >= 500 ? "server_error" : "invalid_request_error"
            }
        };
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }
}
