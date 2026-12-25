using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using AntigravityGateway.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AntigravityGateway.Tests;

internal sealed class FakeAgyCliRunner : IAgyCliRunner
{
    public List<AgyRunRequest> RecordedRequests { get; } = [];
    public int ActiveRequests => 0;
    public List<string> DeletedConversations { get; } = [];
    public TaskCompletionSource<string> ConversationDeleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public AgyErrorKind? FailWith { get; set; }

    public async IAsyncEnumerable<AgyStreamEvent> StreamAsync(
        AgyRunRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        RecordedRequests.Add(request);
        var convId = request.ConversationId ?? "conv-fake-001";

        yield return new AgyStreamEvent(AgyEventType.Init, ConversationId: convId);
        await Task.Yield();
        yield return new AgyStreamEvent(AgyEventType.TextDelta, ConversationId: convId, TextDelta: "Hello ");
        await Task.Yield();
        if (FailWith is { } streamFailure)
        {
            yield return new AgyStreamEvent(AgyEventType.Error, ErrorMessage: "simulated failure", ErrorKind: streamFailure);
            yield break;
        }
        yield return new AgyStreamEvent(AgyEventType.TextDelta, ConversationId: convId, TextDelta: "from agy!");
        yield return new AgyStreamEvent(
            AgyEventType.Result,
            ConversationId: convId,
            FullResponse: "Hello from agy!",
            Status: "SUCCESS",
            Usage: new AgyTokenUsage(20, 5, 0, 0, 25));
    }

    public string? FixedResponseText { get; set; }

    public Task<AgyRunResult> RunAsync(AgyRunRequest request, CancellationToken ct)
    {
        RecordedRequests.Add(request);
        var convId = request.ConversationId ?? "conv-fake-001";
        if (FailWith is { } failure)
        {
            return Task.FromResult(new AgyRunResult(string.Empty, convId, "ERROR", null, "simulated failure", ErrorKind: failure));
        }

        return Task.FromResult(new AgyRunResult(
            ResponseText: FixedResponseText ?? "Hello from agy!",
            ConversationId: convId,
            Status: "SUCCESS",
            Usage: new AgyTokenUsage(20, 5, 0, 0, 25)));
    }

    public Task<IReadOnlyList<AgyModelDescriptor>> ListModelsAsync(CancellationToken ct)
    {
        IReadOnlyList<AgyModelDescriptor> models =
        [
            new("gemini-4-hydrogen-medium", "Gemini 4 Hydrogen (Medium)"),
            new("gemini-4-neon-high", "Gemini 4 Neon (High)")
        ];
        return Task.FromResult(models);
    }

    public Task<IReadOnlyList<AgyConversationSummary>> ListConversationsAsync(int limit, CancellationToken ct)
    {
        IReadOnlyList<AgyConversationSummary> items =
        [
            new("conv-fake-001", "1.2 MB", "2026-12-18 14:15", "idle", "Sample Antigravity Chat")
        ];
        return Task.FromResult(items);
    }

    public Task<bool> DeleteConversationAsync(string conversationId, CancellationToken ct)
    {
        DeletedConversations.Add(conversationId);
        ConversationDeleted.TrySetResult(conversationId);
        return Task.FromResult(conversationId == "conv-fake-001");
    }

    public Task<bool> CheckHealthAsync(CancellationToken ct) => Task.FromResult(true);

    public async Task<GeneratedImageData?> GetGeneratedImageAsync(
        string? responseText,
        string? conversationId,
        string? workerId,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(responseText) && File.Exists(responseText))
        {
            var bytes = await File.ReadAllBytesAsync(responseText, ct);
            return new GeneratedImageData(bytes, Path.GetExtension(responseText));
        }

        return null;
    }
}

internal sealed class TestProxyFactory : WebApplicationFactory<Program>
{
    private readonly string[] _apiKeys;
    public FakeAgyCliRunner FakeRunner { get; } = new();
    public Action<AgyProxyOptions>? ConfigureOptions { get; init; }

    public TestProxyFactory(params string[] apiKeys)
    {
        _apiKeys = apiKeys;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IAgyCliRunner>();
            services.AddSingleton<IAgyCliRunner>(FakeRunner);
            services.PostConfigure<AgyProxyOptions>(opts =>
            {
                opts.ApiKeys = _apiKeys.ToList();
                ConfigureOptions?.Invoke(opts);
            });
        });
    }
}

public sealed class GeminiEndpointsTests
{
    [Fact]
    public async Task ListModels_V1Beta_ReturnsGoogleFormat()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();

