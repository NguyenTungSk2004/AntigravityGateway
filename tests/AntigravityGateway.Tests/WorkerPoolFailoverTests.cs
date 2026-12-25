using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using AntigravityGateway.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AntigravityGateway.Tests;

public sealed class WorkerPoolFailoverTests
{
    private sealed class FakeWorkerTransport : IWorkerTransport
    {
        public List<(string WorkerId, AgyRunRequest Request)> Calls { get; } = [];
        public Func<AgyWorkerOptions, AgyRunRequest, IEnumerable<AgyStreamEvent>>? StreamHandler { get; set; }
        public Func<AgyWorkerOptions, bool>? HealthHandler { get; set; }

        public async IAsyncEnumerable<AgyStreamEvent> StreamAsync(
            AgyWorkerOptions worker,
            AgyRunRequest request,
            int timeoutSeconds,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Calls.Add((worker.Id, request));
            var events = StreamHandler?.Invoke(worker, request) ?? [];
            foreach (var evt in events)
            {
                await Task.Yield();
                yield return evt with { WorkerId = worker.Id };
            }
        }

        public Task<bool> CheckHealthAsync(AgyWorkerOptions worker, CancellationToken ct) =>
            Task.FromResult(HealthHandler?.Invoke(worker) ?? true);

        public Task<IReadOnlyList<AgyModelDescriptor>> ListModelsAsync(AgyWorkerOptions worker, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AgyModelDescriptor>>([new("gemini-4-hydrogen-medium", "Hydrogen")]);

        public Task<IReadOnlyList<AgyConversationSummary>> ListConversationsAsync(AgyWorkerOptions worker, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AgyConversationSummary>>([new($"conv-{worker.Id}", "1 KB", "2026-12-18 15:00", "idle", "Chat", worker.Id)]);

        public Task<bool> DeleteConversationAsync(AgyWorkerOptions worker, string conversationId, CancellationToken ct) =>
            Task.FromResult(conversationId == $"conv-{worker.Id}");

        public Task<GeneratedImageData?> GetGeneratedImageAsync(
            AgyWorkerOptions worker,
            string? responseText,
            string? conversationId,
            CancellationToken ct) =>
            Task.FromResult<GeneratedImageData?>(null);
    }

    private static (AgyCliRunner Runner, WorkerPoolManager Pool, FakeWorkerTransport Transport) CreatePoolRunner(
        bool fallbackOnPinnedQuota = false,
        int workerCount = 2)
    {
        var workers = Enumerable.Range(1, workerCount)
            .Select(i => new AgyWorkerOptions
            {
                Id = $"acc{i}",
                BaseUrl = $"http://127.0.0.1:{5100 + i}",
                MaxConcurrentRequests = 2,
                Enabled = true
            })
            .ToList();

        var opts = Microsoft.Extensions.Options.Options.Create(new AgyProxyOptions
        {
            Workers = workers,
            QuotaCooldownSeconds = 120,
            ErrorCooldownSeconds = 30,
            MaxFailoverAttempts = 3,
            FallbackOnPinnedWorkerQuota = fallbackOnPinnedQuota
        });

        var pool = new WorkerPoolManager(opts);
        var history = new ConversationHistoryStore(opts, NullLogger<ConversationHistoryStore>.Instance, enableDiskPersistence: false);
        var localTransport = new LocalWorkerTransport(opts, NullLogger<LocalWorkerTransport>.Instance);
        var fakeTransport = new FakeWorkerTransport();
        var runner = new AgyCliRunner(opts, pool, localTransport, fakeTransport, history, NullLogger<AgyCliRunner>.Instance);
        return (runner, pool, fakeTransport);
    }

    [Fact]
    public async Task StreamAsync_FailsOverBeforeFirstTextDelta_AndDiscardsStaleInit()
    {
        var (runner, pool, transport) = CreatePoolRunner();
        using var _ = runner;
        using var __ = pool;

        string? firstTriedWorker = null;
        transport.StreamHandler = (worker, _) =>
        {
            firstTriedWorker ??= worker.Id;
            if (worker.Id == firstTriedWorker)
            {
                return
                [
                    new AgyStreamEvent(AgyEventType.Init, ConversationId: "conv-stale-w1"),
                    new AgyStreamEvent(AgyEventType.Error, ErrorMessage: "429 RESOURCE_EXHAUSTED: quota exceeded")
                ];
            }

            return
            [
                new AgyStreamEvent(AgyEventType.Init, ConversationId: "conv-good-w2"),
                new AgyStreamEvent(AgyEventType.TextDelta, ConversationId: "conv-good-w2", TextDelta: "Hello from failover!"),
                new AgyStreamEvent(AgyEventType.Result, ConversationId: "conv-good-w2", FullResponse: "Hello from failover!", Status: "SUCCESS")
            ];
        };

        var received = new List<AgyStreamEvent>();
        await foreach (var evt in runner.StreamAsync(new AgyRunRequest("Hi", "gemini-4-hydrogen-medium"), CancellationToken.None))
        {
            received.Add(evt);
        }

        Assert.Equal(2, transport.Calls.Count);
        Assert.DoesNotContain(received, e => e.ConversationId == "conv-stale-w1");
        Assert.Contains(received, e => e.Type == AgyEventType.Init && e.ConversationId == "conv-good-w2");
        Assert.Contains(received, e => e.Type == AgyEventType.TextDelta && e.TextDelta == "Hello from failover!");
        Assert.DoesNotContain(received, e => e.Type == AgyEventType.Error);

        var statuses = runner.GetWorkerStatuses();
        var failedStatus = statuses.Single(s => s.Id == firstTriedWorker);
        Assert.Equal("healthy", failedStatus.Status);
        Assert.NotNull(failedStatus.ModelCooldowns);
        Assert.Contains(failedStatus.ModelCooldowns, m => m.Model == "gemini-4-hydrogen-medium");
    }

    [Fact]
    public async Task StreamAsync_DoesNotRetryAfterFirstTextDelta()
    {
        var (runner, pool, transport) = CreatePoolRunner();
        using var _ = runner;
        using var __ = pool;

        transport.StreamHandler = (_, _) =>
        [
            new AgyStreamEvent(AgyEventType.Init, ConversationId: "conv-1"),
            new AgyStreamEvent(AgyEventType.TextDelta, ConversationId: "conv-1", TextDelta: "Partial "),
            new AgyStreamEvent(AgyEventType.Error, ErrorMessage: "429 quota hit mid-stream")
        ];

        var received = new List<AgyStreamEvent>();
        await foreach (var evt in runner.StreamAsync(new AgyRunRequest("Hi", "gemini-4-hydrogen-medium"), CancellationToken.None))
        {
            received.Add(evt);
        }

        Assert.Single(transport.Calls);
        Assert.Contains(received, e => e.Type == AgyEventType.TextDelta && e.TextDelta == "Partial ");
        Assert.Contains(received, e => e.Type == AgyEventType.Error);
    }

    [Fact]
    public async Task StreamAsync_PinnedConversationRoutesToSameWorker_AndHonorsFallbackFlag()
    {
        var (runner, pool, transport) = CreatePoolRunner(fallbackOnPinnedQuota: false);
        using var _ = runner;
        using var __ = pool;

        transport.StreamHandler = (worker, req) =>
        [
            new AgyStreamEvent(AgyEventType.Init, ConversationId: req.ConversationId ?? $"conv-{worker.Id}"),
            new AgyStreamEvent(AgyEventType.TextDelta, TextDelta: $"Reply from {worker.Id}"),
            new AgyStreamEvent(AgyEventType.Result, ConversationId: req.ConversationId ?? $"conv-{worker.Id}", Status: "SUCCESS")
        ];

        // Turn 1 establishes affinity
        var turn1 = await runner.RunAsync(new AgyRunRequest("Turn 1", "gemini-4-hydrogen-medium"), CancellationToken.None);
        Assert.True(turn1.IsSuccess);
        Assert.NotNull(turn1.ConversationId);
        Assert.NotNull(turn1.WorkerId);

        // Turn 2 with same ConversationId must hit the exact same worker
        var turn2 = await runner.RunAsync(new AgyRunRequest("Turn 2", "gemini-4-hydrogen-medium", ConversationId: turn1.ConversationId), CancellationToken.None);
        Assert.True(turn2.IsSuccess);
        Assert.Equal(turn1.WorkerId, turn2.WorkerId);

        // Put pinned worker into cooldown; with FallbackOnPinnedWorkerQuota=false it should return error
        pool.MarkCooldown(turn1.WorkerId!, TimeSpan.FromMinutes(2), "429 quota");
        var turn3 = await runner.RunAsync(new AgyRunRequest("Turn 3", "gemini-4-hydrogen-medium", ConversationId: turn1.ConversationId), CancellationToken.None);
        Assert.False(turn3.IsSuccess);
        Assert.Contains("cooldown", turn3.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StreamAsync_SequentialNewRequests_StickToFirstHealthyWorker()
    {
        var (runner, pool, transport) = CreatePoolRunner(workerCount: 3);
        using var _ = runner;
        using var __ = pool;

        transport.StreamHandler = (worker, _) =>
        [
            new AgyStreamEvent(AgyEventType.TextDelta, TextDelta: "ok"),
            new AgyStreamEvent(AgyEventType.Result, Status: "SUCCESS")
        ];

        for (var i = 0; i < 6; i++)
        {
            var res = await runner.RunAsync(new AgyRunRequest($"Prompt {i}", "gemini-4-hydrogen-medium"), CancellationToken.None);
            Assert.True(res.IsSuccess);
        }

        // Sticky priority: idle workers are not rotated, acc1 serves everything until it is busy or cooling down.
        Assert.All(transport.Calls, c => Assert.Equal("acc1", c.WorkerId));
    }

    [Theory]
    [InlineData("429 RESOURCE_EXHAUSTED", AgyErrorKind.QuotaExceeded, true)]
    [InlineData("You have exceeded your quota", AgyErrorKind.QuotaExceeded, true)]
    [InlineData("401 Unauthorized: login required", AgyErrorKind.AuthFailed, true)]
    [InlineData("Worker HTTP error (acc1): Connection refused", AgyErrorKind.TransportUnavailable, true)]
    [InlineData("Invalid json schema syntax", AgyErrorKind.NonRetryable, false)]
    public void ErrorClassifier_ClassifiesCorrectly(string message, AgyErrorKind expectedKind, bool expectedRetryable)
    {
        var kind = AgyErrorClassifier.Classify(message);
        Assert.Equal(expectedKind, kind);
        Assert.Equal(expectedRetryable, AgyErrorClassifier.IsRetryable(kind));
    }

    [Fact]
    public async Task HttpWorkerTransport_StreamsNdjson_AndSendsSecretHeader()
    {
        string? capturedSecret = null;
        var ndjson = string.Join("\n",
            """{"event":"init","conversation_id":"conv-http-1"}""",
            """{"event":"step_update","step_update":{"step_type":"agent_response","text_delta":"Hi "}}""",
            """{"event":"step_update","step_update":{"step_type":"agent_response","text_delta":"HTTP!"}}""",
            """{"event":"result","result":{"conversation_id":"conv-http-1","status":"SUCCESS","response":"Hi HTTP!"}}""");

        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.Headers.TryGetValues("X-Worker-Secret", out var vals))
            {
                capturedSecret = vals.FirstOrDefault();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson")
            };
        });

        var factory = new SingleClientFactory(new HttpClient(handler));
        var transport = new HttpWorkerTransport(factory, NullLogger<HttpWorkerTransport>.Instance);
        var worker = new AgyWorkerOptions
        {
            Id = "acc1",
            BaseUrl = "http://127.0.0.1:5101",
            ApiSecret = "top-secret-123"
        };

        var events = new List<AgyStreamEvent>();
        await foreach (var evt in transport.StreamAsync(worker, new AgyRunRequest("Hello", "gemini-4-hydrogen-medium"), 60, CancellationToken.None))
        {
            events.Add(evt);
        }

        Assert.Equal("top-secret-123", capturedSecret);
        Assert.Equal(4, events.Count);
        Assert.All(events, e => Assert.Equal("acc1", e.WorkerId));
        Assert.Equal("Hi ", events[1].TextDelta);
        Assert.Equal("Hi HTTP!", events[3].FullResponse);
    }

