using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using AntigravityGateway.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AntigravityGateway.Tests;

public sealed class ToolPromptTests
{
    private readonly PromptBuilder _builder = new(Microsoft.Extensions.Options.Options.Create(new AgyProxyOptions()));

    private static OpenAiChatCompletionRequest ToolLoopRequest(string toolChoice = "\"auto\"")
    {
        var json = """
            {
              "messages": [
                { "role": "system", "content": "SYSTEM-TEXT" },
                { "role": "user", "content": "Weather?" },
                { "role": "assistant", "content": null, "tool_calls": [
                  { "id": "call_1", "type": "function", "function": { "name": "get_weather", "arguments": "{\"city\":\"H\\u00e0 N\\u1ed9i\"}" } } ] },
                { "role": "tool", "tool_call_id": "call_1", "name": "get_weather", "content": "{\"text\":\"n\\u1eafng \\u6674\"}" }
              ],
              "tools": [ { "type": "function", "function": { "name": "get_weather", "description": "TOOL-DESCRIPTION", "parameters": { "type": "object" } } } ],
              "tool_choice": __CHOICE__
            }
            """.Replace("__CHOICE__", toolChoice);
        return JsonSerializer.Deserialize<OpenAiChatCompletionRequest>(json)!;
    }

    [Fact]
    public void DeltaTurn_SendsOneLineReminderInsteadOfSchemas()
    {
        var full = _builder.BuildFromOpenAiRequest(ToolLoopRequest());
        var delta = _builder.BuildFromOpenAiRequest(ToolLoopRequest(), startIndex: 2);

        Assert.Contains("[Available Client Tools]", full);
        Assert.Contains("TOOL-DESCRIPTION", full);

        Assert.DoesNotContain("TOOL-DESCRIPTION", delta);
        Assert.DoesNotContain("[Available Client Tools]", delta);
        Assert.DoesNotContain("SYSTEM-TEXT", delta);
        Assert.Single(delta.Split('\n'), line => line.Contains("[External Client Tools Protocol]"));
        Assert.Contains("<tool_call>", delta);
        Assert.Contains("ToolResult (id=call_1", delta);
    }

    [Fact]
    public void DeltaTurn_KeepsToolChoiceRequirement()
    {
        Assert.Contains("MUST call at least one", _builder.BuildFromOpenAiRequest(ToolLoopRequest("\"required\""), 2));
        Assert.Contains("MUST call the tool 'get_weather'", _builder.BuildFromOpenAiRequest(
            ToolLoopRequest("""{"type":"function","function":{"name":"get_weather"}}"""), 2));
        Assert.Contains("Do not call any client tool", _builder.BuildFromOpenAiRequest(ToolLoopRequest("\"none\""), 2));
    }

    [Fact]
    public void ToolCallsAndToolResults_AreNotUnicodeEscaped()
    {
        var prompt = _builder.BuildFromOpenAiRequest(ToolLoopRequest());

        Assert.Contains("Hà Nội", prompt);
        Assert.Contains("{\"text\":\"nắng 晴\"}", prompt);
        Assert.DoesNotContain("\\u", prompt);
    }

    [Fact]
    public void ToolResult_ThatIsNotJson_IsLeftUnchanged()
    {
        var req = ToolLoopRequest();
        req.Messages![^1].Content = JsonSerializer.SerializeToElement(@"path C:\users\u1 failed");

        Assert.Contains(@"path C:\users\u1 failed", _builder.BuildFromOpenAiRequest(req));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("a", 1)]
    [InlineData("Hello world!", 3)]
    [InlineData("你好世界", 4)]
    public void EstimateTokens_WeighsScripts(string text, int expected) =>
        Assert.Equal(expected, PromptBuilder.EstimateTokens(text));

    [Fact]
    public void EstimateTokens_VietnameseIsBetweenEnglishAndChinese()
    {
        const string text = "Hôm nay thời tiết ở Hà Nội rất đẹp";
        Assert.InRange(PromptBuilder.EstimateTokens(text), text.Length / 4 + 1, text.Length / 2);
    }

