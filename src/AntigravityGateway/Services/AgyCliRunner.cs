using System.Runtime.CompilerServices;
using System.Text;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Services;

public interface IAgyCliRunner
{
    int ActiveRequests { get; }
    IAsyncEnumerable<AgyStreamEvent> StreamAsync(AgyRunRequest request, CancellationToken ct);
    Task<AgyRunResult> RunAsync(AgyRunRequest request, CancellationToken ct);
    Task<IReadOnlyList<AgyModelDescriptor>> ListModelsAsync(CancellationToken ct);
    Task<IReadOnlyList<AgyConversationSummary>> ListConversationsAsync(int limit, CancellationToken ct);
    Task<bool> DeleteConversationAsync(string conversationId, CancellationToken ct);
    Task<bool> CheckHealthAsync(CancellationToken ct);
    Task<GeneratedImageData?> GetGeneratedImageAsync(
        string? responseText,
        string? conversationId,
        string? workerId,
        CancellationToken ct) => Task.FromResult<GeneratedImageData?>(null);
    Task<IReadOnlyList<AgyWorkerQuotaSnapshot>> GetQuotaAsync(bool forceRefresh, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AgyWorkerQuotaSnapshot>>([]);
    IReadOnlyList<WorkerStatusSnapshot> GetWorkerStatuses() => [];
}

public sealed class AgyCliRunner : IAgyCliRunner, IDisposable
{
    private static readonly AgyWorkerOptions LocalWorkerOptions = new()
    {
        Id = LocalWorkerTransport.LocalWorkerId,
        BaseUrl = "local://agy",
        Enabled = true
    };

    private readonly IOptions<AgyProxyOptions> _options;
    private readonly WorkerPoolManager _pool;
    private readonly LocalWorkerTransport _localTransport;
    private readonly IWorkerTransport _poolTransport;
    private readonly ConversationHistoryStore _history;
    private readonly ConversationUsageTracker _usageTracker = new();
    private readonly ILogger<AgyCliRunner> _logger;
    private readonly SemaphoreSlim _localConcurrencyGate;
    private readonly SemaphoreSlim _modelsCacheLock = new(1, 1);
    private readonly SemaphoreSlim _quotaCacheLock = new(1, 1);

    private int _localActiveRequests;
    private IReadOnlyList<AgyModelDescriptor>? _cachedModels;
    private DateTimeOffset _modelsCacheExpiry = DateTimeOffset.MinValue;
    private IReadOnlyList<AgyWorkerQuotaSnapshot>? _cachedQuota;
    private DateTimeOffset _quotaCacheExpiry = DateTimeOffset.MinValue;

