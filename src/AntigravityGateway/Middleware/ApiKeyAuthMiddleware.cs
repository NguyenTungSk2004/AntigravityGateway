using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Middleware;

public sealed class ApiKeyAuthMiddleware(RequestDelegate next, IOptions<AgyProxyOptions> options)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;

        // Public endpoints, API docs (Scalar/OpenAPI), built-in /chat UI, and CORS preflight
        if (HttpMethods.IsOptions(context.Request.Method) ||
            path == "/" ||
            path.Equals("/chat", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/chat.html", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/scalar-ai-widget.js", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/_generated/", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/health", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/openapi", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/scalar", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var configuredKeys = options.Value.ApiKeys;
        if (configuredKeys is null || configuredKeys.Count == 0)
        {
            await next(context);
            return;
        }

        var providedKey = ExtractApiKey(context.Request);
        if (string.IsNullOrEmpty(providedKey) || !IsKeyValid(providedKey, configuredKeys))
        {
            await WriteUnauthorizedAsync(context, path);
            return;
        }

        await next(context);
    }

    private static string? ExtractApiKey(HttpRequest request)
    {
        // 1. Google AI Studio SDK header
        if (request.Headers.TryGetValue("x-goog-api-key", out var googKey) && !string.IsNullOrWhiteSpace(googKey))
        {
            return googKey.ToString().Trim();
        }

        // 2. Google AI Studio REST query parameter (?key=...)
        if (request.Query.TryGetValue("key", out var queryKey) && !string.IsNullOrWhiteSpace(queryKey))
        {
            return queryKey.ToString().Trim();
        }

        // 3. OpenAI / standard Bearer header
        if (request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var raw = authHeader.ToString().Trim();
            if (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return raw["Bearer ".Length..].Trim();
            }
        }

        // 4. Generic X-API-Key header
        if (request.Headers.TryGetValue("X-API-Key", out var apiKey) && !string.IsNullOrWhiteSpace(apiKey))
        {
            return apiKey.ToString().Trim();
        }

        return null;
    }

    private static bool IsKeyValid(string providedKey, IReadOnlyList<string> configuredKeys)
    {
        var providedBytes = Encoding.UTF8.GetBytes(providedKey);
        foreach (var validKey in configuredKeys)
        {
            if (string.IsNullOrEmpty(validKey))
            {
                continue;
            }

            var validBytes = Encoding.UTF8.GetBytes(validKey);
            if (providedBytes.Length == validBytes.Length &&
                CryptographicOperations.FixedTimeEquals(providedBytes, validBytes))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task WriteUnauthorizedAsync(HttpContext context, string path)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "application/json; charset=utf-8";

        var isOpenAiRoute = path.StartsWith("/v1/chat", StringComparison.OrdinalIgnoreCase) ||
                            path.StartsWith("/v1beta/openai", StringComparison.OrdinalIgnoreCase);

        if (isOpenAiRoute)
        {
            var openAiErr = new
            {
                error = new
                {
                    message = "Invalid or missing API key.",
                    type = "invalid_request_error",
                    code = "invalid_api_key"
                }
            };
            await context.Response.WriteAsync(JsonSerializer.Serialize(openAiErr, JsonOptions));
            return;
        }

        var geminiErr = new GeminiErrorResponse(
            new GeminiErrorDetail(
                Code: 401,
                Message: "API key not valid. Pass a valid key via '?key=', 'x-goog-api-key', or 'Authorization: Bearer'.",
                Status: "UNAUTHENTICATED"));

        await context.Response.WriteAsync(JsonSerializer.Serialize(geminiErr, JsonOptions));
    }
}