        var res = await client.GetAsync("/v1beta/models");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var body = await res.Content.ReadFromJsonAsync<GeminiModelListResponse>();
        Assert.NotNull(body);
        Assert.Contains(body.Models, m => m.Name == "models/gemini-4-hydrogen-medium");
        Assert.Contains("generateContent", body.Models[0].SupportedGenerationMethods);
    }

    [Fact]
    public async Task GenerateContent_MatchesGoogleAiStudioSchema_AndPassesModelDirectly()
    {
        using var factory = new TestProxyFactory("secret-123");
        using var client = factory.CreateClient();

        var payload = new
        {
            contents = new[]
            {
                new { role = "user", parts = new[] { new { text = "Say hi" } } }
            }
        };

        // Missing key -> 401 Google error
        var unauth = await client.PostAsJsonAsync("/v1beta/models/gemini-4-neon-high:generateContent", payload);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Valid ?key= query param -> 200
        var ok = await client.PostAsJsonAsync("/v1beta/models/gemini-4-neon-high:generateContent?key=secret-123", payload);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var body = await ok.Content.ReadFromJsonAsync<GeminiGenerateContentResponse>();
        Assert.NotNull(body);
        Assert.Equal("gemini-4-neon-high", body.ModelVersion);
        Assert.Equal("STOP", body.Candidates[0].FinishReason);
        Assert.Equal("Hello from agy!", body.Candidates[0].Content.Parts![0].Text);
        Assert.Equal(25, body.UsageMetadata!.TotalTokenCount);
        Assert.Equal("gemini-4-neon-high", factory.FakeRunner.RecordedRequests.Last().Model);
    }

    [Fact]
    public async Task StreamGenerateContent_WithAltSse_StreamsSseChunks()
    {
        using var factory = new TestProxyFactory("secret-123");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("x-goog-api-key", "secret-123");

        var payload = new
        {
            contents = new[] { new { role = "user", parts = new[] { new { text = "Stream please" } } } }
        };

        var res = await client.PostAsJsonAsync("/v1beta/models/gemini-4-hydrogen-medium:streamGenerateContent?alt=sse", payload);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);

        var text = await res.Content.ReadAsStringAsync();
        Assert.Contains("data: ", text);
        Assert.Contains("Hello ", text);
        Assert.Contains("from agy!", text);
        Assert.Contains("\"finishReason\":\"STOP\"", text);
    }

    [Fact]
    public async Task StreamGenerateContent_WithoutAltSse_StreamsValidJsonArray()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();

        var payload = new
        {
            contents = new[] { new { role = "user", parts = new[] { new { text = "Array stream" } } } }
        };

        var res = await client.PostAsJsonAsync("/v1beta/models/gemini-4-hydrogen-medium:streamGenerateContent", payload);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var raw = await res.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.True(doc.RootElement.GetArrayLength() >= 2);
    }

    [Fact]
    public async Task CountTokens_ReturnsEstimatedTokenCount()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();

        var payload = new
        {
            contents = new[] { new { role = "user", parts = new[] { new { text = "Hello world from Gemini API" } } } }
        };

        var res = await client.PostAsJsonAsync("/v1beta/models/gemini-4-hydrogen-medium:countTokens", payload);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var body = await res.Content.ReadFromJsonAsync<GeminiCountTokensResponse>();
        Assert.NotNull(body);
        Assert.True(body.TotalTokens > 0);
    }
}

public sealed class OpenAiAndNativeEndpointsTests
{
    [Fact]
    public async Task OpenAiChatCompletions_NonStreamAndStream_Work()
    {
        using var factory = new TestProxyFactory("my-key");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "my-key");

        // Non-stream
        var req = new
        {
            model = "gemini-4-hydrogen-medium",
            messages = new[] { new { role = "user", content = "Hello" } },
            stream = false
        };

        var res = await client.PostAsJsonAsync("/v1/chat/completions", req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<OpenAiChatCompletionResponse>();
        Assert.NotNull(body);
        Assert.Equal("Hello from agy!", body.Choices[0].Message.Content);

        // Stream on Google AI Studio OpenAI path
        var streamReq = new
        {
            model = "gemini-4-hydrogen-medium",
            messages = new[] { new { role = "user", content = "Hello" } },
            stream = true
        };
        var streamRes = await client.PostAsJsonAsync("/v1beta/openai/chat/completions", streamReq);
        Assert.Equal(HttpStatusCode.OK, streamRes.StatusCode);
        var sse = await streamRes.Content.ReadAsStringAsync();
        Assert.Contains("data: [DONE]", sse);
        Assert.Contains("Hello ", sse);
    }

    [Fact]
    public async Task NativeSessions_ReusesAgyConversationIdAcrossTurns()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();

        var createRes = await client.PostAsJsonAsync("/api/sessions", new { model = "gemini-4-hydrogen-medium", title = "Test" });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var created = await createRes.Content.ReadFromJsonAsync<ChatSession>();
        Assert.NotNull(created);