    public AgyCliRunner(
        IOptions<AgyProxyOptions> options,
        WorkerPoolManager pool,
        LocalWorkerTransport localTransport,
        IWorkerTransport poolTransport,
        ConversationHistoryStore history,
        ILogger<AgyCliRunner> logger)
    {
        _options = options;
        _pool = pool;
        _localTransport = localTransport;
        _poolTransport = poolTransport;
        _history = history;
        _logger = logger;
        var maxConcurrent = Math.Max(1, options.Value.MaxConcurrentRequests);
        _localConcurrencyGate = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    private bool IsWorkerPoolActive => _options.Value.UseWorkerPool && _pool.HasWorkers;

    public int ActiveRequests => IsWorkerPoolActive
        ? _pool.TotalActiveRequests
        : Volatile.Read(ref _localActiveRequests);

    public IReadOnlyList<WorkerStatusSnapshot> GetWorkerStatuses() =>
        IsWorkerPoolActive ? _pool.GetSnapshots() : [];

    public IAsyncEnumerable<AgyStreamEvent> StreamAsync(AgyRunRequest request, CancellationToken ct) =>
        StreamWithTimeoutAsync(request, ct);

    /// <summary>
    /// Applies the request timeout and reports it as an <see cref="AgyErrorKind.Timeout"/> error event,
    /// while a cancellation by the caller still propagates as <see cref="OperationCanceledException"/>.
    /// </summary>
    private async IAsyncEnumerable<AgyStreamEvent> StreamWithTimeoutAsync(
        AgyRunRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var timeoutSeconds = Math.Max(5, request.TimeoutSeconds ?? _options.Value.RequestTimeoutSeconds);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var effectiveCt = linkedCts.Token;

        await using var events = (IsWorkerPoolActive
            ? StreamFromPoolAsync(request, timeoutSeconds, ct, effectiveCt)
            : StreamLocalAsync(request, timeoutSeconds, effectiveCt)).GetAsyncEnumerator(CancellationToken.None);

        var sawResult = false;
        while (true)
        {
            AgyStreamEvent? current = null;
            var timedOut = false;
            try
            {
                if (await events.MoveNextAsync())
                {
                    current = events.Current;
                    sawResult |= current.Type == AgyEventType.Result;
                }
                else
                {
                    // The CLI may just stop at the deadline; without a result the text so far is incomplete.
                    timedOut = !sawResult && effectiveCt.IsCancellationRequested && !ct.IsCancellationRequested;
                }
            }
            catch (OperationCanceledException) when (effectiveCt.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                timedOut = true;
            }

            if (timedOut)
            {
                _logger.LogWarning("Request timed out after {TimeoutSeconds}s [model={Model}].", timeoutSeconds, request.Model);
                yield return new AgyStreamEvent(
                    AgyEventType.Error,
                    ErrorMessage: $"The request timed out after {timeoutSeconds} seconds.",
                    ErrorKind: AgyErrorKind.Timeout);
                yield break;
            }

            if (current is null)
            {
                yield break;
            }

            yield return current;
        }
    }

    private async IAsyncEnumerable<AgyStreamEvent> StreamLocalAsync(
        AgyRunRequest request,
        int timeoutSeconds,
        [EnumeratorCancellation] CancellationToken effectiveCt)
    {
        var acquired = await _localConcurrencyGate.WaitAsync(TimeSpan.FromSeconds(15), effectiveCt);
        if (!acquired)
        {
            throw new InvalidOperationException("Proxy concurrency limit reached. Please retry shortly.");
        }

        Interlocked.Increment(ref _localActiveRequests);
        try
        {
            await foreach (var evt in _localTransport.StreamAsync(LocalWorkerOptions, request, timeoutSeconds, effectiveCt))
            {
                yield return ToRequestUsage(evt, LocalWorkerOptions.Id, request.ConversationId);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _localActiveRequests);
            _localConcurrencyGate.Release();
        }
    }

    private async IAsyncEnumerable<AgyStreamEvent> StreamFromPoolAsync(
        AgyRunRequest request,
        int timeoutSeconds,
        CancellationToken ct,
        [EnumeratorCancellation] CancellationToken effectiveCt)
    {
        var opts = _options.Value;
        var maxAttempts = Math.Clamp(opts.MaxFailoverAttempts, 1, Math.Max(1, _pool.AllSlots.Count));
        var excludedWorkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowFallback = opts.FallbackOnPinnedWorkerQuota || !string.IsNullOrWhiteSpace(request.FallbackPrompt);
        string? lastError = null;
        AgyErrorKind? lastErrorKind = null;
        int? lastRetryAfterSeconds = null;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var selection = _pool.SelectWorker(
                request.ConversationId,
                excludedWorkers,
                allowFallback,
                request.Model);

            if (selection.Slot is null)
            {
                var finalKind = selection.BlockingErrorKind != AgyErrorKind.None
                    ? selection.BlockingErrorKind
                    : lastErrorKind;
                yield return new AgyStreamEvent(
                    AgyEventType.Error,
                    ErrorMessage: selection.ErrorMessage ?? lastError ?? "No healthy agy worker is available.",
                    ErrorKind: finalKind,
                    RetryAfterSeconds: selection.RetryAfterSeconds ?? lastRetryAfterSeconds);
                yield break;
            }

            var slot = selection.Slot;
            var attemptRequest = request;
            if (selection.DroppedConversationPin)
            {
                var rehydratedPrompt = !string.IsNullOrWhiteSpace(request.FallbackPrompt)
                    ? request.FallbackPrompt
                    : _history.BuildRehydratedPrompt(request.ConversationId, request.Prompt);
                var rehydratedImages = request.FallbackImages ?? request.Images;

                attemptRequest = request with
                {
                    ConversationId = null,
                    Prompt = rehydratedPrompt,
                    Images = rehydratedImages
                };
                _logger.LogInformation(
                    "Failover re-hydrating conversation '{OldConversationId}' onto worker '{WorkerId}'.",
                    request.ConversationId, slot.Id);
            }

            var acquired = await slot.ConcurrencyGate.WaitAsync(TimeSpan.FromSeconds(15), effectiveCt);
            if (!acquired)
            {
                excludedWorkers.Add(slot.Id);
                lastError = $"Worker '{slot.Id}' concurrency limit reached.";
                lastErrorKind = AgyErrorKind.TransportUnavailable;
                _logger.LogWarning("Worker '{WorkerId}' concurrency limit reached; attempting failover.", slot.Id);
                continue;
            }

            slot.IncrementActive();
            _logger.LogInformation(
                "Dispatching request -> worker '{WorkerId}' ({BaseUrl}) [model={Model}, conv={ConversationId}]",
                slot.Id, slot.Options.BaseUrl, attemptRequest.Model, attemptRequest.ConversationId ?? "new");
            var shouldRetry = false;
            var assistantText = new StringBuilder();
            string? resolvedConversationId = attemptRequest.ConversationId;
            string? fullResponse = null;
            AgyTokenUsage? capturedUsage = null;
            var succeeded = false;

            try
            {
                var preContentBuffer = new List<AgyStreamEvent>();
                var hasFlushedContent = false;

                await foreach (var rawEvt in _poolTransport.StreamAsync(slot.Options, attemptRequest, timeoutSeconds, effectiveCt))
                {
                    // If the caller explicitly canceled (clicked Stop / disconnected), propagate immediately
                    ct.ThrowIfCancellationRequested();

                    // The transport reports our own timeout as a worker failure. Stop here so a healthy worker
                    // is not put in cooldown and the request is not sent again to another account.
                    if (rawEvt.Type == AgyEventType.Error)
                    {
                        effectiveCt.ThrowIfCancellationRequested();
                    }

                    var evt = ToRequestUsage(rawEvt, slot.Id, attemptRequest.ConversationId);

                    if (!hasFlushedContent)
                    {
                        var isFailureEvent =
                            evt.Type == AgyEventType.Error ||
                            (evt.Type == AgyEventType.Result &&
                             (!string.Equals(evt.Status, "SUCCESS", StringComparison.OrdinalIgnoreCase) ||
                              !string.IsNullOrEmpty(evt.ErrorMessage)));

                        if (isFailureEvent)
                        {
                            var errMsg = evt.ErrorMessage ?? $"Worker '{slot.Id}' returned status '{evt.Status}'.";
                            var errKind = AgyErrorClassifier.Classify(errMsg);

                            if (AgyErrorClassifier.IsRetryable(errKind))
                            {
                                var cooldown = errKind == AgyErrorKind.QuotaExceeded &&
                                               AgyErrorClassifier.TryParseRetryAfter(errMsg, out var parsedRetry)
                                    ? parsedRetry
                                    : GetCooldownDuration(opts, errKind);
                                _pool.MarkCooldown(slot.Id, cooldown, errMsg, errKind, request.Model);
                                excludedWorkers.Add(slot.Id);
                                lastError = errMsg;
                                lastErrorKind = errKind;
                                lastRetryAfterSeconds = Math.Max(1, (int)Math.Ceiling(cooldown.TotalSeconds));

                                _logger.LogWarning(
                                    "Worker '{WorkerId}' failed before first content delta ({ErrorKind}, model={Model}): {Error}. Cooldown {CooldownSeconds}s.",
                                    slot.Id, errKind, request.Model, errMsg, (int)cooldown.TotalSeconds);

                                if (!selection.IsPinnedConversation || allowFallback)
                                {
                                    shouldRetry = true;
                                    break;
                                }

                                // Pinned conversation with fallback disabled: surface the error clearly
                                yield return new AgyStreamEvent(
                                    AgyEventType.Error,
                                    ErrorMessage: errMsg,
                                    WorkerId: slot.Id,
                                    ErrorKind: errKind,
                                    RetryAfterSeconds: lastRetryAfterSeconds);
                                yield break;
                            }

                            // Non-retryable error: flush any buffered metadata + error
                            foreach (var buffered in preContentBuffer)
                            {
                                yield return buffered;
                            }
                            yield return evt with { ErrorKind = errKind };
                            yield break;
                        }

                        var isContentEvent =
                            evt.Type is AgyEventType.TextDelta or AgyEventType.ThinkingDelta or AgyEventType.Result;

                        if (isContentEvent)
                        {
                            hasFlushedContent = true;
                            succeeded = true;
                            _pool.MarkHealthy(slot.Id, request.Model);

                            foreach (var buffered in preContentBuffer)
                            {
                                if (!string.IsNullOrEmpty(buffered.ConversationId))
                                {
                                    resolvedConversationId = buffered.ConversationId;
                                    BindConversationIfPresent(buffered.ConversationId, slot.Id);
                                }
                                yield return buffered;
                            }
                            preContentBuffer.Clear();

                            CaptureStreamEvent(evt, slot.Id, ref resolvedConversationId, ref fullResponse, ref capturedUsage, assistantText);
                            yield return evt;
                        }
                        else
                        {
                            preContentBuffer.Add(evt);
                        }
                    }
                    else
                    {
                        CaptureStreamEvent(evt, slot.Id, ref resolvedConversationId, ref fullResponse, ref capturedUsage, assistantText);
                        yield return evt;
                    }
                }

                if (!shouldRetry)
                {
                    if (!hasFlushedContent && preContentBuffer.Count > 0)
                    {
                        foreach (var buffered in preContentBuffer)
                        {
                            if (!string.IsNullOrEmpty(buffered.ConversationId))
                            {
                                resolvedConversationId = buffered.ConversationId;
                                BindConversationIfPresent(buffered.ConversationId, slot.Id);
                            }
                            yield return buffered;
                        }
                    }

                    if (succeeded)
                    {
                        _pool.RecordUsage(
                            slot.Id,
                            capturedUsage?.InputTokens ?? 0,
                            capturedUsage?.OutputTokens ?? 0,
                            capturedUsage?.CacheReadTokens ?? 0);

                        if (string.IsNullOrWhiteSpace(request.FallbackPrompt))
                        {
                            var finalAssistantReply = !string.IsNullOrEmpty(fullResponse)
                                ? fullResponse
                                : assistantText.ToString();
                            _history.RecordTurn(request.ConversationId, resolvedConversationId, request.Prompt, finalAssistantReply);
                        }
                    }

                    yield break;
                }
            }
            finally
            {
                slot.DecrementActive();
                slot.ConcurrencyGate.Release();
            }
        }

        yield return new AgyStreamEvent(
            AgyEventType.Error,
            ErrorMessage: lastError ?? "All agy worker failover attempts failed.",
            ErrorKind: lastErrorKind,
            RetryAfterSeconds: lastRetryAfterSeconds);
    }