    [Fact]
    public void UseWorkerPoolFalse_DisablesWorkerPoolEvenWhenWorkersConfigured()
    {
        var opts = Microsoft.Extensions.Options.Options.Create(new AgyProxyOptions
        {
            UseWorkerPool = false,
            Workers =
            [
                new AgyWorkerOptions { Id = "acc1", BaseUrl = "http://127.0.0.1:5101", Enabled = true }
            ]
        });

        using var pool = new WorkerPoolManager(opts);
        var history = new ConversationHistoryStore(opts, NullLogger<ConversationHistoryStore>.Instance, enableDiskPersistence: false);
        var localTransport = new LocalWorkerTransport(opts, NullLogger<LocalWorkerTransport>.Instance);
        var fakeTransport = new FakeWorkerTransport();
        using var runner = new AgyCliRunner(opts, pool, localTransport, fakeTransport, history, NullLogger<AgyCliRunner>.Instance);

        Assert.True(pool.HasWorkers);
        Assert.Empty(runner.GetWorkerStatuses());
        Assert.Empty(fakeTransport.Calls);
    }

    [Fact]
    public async Task StreamAsync_RehydratesConversationHistoryAcrossMultiHopFailover()
    {
        var (runner, pool, transport) = CreatePoolRunner(fallbackOnPinnedQuota: true, workerCount: 3);
        using var _ = runner;
        using var __ = pool;

        var deadWorkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        transport.StreamHandler = (worker, req) =>
        {
            if (deadWorkers.Contains(worker.Id))
            {
                return [new AgyStreamEvent(AgyEventType.Error, ErrorMessage: $"Worker HTTP error ({worker.Id}): No connection could be made because the target machine actively refused it.")];
            }

            var convId = req.ConversationId ?? $"conv-{worker.Id}";
            var reply = $"Reply from {worker.Id} for '{req.Prompt.Split('\n').Last()}'";
            return
            [
                new AgyStreamEvent(AgyEventType.Init, ConversationId: convId),
                new AgyStreamEvent(AgyEventType.TextDelta, ConversationId: convId, TextDelta: reply),
                new AgyStreamEvent(AgyEventType.Result, ConversationId: convId, FullResponse: reply, Status: "SUCCESS")
            ];
        };

        // Turn 1: lands on worker A
        var turn1 = await runner.RunAsync(new AgyRunRequest("Minh ten la Phu", "gemini-4-hydrogen-medium"), CancellationToken.None);
        Assert.True(turn1.IsSuccess);
        var workerA = turn1.WorkerId!;
        var convA = turn1.ConversationId!;

        // Stop worker A -> Turn 2 must fail over to worker B WITH Turn 1 history re-hydrated
        deadWorkers.Add(workerA);
        var turn2 = await runner.RunAsync(new AgyRunRequest("Minh thich lap trinh C#", "gemini-4-hydrogen-medium", ConversationId: convA), CancellationToken.None);
        Assert.True(turn2.IsSuccess);
        var workerB = turn2.WorkerId!;
        var convB = turn2.ConversationId!;
        Assert.NotEqual(workerA, workerB);

        var workerBCall = transport.Calls.Last(c => c.WorkerId == workerB);
        Assert.Null(workerBCall.Request.ConversationId);
        Assert.Contains("Minh ten la Phu", workerBCall.Request.Prompt);
        Assert.Contains($"Reply from {workerA}", workerBCall.Request.Prompt);
        Assert.Contains("Minh thich lap trinh C#", workerBCall.Request.Prompt);

        // Stop worker B -> Turn 3 must fail over to worker C WITH BOTH Turn 1 and Turn 2 history re-hydrated
        deadWorkers.Add(workerB);
        var turn3 = await runner.RunAsync(new AgyRunRequest("Nhac lai ten minh va ngon ngu minh thich", "gemini-4-hydrogen-medium", ConversationId: convB), CancellationToken.None);
        Assert.True(turn3.IsSuccess);
        var workerC = turn3.WorkerId!;
        Assert.NotEqual(workerA, workerC);
        Assert.NotEqual(workerB, workerC);

        var workerCCall = transport.Calls.Last(c => c.WorkerId == workerC);
        Assert.Null(workerCCall.Request.ConversationId);
        Assert.Contains("Minh ten la Phu", workerCCall.Request.Prompt);
        Assert.Contains("Minh thich lap trinh C#", workerCCall.Request.Prompt);
        Assert.Contains("Nhac lai ten minh va ngon ngu minh thich", workerCCall.Request.Prompt);
    }