        // Turn 1
        var turn1 = await client.PostAsJsonAsync($"/api/sessions/{created.SessionId}/chat", new { message = "Turn 1" });
        Assert.Equal(HttpStatusCode.OK, turn1.StatusCode);
        var turn1Body = await turn1.Content.ReadFromJsonAsync<SessionChatResponse>();
        Assert.Equal("conv-fake-001", turn1Body!.ConversationId);

        // Turn 2 should pass ConversationId back to agy CLI
        var turn2 = await client.PostAsJsonAsync($"/api/sessions/{created.SessionId}/chat", new { message = "Turn 2" });
        Assert.Equal(HttpStatusCode.OK, turn2.StatusCode);
        Assert.Equal("conv-fake-001", factory.FakeRunner.RecordedRequests.Last().ConversationId);
    }

    [Fact]
    public async Task OpenApiSpecAndScalarUi_ArePubliclyAccessibleEvenWhenAuthEnabled()
    {
        using var factory = new TestProxyFactory("secret-key");
        using var client = factory.CreateClient();

        var openApiRes = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApiRes.StatusCode);
        var openApiJson = await openApiRes.Content.ReadAsStringAsync();
        Assert.Contains("AntigravityGateway", openApiJson);
        Assert.Contains("/v1beta/models", openApiJson);
        Assert.Contains("GoogleApiKeyHeader", openApiJson);

        var scalarRes = await client.GetAsync("/scalar/v1");
        Assert.Equal(HttpStatusCode.OK, scalarRes.StatusCode);
        var scalarHtml = await scalarRes.Content.ReadAsStringAsync();
        Assert.Contains("scalar", scalarHtml, StringComparison.OrdinalIgnoreCase);

        var chatRes = await client.GetAsync("/chat");
        Assert.Equal(HttpStatusCode.OK, chatRes.StatusCode);
        var chatHtml = await chatRes.Content.ReadAsStringAsync();
        Assert.Contains("AntigravityGateway", chatHtml);
        Assert.Contains("historySidebar", chatHtml);
    }

    [Fact]
    public async Task AgyConversationsAndGeminiInlineImages_Work()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();

        // List Antigravity conversations
        var listRes = await client.GetAsync("/api/agy/conversations");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        var listJson = await listRes.Content.ReadAsStringAsync();
        Assert.Contains("conv-fake-001", listJson);

        // Send Gemini generateContent with inlineData image
        var payload = new
        {
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new object[]
                    {
                        new { text = "What is in this image?" },
                        new { inlineData = new { mimeType = "image/png", data = "iVBORw0KGgo=" } }
                    }
                }
            }
        };

        var genRes = await client.PostAsJsonAsync("/v1beta/models/gemini-4-hydrogen-medium:generateContent", payload);
        Assert.Equal(HttpStatusCode.OK, genRes.StatusCode);
        var recorded = factory.FakeRunner.RecordedRequests.Last();
        Assert.NotNull(recorded.Images);
        Assert.Single(recorded.Images);
        Assert.Equal("image/png", recorded.Images[0].MimeType);

        // Send OpenAI Vision image_url (used by VS Code extensions like Cline/Continue)
        var openAiVision = new
        {
            model = "gemini-4-hydrogen-medium",
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = "Describe this screenshot" },
                        new { type = "image_url", image_url = new { url = "data:image/jpeg;base64,/9j/4AAQ" } }
                    }
                }
            }
        };
        var oaiRes = await client.PostAsJsonAsync("/v1/chat/completions", openAiVision);
        Assert.Equal(HttpStatusCode.OK, oaiRes.StatusCode);
        var oaiRecorded = factory.FakeRunner.RecordedRequests.Last();
        Assert.NotNull(oaiRecorded.Images);
        Assert.Single(oaiRecorded.Images);
        Assert.Equal("image/jpeg", oaiRecorded.Images[0].MimeType);
    }

    [Fact]
    public async Task OpenAiImageGenerations_ReturnsBase64Json()
    {
        var tempPng = Path.Combine(Path.GetTempPath(), $"agy_test_{Guid.NewGuid():N}.png");
        var fakeBytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        await File.WriteAllBytesAsync(tempPng, fakeBytes);

        try
        {
            using var factory = new TestProxyFactory();
            factory.FakeRunner.FixedResponseText = tempPng;
            using var client = factory.CreateClient();

            var res = await client.PostAsJsonAsync("/v1/images/generations", new
            {
                prompt = "A minimalist blue circle",
                response_format = "b64_json"
            });

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadFromJsonAsync<OpenAiImageGenerationResponse>();
            Assert.NotNull(body);
            Assert.Single(body.Data);
            Assert.Equal(Convert.ToBase64String(fakeBytes), body.Data[0].B64Json);
            Assert.Equal("A minimalist blue circle", body.Data[0].RevisedPrompt);
        }
        finally
        {
            if (File.Exists(tempPng)) File.Delete(tempPng);
        }
    }
}