    [Fact]
    public void ScopeHash_ChangesWithToolList()
    {
        static OpenAiTool Tool(string name, string schema) =>
            new("function", new OpenAiToolFunction(name, "d", JsonDocument.Parse(schema).RootElement.Clone()));

        var none = ConversationMatchStore.ComputeScopeHash("m", "s");
        var a = ConversationMatchStore.ComputeScopeHash("m", "s", [Tool("a", "{}")]);

        Assert.Equal(none, ConversationMatchStore.ComputeScopeHash("m", "s", []));
        Assert.Equal(a, ConversationMatchStore.ComputeScopeHash("m", "s", [Tool("a", "{}")]));
        Assert.NotEqual(none, a);
        Assert.NotEqual(a, ConversationMatchStore.ComputeScopeHash("m", "s", [Tool("b", "{}")]));
        Assert.NotEqual(a, ConversationMatchStore.ComputeScopeHash("m", "s", [Tool("a", "{\"type\":\"object\"}")]));
    }
}

public sealed class ConversationUsageTrackerTests
{
    // Values measured on a real three-turn agy conversation (2026-12-25).
    private static readonly AgyTokenUsage Turn1 = new(12138, 21, 19, 0, 12159);
    private static readonly AgyTokenUsage Turn2 = new(14581, 35, 31, 9919, 14616);
    private static readonly AgyTokenUsage Turn3 = new(16847, 49, 43, 20232, 16896);

    [Fact]
    public void ResumedTurns_ReportOnlyTheirOwnUsage()
    {
        var tracker = new ConversationUsageTracker();

        Assert.Equal(Turn1, tracker.ToRequestUsage("acc1", null, "c", Turn1));
        Assert.Equal(new AgyTokenUsage(2443, 14, 12, 9919, 2457), tracker.ToRequestUsage("acc1", "c", "c", Turn2));
        Assert.Equal(new AgyTokenUsage(2266, 14, 12, 10313, 2280), tracker.ToRequestUsage("acc1", "c", "c", Turn3));
    }

    [Fact]
    public void UnknownPreviousTotal_ReturnsNull_ThenRecovers()
    {
        var tracker = new ConversationUsageTracker();

        Assert.Null(tracker.ToRequestUsage("acc1", "c", "c", Turn2));
        Assert.Equal(2266, tracker.ToRequestUsage("acc1", "c", "c", Turn3)!.InputTokens);
    }

    [Fact]
    public void NewConversationOnAnotherWorker_IsNotReducedByOldTotals()
    {
        var tracker = new ConversationUsageTracker();
        tracker.ToRequestUsage("acc1", null, "c", Turn2);

        Assert.Equal(Turn3, tracker.ToRequestUsage("acc2", null, "d", Turn3));
        Assert.Null(tracker.ToRequestUsage("acc2", "c", "c", Turn3));
    }

    [Fact]
    public void CounterReset_ReturnsCurrentUsage()
    {
        var tracker = new ConversationUsageTracker();
        tracker.ToRequestUsage("acc1", null, "c", Turn2);

        Assert.Equal(Turn1, tracker.ToRequestUsage("acc1", "c", "c", Turn1));
    }

    [Fact]
    public void Eviction_DropsOldestConversations()
    {
        var tracker = new ConversationUsageTracker(maxEntries: 10);
        for (var i = 0; i <= 10; i++)
        {
            tracker.ToRequestUsage("acc1", null, $"c{i}", Turn1);
        }

        Assert.Null(tracker.ToRequestUsage("acc1", "c0", "c0", Turn2));
        Assert.Equal(2443, tracker.ToRequestUsage("acc1", "c10", "c10", Turn2)!.InputTokens);
    }
}