    private AgyStreamEvent ToRequestUsage(AgyStreamEvent evt, string workerId, string? requestedConversationId) =>
        evt is { Type: AgyEventType.Result, Usage: not null }
            ? evt with { Usage = _usageTracker.ToRequestUsage(workerId, requestedConversationId, evt.ConversationId, evt.Usage) }
            : evt;

    public async Task<AgyRunResult> RunAsync(AgyRunRequest request, CancellationToken ct)
    {
        var sb = new StringBuilder();
        string? conversationId = request.ConversationId;
        string? workerId = null;
        string status = "SUCCESS";
        string? errorMessage = null;
        AgyErrorKind? errorKind = null;
        int? retryAfterSeconds = null;
        string? fullResponse = null;
        AgyTokenUsage? usage = null;

        await foreach (var evt in StreamAsync(request, ct))
        {
            conversationId ??= evt.ConversationId;
            workerId ??= evt.WorkerId;
            if (evt.Usage is not null || evt.Type == AgyEventType.Result)
            {
                // The result decides, even when its usage is unknown: step usage covers a single model call only.
                usage = evt.Usage;
            }

            switch (evt.Type)
            {
                case AgyEventType.TextDelta when !string.IsNullOrEmpty(evt.TextDelta):
                    sb.Append(evt.TextDelta);
                    break;

                case AgyEventType.Result:
                    if (!string.IsNullOrEmpty(evt.ConversationId))
                    {
                        conversationId = evt.ConversationId;
                    }
                    if (!string.IsNullOrEmpty(evt.WorkerId))
                    {
                        workerId = evt.WorkerId;
                    }
                    if (!string.IsNullOrEmpty(evt.FullResponse))
                    {
                        fullResponse = evt.FullResponse;
                    }
                    if (!string.IsNullOrEmpty(evt.Status))
                    {
                        status = evt.Status;
                    }
                    if (!string.IsNullOrEmpty(evt.ErrorMessage))
                    {
                        errorMessage = evt.ErrorMessage;
                    }
                    if (evt.ErrorKind is not null)
                    {
                        errorKind = evt.ErrorKind;
                    }
                    if (evt.RetryAfterSeconds is not null)
                    {
                        retryAfterSeconds = evt.RetryAfterSeconds;
                    }
                    break;

                case AgyEventType.Error:
                    status = "ERROR";
                    errorMessage = evt.ErrorMessage ?? "Unknown agy CLI error.";
                    errorKind = evt.ErrorKind;
                    retryAfterSeconds = evt.RetryAfterSeconds;
                    break;
            }
        }

        var text = !string.IsNullOrEmpty(fullResponse) ? fullResponse : sb.ToString();
        return new AgyRunResult(text, conversationId, status, usage, errorMessage, workerId, errorKind, retryAfterSeconds);
    }

