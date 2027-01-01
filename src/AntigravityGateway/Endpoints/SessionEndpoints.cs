using System.ComponentModel;
using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using AntigravityGateway.Services;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Endpoints;

public static class SessionEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static void MapSessionEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api").WithTags("Sessions");

        group.MapPost("/sessions", (
            CreateSessionRequest? req,
            SessionStore store,
            IOptions<AgyProxyOptions> options) =>
        {
            string model;
            try
            {
                model = options.Value.NormalizeModelName(req?.Model);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var session = store.Create(model, req?.Title, req?.SystemInstruction);
            return Results.Created($"/api/sessions/{session.SessionId}", session);
        })
        .WithName("CreateSession")
        .WithSummary("Create session")
        .Produces<ChatSession>(StatusCodes.Status201Created);

        group.MapGet("/sessions", (SessionStore store) =>
            Results.Json(new { sessions = store.List() }, JsonOptions))
        .WithName("ListSessions")
        .WithSummary("List sessions");

        group.MapGet("/sessions/{sessionId}", (
            [Description("ID phiên hội thoại tạo từ POST /api/sessions")] string sessionId,
            SessionStore store) =>
        {
            var session = store.Get(sessionId);
            return session is null
                ? Results.NotFound(new { error = $"Session '{sessionId}' not found." })
                : Results.Json(session, JsonOptions);
        })
        .WithName("GetSession")
        .WithSummary("Get session")
        .Produces<ChatSession>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapDelete("/sessions/{sessionId}", (
            [Description("ID phiên hội thoại cần xóa")] string sessionId,
            SessionStore store) =>
            store.Delete(sessionId)
                ? Results.NoContent()
                : Results.NotFound(new { error = $"Session '{sessionId}' not found." }))
        .WithName("DeleteSession")
        .WithSummary("Delete session")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/sessions/{sessionId}/chat", async (
            [Description("ID phiên hội thoại")] string sessionId,
            SessionChatRequest req,
            HttpContext context,
            SessionStore store,
            IAgyCliRunner runner,
            PromptBuilder promptBuilder,
            IOptions<AgyProxyOptions> options,
            CancellationToken ct) =>
        {
            var session = store.Get(sessionId);
            if (session is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = $"Session '{sessionId}' not found." }, ct);
                return;
            }

            if (string.IsNullOrWhiteSpace(req.Message))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = "'message' is required." }, ct);
                return;
            }

            var model = string.IsNullOrWhiteSpace(req.Model)
                ? session.Model
                : options.Value.NormalizeModelName(req.Model);

            var isNew = string.IsNullOrWhiteSpace(session.AgyConversationId);
            var prompt = promptBuilder.BuildForNativeMessage(
                req.Message,
                req.SystemInstruction ?? session.SystemInstruction,
                isNewConversation: isNew);

            var runReq = new AgyRunRequest(prompt, model, ConversationId: session.AgyConversationId,
                Agent: isNew ? options.Value.SelectChatAgent(hasImages: false) : null);

            if (!req.Stream)
            {
                var result = await runner.RunAsync(runReq, ct);
                if (!result.IsSuccess)
                {
                    context.Response.StatusCode = result.ErrorKind == AgyErrorKind.Timeout
                        ? StatusCodes.Status504GatewayTimeout
                        : StatusCodes.Status502BadGateway;
                    await context.Response.WriteAsJsonAsync(new { error = result.ErrorMessage ?? "agy CLI error." }, ct);
                    return;
                }

                store.UpdateAfterTurn(sessionId, result.ConversationId, result.WorkerId);
                await context.Response.WriteAsJsonAsync(new SessionChatResponse(
                    result.ResponseText, model, sessionId, result.ConversationId, result.Usage), ct);
                return;
            }

            await StreamSessionResponseAsync(context, runner, runReq, model, sessionId, store, ct);
        })
        .WithName("ChatInSession")
        .WithSummary("Send message")
        .Produces<SessionChatResponse>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/chat", async (
            SessionChatRequest req,
            HttpContext context,
            IAgyCliRunner runner,
            PromptBuilder promptBuilder,
            IOptions<AgyProxyOptions> options,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Message))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = "'message' is required." }, ct);
                return;
            }

            var model = options.Value.NormalizeModelName(req.Model);
            var isNew = string.IsNullOrWhiteSpace(req.ConversationId);
            var prompt = promptBuilder.BuildForNativeMessage(req.Message, req.SystemInstruction, isNewConversation: isNew);
            var images = req.Images?
                .Where(i => !string.IsNullOrWhiteSpace(i.Data))
                .Select(i => new ImageAttachment(i.ResolvedMimeType, i.Data!.Trim()))
                .ToList();
            var hasImages = images is { Count: > 0 };
            // A resumed conversation keeps its agent, but one started without images cannot open them.
            var runReq = new AgyRunRequest(prompt, model, ConversationId: req.ConversationId, Images: images,
                Agent: isNew || hasImages ? options.Value.SelectChatAgent(hasImages) : null);

            if (!req.Stream)
            {
                var result = await runner.RunAsync(runReq, ct);
                if (!result.IsSuccess)
                {
                    context.Response.StatusCode = result.ErrorKind == AgyErrorKind.Timeout
                        ? StatusCodes.Status504GatewayTimeout
                        : StatusCodes.Status502BadGateway;
                    await context.Response.WriteAsJsonAsync(new { error = result.ErrorMessage ?? "agy CLI error." }, ct);
                    return;
                }

                await context.Response.WriteAsJsonAsync(new SessionChatResponse(
                    result.ResponseText, model, null, result.ConversationId, result.Usage), ct);
                return;
            }

            await StreamSessionResponseAsync(context, runner, runReq, model, null, null, ct);
        })
        .WithName("OneShotChat")
        .WithSummary("Quick chat")
        .Produces<SessionChatResponse>(StatusCodes.Status200OK);

        group.MapGet("/agy/conversations", async (
            [Description("Số lượng phiên tối đa trả về (mặc định 50, nhập 0 để lấy tất cả)")] int? limit,
            IAgyCliRunner runner,
            CancellationToken ct) =>
        {
            var items = await runner.ListConversationsAsync(limit ?? 50, ct);
            return Results.Json(new { conversations = items }, JsonOptions);
        })
        .WithName("ListAgyConversations")
        .WithSummary("List conversations");

        group.MapDelete("/agy/conversations/{conversationId}", async (
            [Description("ID hội thoại của agy CLI cần xóa")] string conversationId,
            IAgyCliRunner runner,
            CancellationToken ct) =>
        {
            var deleted = await runner.DeleteConversationAsync(conversationId, ct);
            return deleted ? Results.NoContent() : Results.NotFound(new { error = $"Conversation '{conversationId}' not found." });
        })
        .WithName("DeleteAgyConversation")
        .WithSummary("Delete conversation");
    }

    private static async Task StreamSessionResponseAsync(
        HttpContext context,
        IAgyCliRunner runner,
        AgyRunRequest runReq,
        string model,
        string? sessionId,
        SessionStore? store,
        CancellationToken ct)
    {
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.Connection = "keep-alive";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        string? conversationId = runReq.ConversationId;
        string? workerId = null;

        await foreach (var evt in runner.StreamAsync(runReq, ct))
        {
            if (!string.IsNullOrEmpty(evt.ConversationId))
            {
                conversationId = evt.ConversationId;
            }
            if (!string.IsNullOrEmpty(evt.WorkerId))
            {
                workerId = evt.WorkerId;
            }

            switch (evt.Type)
            {
                case AgyEventType.Init:
                    await WriteEventAsync(context.Response, "init", new { sessionId, conversationId, model, workerId }, ct);
                    break;
                case AgyEventType.TextDelta when !string.IsNullOrEmpty(evt.TextDelta):
                    await WriteEventAsync(context.Response, "delta", new { text = evt.TextDelta }, ct);
                    break;
                case AgyEventType.Result:
                    if (sessionId is not null && store is not null)
                    {
                        store.UpdateAfterTurn(sessionId, conversationId, workerId);
                    }
                    await WriteEventAsync(context.Response, "done", new
                    {
                        sessionId,
                        conversationId,
                        status = evt.Status,
                        usage = evt.Usage
                    }, ct);
                    break;
                case AgyEventType.Error:
                    await WriteEventAsync(context.Response, "error", new { message = evt.ErrorMessage }, ct);
                    break;
            }
        }
    }

    private static async Task WriteEventAsync(HttpResponse response, string eventName, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        await response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}