public sealed class RunnerUsageAndTimeoutTests
{
    private sealed class ScriptedTransport(
        Func<AgyWorkerOptions, AgyRunRequest, CancellationToken, IAsyncEnumerable<AgyStreamEvent>> script) : IWorkerTransport
    {
        public List<(string WorkerId, AgyRunRequest Request)> Calls { get; } = [];

        public IAsyncEnumerable<AgyStreamEvent> StreamAsync(AgyWorkerOptions worker, AgyRunRequest request, int timeoutSeconds, CancellationToken ct)
        {
            Calls.Add((worker.Id, request));
            return script(worker, request, ct);
        }

        public Task<bool> CheckHealthAsync(AgyWorkerOptions worker, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<AgyModelDescriptor>> ListModelsAsync(AgyWorkerOptions worker, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AgyModelDescriptor>>([]);
        public Task<IReadOnlyList<AgyConversationSummary>> ListConversationsAsync(AgyWorkerOptions worker, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AgyConversationSummary>>([]);
        public Task<bool> DeleteConversationAsync(AgyWorkerOptions worker, string conversationId, CancellationToken ct) => Task.FromResult(true);
        public Task<GeneratedImageData?> GetGeneratedImageAsync(AgyWorkerOptions worker, string? responseText, string? conversationId, CancellationToken ct) =>
            Task.FromResult<GeneratedImageData?>(null);
    }

    private static (AgyCliRunner Runner, ScriptedTransport Transport) Create(
        Func<AgyWorkerOptions, AgyRunRequest, CancellationToken, IAsyncEnumerable<AgyStreamEvent>> script)
    {
        var opts = Microsoft.Extensions.Options.Options.Create(new AgyProxyOptions
        {
            Workers = [new() { Id = "acc1", BaseUrl = "http://a" }, new() { Id = "acc2", BaseUrl = "http://b" }]
        });
        var transport = new ScriptedTransport(script);
        var runner = new AgyCliRunner(
            opts,
            new WorkerPoolManager(opts),
            new LocalWorkerTransport(opts, NullLogger<LocalWorkerTransport>.Instance),
            transport,
            new ConversationHistoryStore(opts, NullLogger<ConversationHistoryStore>.Instance, enableDiskPersistence: false),
            NullLogger<AgyCliRunner>.Instance);
        return (runner, transport);
    }

    private static async IAsyncEnumerable<AgyStreamEvent> Reply(string conversationId, AgyTokenUsage usage)
    {
        await Task.Yield();
        yield return new AgyStreamEvent(AgyEventType.Result, conversationId, FullResponse: "ok", Status: "SUCCESS", Usage: usage);
    }

    private static async IAsyncEnumerable<AgyStreamEvent> Fail(string message)
    {
        await Task.Yield();
        yield return new AgyStreamEvent(AgyEventType.Error, ErrorMessage: message);
    }

    [Fact]
    public async Task ResumedConversation_ReturnsPerRequestUsage_AndWorkerTotalsAreNotInflated()
    {
        var (runner, _) = Create((_, req, _) => Reply("c1", req.ConversationId is null
            ? new AgyTokenUsage(100, 10, 0, 0, 110)
            : new AgyTokenUsage(130, 15, 0, 90, 145)));
        using var __ = runner;

        await runner.RunAsync(new AgyRunRequest("a", "m"), CancellationToken.None);
        var second = await runner.RunAsync(new AgyRunRequest("b", "m", ConversationId: "c1"), CancellationToken.None);

        Assert.Equal(new AgyTokenUsage(30, 5, 0, 90, 35), second.Usage);
        Assert.Equal(130, runner.GetWorkerStatuses().Single(s => s.Id == "acc1").Usage!.TotalInputTokens);
    }

    [Fact]
    public async Task Failover_ReportsFullUsageOfTheNewConversation()
    {
        var firstTurn = true;
        var (runner, transport) = Create((worker, _, _) =>
        {
            if (worker.Id == "acc2") return Reply("c2", new AgyTokenUsage(500, 20, 0, 0, 520));
            if (!firstTurn) return Fail("429 RESOURCE_EXHAUSTED");
            firstTurn = false;
            return Reply("c1", new AgyTokenUsage(400, 10, 0, 0, 410));
        });
        using var __ = runner;

        await runner.RunAsync(new AgyRunRequest("a", "m"), CancellationToken.None);
        var second = await runner.RunAsync(
            new AgyRunRequest("b", "m", ConversationId: "c1", FallbackPrompt: "full"), CancellationToken.None);

        Assert.Equal("acc2", second.WorkerId ?? transport.Calls[^1].WorkerId);
        Assert.Null(transport.Calls[^1].Request.ConversationId);
        Assert.Equal(500, second.Usage!.InputTokens);
    }

    // The cases run concurrently because each one waits for the runner's shortest timeout (5 s).
    [Fact]
    public Task Timeout_IsReportedAsTimeout_WithoutFailoverOrCooldown() => Task.WhenAll(
        AssertTimeoutAsync("throws"),
        AssertTimeoutAsync("reports-error"),
        AssertTimeoutAsync("ends-silently"));

    private static async Task AssertTimeoutAsync(string behaviour)
    {
        var (runner, transport) = Create((_, _, ct) => Hang(behaviour, ct));
        using var __ = runner;

        var result = await runner.RunAsync(new AgyRunRequest("a", "m", TimeoutSeconds: 5), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(AgyErrorKind.Timeout, result.ErrorKind);
        Assert.Single(transport.Calls);
        Assert.All(runner.GetWorkerStatuses(), s =>
        {
            Assert.Equal("healthy", s.Status);
            Assert.Equal(0, s.ActiveRequests);
        });
    }

    private static async IAsyncEnumerable<AgyStreamEvent> Hang(string behaviour, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new AgyStreamEvent(AgyEventType.TextDelta, "c1", TextDelta: "partial");
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) when (behaviour != "throws")
        {
        }

        if (behaviour == "reports-error")
        {
            // Same text HttpWorkerTransport produces when its token is canceled.
            yield return new AgyStreamEvent(AgyEventType.Error, ErrorMessage: "Worker HTTP error (acc1): stream timed out or was canceled.");
        }
    }

    [Fact]
    public async Task CallerCancellation_StillThrows()
    {
        var (runner, _) = Create((_, _, ct) => Hang("throws", ct));
        using var __ = runner;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(new AgyRunRequest("a", "m"), cts.Token));
    }

    [Fact]
    public void DefaultTimeout_SuitsLargeTranslationBatches() =>
        Assert.Equal(600, new AgyProxyOptions().RequestTimeoutSeconds);
}

public sealed class OpenAiRequestOptionTests
{
    private static object Request(bool stream = false, bool? store = null, object? responseFormat = null) => new
    {
        messages = new[] { new { role = "user", content = "Hello" } },
        stream,
        store,
        response_format = responseFormat
    };

    private static readonly object JsonSchemaFormat = new
    {
        type = "json_schema",
        json_schema = new { name = "n", schema = new { type = "object" } }
    };

    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1beta/models/gemini-4-hydrogen-medium:generateContent")]
    [InlineData("/api/chat")]
    public async Task Timeout_Returns504(string url)
    {
        using var factory = new TestProxyFactory();
        factory.FakeRunner.FailWith = AgyErrorKind.Timeout;
        using var client = factory.CreateClient();
        object body = url switch
        {
            "/api/chat" => new { message = "Hi" },
            "/v1/chat/completions" => Request(),
            _ => new { contents = new[] { new { role = "user", parts = new[] { new { text = "Hi" } } } } }
        };

        var res = await client.PostAsJsonAsync(url, body);

        Assert.Equal(HttpStatusCode.GatewayTimeout, res.StatusCode);
    }

    [Fact]
    public async Task StreamTimeout_EmitsErrorInsteadOfNormalStop()
    {
        using var factory = new TestProxyFactory();
        factory.FakeRunner.FailWith = AgyErrorKind.Timeout;
        using var client = factory.CreateClient();

        var sse = await (await client.PostAsJsonAsync("/v1/chat/completions", Request(stream: true))).Content.ReadAsStringAsync();

        Assert.Contains("\"code\":\"timeout\"", sse);
        Assert.DoesNotContain("\"finish_reason\":\"stop\"", sse);
        Assert.DoesNotContain("[DONE]", sse);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreFalse_DeletesConversationItCreated(bool stream)
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();

        (await client.PostAsJsonAsync("/v1/chat/completions", Request(stream, store: false))).EnsureSuccessStatusCode();

        Assert.Equal("conv-fake-001", await factory.FakeRunner.ConversationDeleted.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task StoreFalse_NeverResumesNorDeletesAnExistingConversation()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();
        var followUp = new[]
        {
            new { role = "user", content = "Hello" },
            new { role = "assistant", content = "Hello from agy!" },
            new { role = "user", content = "Next" }
        };

        // Stored by default: the follow-up resumes the conversation and nothing is deleted.
        await client.PostAsJsonAsync("/v1/chat/completions", Request());
        await client.PostAsJsonAsync("/v1/chat/completions", new { messages = followUp });
        Assert.Equal("conv-fake-001", factory.FakeRunner.RecordedRequests[^1].ConversationId);
        Assert.Empty(factory.FakeRunner.DeletedConversations);

        await client.PostAsJsonAsync("/v1/chat/completions", new { messages = followUp, store = false });
        Assert.Null(factory.FakeRunner.RecordedRequests[^1].ConversationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JsonSchema_IsForwardedOnlyWhenEnabled(bool enabled)
    {
        using var factory = new TestProxyFactory { ConfigureOptions = o => o.EnableJsonSchemaResponseFormat = enabled };
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync("/v1/chat/completions", Request(responseFormat: JsonSchemaFormat));

        Assert.Equal(enabled ? """{"type":"object"}""" : null, factory.FakeRunner.RecordedRequests[^1].JsonSchema);
    }

    [Fact]
    public async Task ChangedToolList_StartsNewConversation()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();
        static object[] Tools(string name) => [new { type = "function", function = new { name } }];
        var first = new[] { new { role = "user", content = "Hello" } };
        var followUp = new[]
        {
            new { role = "user", content = "Hello" },
            new { role = "assistant", content = "Hello from agy!" },
            new { role = "user", content = "Next" }
        };

        async Task<string?> SendFollowUp(object body)
        {
            await client.PostAsJsonAsync("/v1/chat/completions", body);
            return factory.FakeRunner.RecordedRequests[^1].ConversationId;
        }

        await client.PostAsJsonAsync("/v1/chat/completions", new { messages = first, tools = Tools("a") });

        Assert.Null(await SendFollowUp(new { messages = followUp, tools = Tools("b") }));
        Assert.Equal("conv-fake-001", await SendFollowUp(new { messages = followUp, tools = Tools("a") }));
        Assert.Equal("conv-fake-001", await SendFollowUp(new { messages = followUp, tools = Tools("a"), tool_choice = "none" }));
    }

    [Fact]
    public async Task LeanAgent_MatchesTheRequest_AndAnImageStartsANewConversation()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();
        async Task<AgyRunRequest> Send(object lastContent)
        {
            await client.PostAsJsonAsync("/v1/chat/completions", new
            {
                messages = new object[]
                {
                    new { role = "user", content = "Hello" },
                    new { role = "assistant", content = "Hello from agy!" },
                    new { role = "user", content = lastContent }
                }
            });
            return factory.FakeRunner.RecordedRequests[^1];
        }

        await client.PostAsJsonAsync("/v1/chat/completions", Request());
        Assert.Equal("gateway-chat", factory.FakeRunner.RecordedRequests[^1].Agent);

        var text = await Send("Next");
        Assert.Equal("gateway-chat", text.Agent);
        Assert.Equal("conv-fake-001", text.ConversationId);

        var image = await Send(new object[]
        {
            new { type = "text", text = "Next" },
            new { type = "image_url", image_url = new { url = "data:image/png;base64,iVBORw0KGgo=" } }
        });
        Assert.Equal("gateway-vision", image.Agent);
        Assert.Null(image.ConversationId);
    }

    [Fact]
    public async Task LeanAgent_CanBeDisabled()
    {
        using var factory = new TestProxyFactory { ConfigureOptions = o => o.UseLeanChatAgent = false };
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync("/v1/chat/completions", Request());

        Assert.Null(factory.FakeRunner.RecordedRequests[^1].Agent);
    }

    [Fact]
    public void LeanAgent_InstallWritesDiscoverableDefinition()
    {
        var workDir = Directory.CreateTempSubdirectory("lean-agent-").FullName;
        try
        {
            AgyWorkerAgent.LeanAgent.Install(workDir);
            AgyWorkerAgent.LeanAgent.Install(workDir);

            var files = Directory.GetFiles(Path.Combine(workDir, ".agents", "agents")).Select(Path.GetFileName).Order();
            Assert.Equal(["gateway-chat.md", "gateway-image.md", "gateway-vision.md"], files);
            var content = File.ReadAllText(Path.Combine(workDir, ".agents", "agents", "gateway-chat.md"));
            Assert.StartsWith("---\nname: gateway-chat\n", content);
            Assert.Contains("excludeDefaultComponents: true", content);
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void LeanAgent_CanBeInstalledByConcurrentRequests()
    {
        for (var round = 0; round < 20; round++)
        {
            var workDir = Directory.CreateTempSubdirectory("lean-agent-").FullName;
            try
            {
                Parallel.For(0, 16, _ => AgyWorkerAgent.LeanAgent.Install(workDir));
                Assert.Equal(3, Directory.GetFiles(Path.Combine(workDir, ".agents", "agents")).Length);
            }
            finally
            {
                Directory.Delete(workDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConversationStartedWithToolChoiceNone_IsNotResumedWithTools()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();
        object[] tools = [new { type = "function", function = new { name = "a" } }];

        await client.PostAsJsonAsync("/v1/chat/completions",
            new { messages = new[] { new { role = "user", content = "Hello" } }, tools, tool_choice = "none" });
        await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            messages = new[]
            {
                new { role = "user", content = "Hello" },
                new { role = "assistant", content = "Hello from agy!" },
                new { role = "user", content = "Next" }
            },
            tools
        });

        Assert.Null(factory.FakeRunner.RecordedRequests[^1].ConversationId);
    }
}