    public async Task<IReadOnlyList<AgyModelDescriptor>> ListModelsAsync(CancellationToken ct)
    {
        if (_cachedModels is not null && DateTimeOffset.UtcNow < _modelsCacheExpiry)
        {
            return _cachedModels;
        }

        await _modelsCacheLock.WaitAsync(ct);
        try
        {
            if (_cachedModels is not null && DateTimeOffset.UtcNow < _modelsCacheExpiry)
            {
                return _cachedModels;
            }

            IReadOnlyList<AgyModelDescriptor> discovered = [];
            if (!IsWorkerPoolActive)
            {
                discovered = await _localTransport.ListModelsAsync(LocalWorkerOptions, ct);
            }
            else
            {
                foreach (var slot in _pool.AllSlots.Where(s => s.Options.Enabled))
                {
                    discovered = await _poolTransport.ListModelsAsync(slot.Options, ct);
                    if (discovered.Count > 0)
                    {
                        break;
                    }
                }
            }

            if (discovered.Count > 0)
            {
                _cachedModels = discovered;
                _modelsCacheExpiry = DateTimeOffset.UtcNow.AddMinutes(5);
                return _cachedModels;
            }
        }
        finally
        {
            _modelsCacheLock.Release();
        }

        return _options.Value.AvailableModels
            .Select(m => new AgyModelDescriptor(m, m))
            .ToList();
    }