    [Fact]
    public async Task StreamAsync_ProbesTransportCooldownWorkerImmediatelyWhenNoHealthyWorkersLeft()
    {
        var (runner, pool, transport) = CreatePoolRunner(fallbackOnPinnedQuota: true, workerCount: 2);
        using var _ = runner;
        using var __ = pool;

        // Simulate acc1 was previously down (in 30s TransportUnavailable cooldown),
        // then user restarted acc1 and stopped acc2.
        pool.MarkCooldown("acc1", TimeSpan.FromSeconds(30), "Connection refused", AgyErrorKind.TransportUnavailable);

        transport.StreamHandler = (worker, _) =>
        {
            if (worker.Id == "acc2")
            {
                return [new AgyStreamEvent(AgyEventType.Error, ErrorMessage: "Worker HTTP error (acc2): No connection could be made because the target machine actively refused it.")];
            }

            return
            [
                new AgyStreamEvent(AgyEventType.Init, ConversationId: "conv-recovered"),
                new AgyStreamEvent(AgyEventType.TextDelta, ConversationId: "conv-recovered", TextDelta: "Recovered immediately!"),
                new AgyStreamEvent(AgyEventType.Result, ConversationId: "conv-recovered", FullResponse: "Recovered immediately!", Status: "SUCCESS")
            ];
        };

        var result = await runner.RunAsync(new AgyRunRequest("Ping", "gemini-4-hydrogen-medium"), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("acc1", result.WorkerId);
        Assert.Equal("Recovered immediately!", result.ResponseText);
        Assert.Equal("healthy", runner.GetWorkerStatuses().Single(s => s.Id == "acc1").Status);
    }

    [Fact]
    public async Task StreamAsync_WithFallbackPrompt_FailsOverEvenWhenPinnedFallbackDisabled()
    {
        var (runner, pool, transport) = CreatePoolRunner(fallbackOnPinnedQuota: false, workerCount: 2);
        using var _ = runner;
        using var __ = pool;

        // Pin conv-1 to acc1
        pool.BindConversation("conv-1", "acc1");
        pool.MarkCooldown("acc1", TimeSpan.FromSeconds(30), "Connection refused", AgyErrorKind.TransportUnavailable);

        transport.StreamHandler = (worker, req) =>
        [
            new AgyStreamEvent(AgyEventType.Init, ConversationId: "conv-2"),
            new AgyStreamEvent(AgyEventType.TextDelta, ConversationId: "conv-2", TextDelta: "OK from acc2"),
            new AgyStreamEvent(AgyEventType.Result, ConversationId: "conv-2", FullResponse: "OK from acc2", Status: "SUCCESS",
                Usage: new AgyTokenUsage(100, 20, 0, 40, 120))
        ];

        var result = await runner.RunAsync(
            new AgyRunRequest(
                Prompt: "Delta only",
                Model: "gemini-4-hydrogen-medium",
                ConversationId: "conv-1",
                FallbackPrompt: "FULL ORIGINAL CONTEXT\nUser: Delta only"),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("acc2", result.WorkerId);
        Assert.Single(transport.Calls);
        Assert.Null(transport.Calls[0].Request.ConversationId);
        Assert.Equal("FULL ORIGINAL CONTEXT\nUser: Delta only", transport.Calls[0].Request.Prompt);

        var acc2Snapshot = runner.GetWorkerStatuses().Single(s => s.Id == "acc2");
        Assert.NotNull(acc2Snapshot.Usage);
        Assert.Equal(1, acc2Snapshot.Usage.TotalRequests);
        Assert.Equal(100, acc2Snapshot.Usage.TotalInputTokens);
        Assert.Equal(20, acc2Snapshot.Usage.TotalOutputTokens);
        Assert.Equal(40, acc2Snapshot.Usage.TotalCacheReadTokens);
    }

    [Fact]
    public void WorkerPoolManager_PerModelCooldown_DoesNotBlockOtherModels()
    {
        var (_, pool, _) = CreatePoolRunner(workerCount: 1);
        using var _ = pool;

        pool.MarkCooldown("acc1", TimeSpan.FromSeconds(60), "429 quota exceeded", AgyErrorKind.QuotaExceeded, model: "gemini-4-neon-high");

        var blocked = pool.SelectWorker(null, new HashSet<string>(), true, model: "gemini-4-neon-high");
        Assert.Null(blocked.Slot);
        Assert.Equal(AgyErrorKind.QuotaExceeded, blocked.BlockingErrorKind);
        Assert.NotNull(blocked.RetryAfterSeconds);
        Assert.True(blocked.RetryAfterSeconds > 0);

        var allowed = pool.SelectWorker(null, new HashSet<string>(), true, model: "gemini-4-hydrogen-medium");
        Assert.NotNull(allowed.Slot);
        Assert.Equal("acc1", allowed.Slot.Id);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