    public async Task<IReadOnlyList<AgyConversationSummary>> ListConversationsAsync(int limit, CancellationToken ct)
    {
        if (!IsWorkerPoolActive)
        {
            return await _localTransport.ListConversationsAsync(LocalWorkerOptions, limit, ct);
        }

        var now = DateTimeOffset.UtcNow;
        var enabledSlots = _pool.AllSlots
            .Where(s => s.Options.Enabled && !s.IsInCooldown(now))
            .ToList();
        var tasks = enabledSlots.Select(s => _poolTransport.ListConversationsAsync(s.Options, limit, ct));
        var lists = await Task.WhenAll(tasks);

        var merged = new List<AgyConversationSummary>();
        for (var i = 0; i < lists.Length; i++)
        {
            var workerId = enabledSlots[i].Id;
            foreach (var item in lists[i])
            {
                _pool.BindConversation(item.Id, workerId);
                merged.Add(item);
            }
        }

        return limit > 0 ? merged.Take(limit).ToList() : merged;
    }

    public async Task<bool> DeleteConversationAsync(string conversationId, CancellationToken ct)
    {
        _usageTracker.Remove(conversationId);
        if (!IsWorkerPoolActive)
        {
            return await _localTransport.DeleteConversationAsync(LocalWorkerOptions, conversationId, ct);
        }

        var pinnedWorkerId = _pool.GetWorkerIdForConversation(conversationId);
        if (pinnedWorkerId is not null)
        {
            var pinnedSlot = _pool.GetSlotById(pinnedWorkerId);
            if (pinnedSlot is not null)
            {
                var deleted = await _poolTransport.DeleteConversationAsync(pinnedSlot.Options, conversationId, ct);
                if (deleted)
                {
                    _pool.UnbindConversation(conversationId);
                    _history.Remove(conversationId);
                    return true;
                }
            }
        }

        foreach (var slot in _pool.AllSlots.Where(s => s.Options.Enabled))
        {
            if (string.Equals(slot.Id, pinnedWorkerId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (await _poolTransport.DeleteConversationAsync(slot.Options, conversationId, ct))
            {
                _pool.UnbindConversation(conversationId);
                _history.Remove(conversationId);
                return true;
            }
        }

        return false;
    }

    public async Task<bool> CheckHealthAsync(CancellationToken ct)
    {
        if (!IsWorkerPoolActive)
        {
            return await _localTransport.CheckHealthAsync(LocalWorkerOptions, ct);
        }

        var enabledSlots = _pool.AllSlots.Where(s => s.Options.Enabled).ToList();
        if (enabledSlots.Count == 0)
        {
            return false;
        }

        var checks = await Task.WhenAll(enabledSlots.Select(s => _poolTransport.CheckHealthAsync(s.Options, ct)));
        return checks.Any(ok => ok);
    }

    public async Task<GeneratedImageData?> GetGeneratedImageAsync(
        string? responseText,
        string? conversationId,
        string? workerId,
        CancellationToken ct)
    {
        if (!IsWorkerPoolActive)
        {
            return await _localTransport.GetGeneratedImageAsync(LocalWorkerOptions, responseText, conversationId, ct);
        }

        var targetWorkerId = workerId ?? _pool.GetWorkerIdForConversation(conversationId);
        var slot = _pool.GetSlotById(targetWorkerId);
        if (slot is null)
        {
            return null;
        }

        return await _poolTransport.GetGeneratedImageAsync(slot.Options, responseText, conversationId, ct);
    }

    private void CaptureStreamEvent(
        AgyStreamEvent evt,
        string workerId,
        ref string? resolvedConversationId,
        ref string? fullResponse,
        ref AgyTokenUsage? capturedUsage,
        StringBuilder assistantText)
    {
        if (!string.IsNullOrEmpty(evt.ConversationId))
        {
            resolvedConversationId = evt.ConversationId;
            BindConversationIfPresent(evt.ConversationId, workerId);
        }

        if (evt.Usage is not null || evt.Type == AgyEventType.Result)
        {
            capturedUsage = evt.Usage;
        }

        if (evt.Type == AgyEventType.TextDelta && !string.IsNullOrEmpty(evt.TextDelta))
        {
            assistantText.Append(evt.TextDelta);
        }
        else if (evt.Type == AgyEventType.Result && !string.IsNullOrEmpty(evt.FullResponse))
        {
            fullResponse = evt.FullResponse;
        }
    }

    private void BindConversationIfPresent(string? conversationId, string workerId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            _pool.BindConversation(conversationId, workerId);
        }
    }

    private static TimeSpan GetCooldownDuration(AgyProxyOptions opts, AgyErrorKind kind) =>
        kind switch
        {
            AgyErrorKind.QuotaExceeded => TimeSpan.FromSeconds(Math.Max(5, opts.QuotaCooldownSeconds)),
            AgyErrorKind.AuthFailed => TimeSpan.FromMinutes(15),
            _ => TimeSpan.FromSeconds(Math.Max(5, opts.ErrorCooldownSeconds))
        };

    public async Task<IReadOnlyList<AgyWorkerQuotaSnapshot>> GetQuotaAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && _cachedQuota is not null && DateTimeOffset.UtcNow < _quotaCacheExpiry)
        {
            return _cachedQuota;
        }

        await _quotaCacheLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _cachedQuota is not null && DateTimeOffset.UtcNow < _quotaCacheExpiry)
            {
                return _cachedQuota;
            }

            IReadOnlyList<AgyWorkerQuotaSnapshot> results;
            if (!IsWorkerPoolActive)
            {
                results = [await _localTransport.GetQuotaAsync(LocalWorkerOptions, forceRefresh, ct)];
            }
            else
            {
                var enabledSlots = _pool.AllSlots.Where(s => s.Options.Enabled).ToList();
                var tasks = enabledSlots.Select(s => _poolTransport.GetQuotaAsync(s.Options, forceRefresh, ct));
                results = await Task.WhenAll(tasks);
            }

            _cachedQuota = results;
            _quotaCacheExpiry = DateTimeOffset.UtcNow.AddSeconds(60);
            return results;
        }
        finally
        {
            _quotaCacheLock.Release();
        }
    }

    public void Dispose()
    {
        _localConcurrencyGate.Dispose();
        _modelsCacheLock.Dispose();
        _quotaCacheLock.Dispose();
    }
}
