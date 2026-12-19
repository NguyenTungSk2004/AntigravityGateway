using System.Collections.Concurrent;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Services;

public sealed class WorkerSlot : IDisposable
{
    private readonly object _stateLock = new();
    private readonly Dictionary<string, (DateTimeOffset Until, string? LastError)> _modelCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private int _activeRequests;
    private long _totalRequests;
    private long _totalInputTokens;
    private long _totalOutputTokens;
    private long _totalCacheReadTokens;
    private long _quotaHitCount;
    private DateTimeOffset? _lastQuotaHitAt;
    private DateTimeOffset? _cooldownUntil;
    private string? _lastError;
    private AgyErrorKind _lastErrorKind = AgyErrorKind.None;

    public WorkerSlot(AgyWorkerOptions options)
    {
        Options = options;
        var maxConcurrent = Math.Max(1, options.MaxConcurrentRequests);
        ConcurrencyGate = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    public AgyWorkerOptions Options { get; }
    public SemaphoreSlim ConcurrencyGate { get; }
    public string Id => Options.Id;
    public int ActiveRequests => Volatile.Read(ref _activeRequests);

    public bool IsInCooldown(DateTimeOffset now, string? model = null)
    {
        lock (_stateLock)
        {
            if (_cooldownUntil is not null)
            {
                if (now >= _cooldownUntil.Value)
                {
                    _cooldownUntil = null;
                }
                else
                {
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(model) &&
                _modelCooldowns.TryGetValue(model.Trim(), out var modelEntry))
            {
                if (now >= modelEntry.Until)
                {
                    _modelCooldowns.Remove(model.Trim());
                }
                else
                {
                    return true;
                }
            }

            return false;
        }
    }

    public (DateTimeOffset? Until, AgyErrorKind Kind, string? Reason) GetEffectiveCooldown(DateTimeOffset now, string? model = null)
    {
        lock (_stateLock)
        {
            if (_cooldownUntil is not null && now < _cooldownUntil.Value)
            {
                return (_cooldownUntil, _lastErrorKind, _lastError);
            }

            if (!string.IsNullOrWhiteSpace(model) &&
                _modelCooldowns.TryGetValue(model.Trim(), out var modelEntry) &&
                now < modelEntry.Until)
            {
                return (modelEntry.Until, AgyErrorKind.QuotaExceeded, modelEntry.LastError);
            }

            return (null, AgyErrorKind.None, null);
        }
    }

    public DateTimeOffset? CooldownUntil
    {
        get
        {
            lock (_stateLock)
            {
                return _cooldownUntil;
            }
        }
    }

    public string? LastError
    {
        get
        {
            lock (_stateLock)
            {
                return _lastError;
            }
        }
    }

    public AgyErrorKind LastErrorKind
    {
        get
        {
            lock (_stateLock)
            {
                return _lastErrorKind;
            }
        }
    }

    public void IncrementActive() => Interlocked.Increment(ref _activeRequests);
    public void DecrementActive() => Interlocked.Decrement(ref _activeRequests);

    public void MarkCooldown(TimeSpan duration, string reason, DateTimeOffset now, AgyErrorKind errorKind = AgyErrorKind.QuotaExceeded)
    {
        lock (_stateLock)
        {
            _cooldownUntil = now.Add(duration);
            _lastError = reason;
            _lastErrorKind = errorKind;
            if (errorKind == AgyErrorKind.QuotaExceeded)
            {
                _quotaHitCount++;
                _lastQuotaHitAt = now;
            }
        }
    }

    public void MarkModelCooldown(string model, TimeSpan duration, string reason, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            MarkCooldown(duration, reason, now, AgyErrorKind.QuotaExceeded);
            return;
        }

        lock (_stateLock)
        {
            _modelCooldowns[model.Trim()] = (now.Add(duration), reason);
            _lastError = reason;
            _lastErrorKind = AgyErrorKind.QuotaExceeded;
            _quotaHitCount++;
            _lastQuotaHitAt = now;
        }
    }

    public void RecordUsage(int inputTokens, int outputTokens, int cacheReadTokens = 0)
    {
        Interlocked.Increment(ref _totalRequests);
        if (inputTokens > 0) Interlocked.Add(ref _totalInputTokens, inputTokens);
        if (outputTokens > 0) Interlocked.Add(ref _totalOutputTokens, outputTokens);
        if (cacheReadTokens > 0) Interlocked.Add(ref _totalCacheReadTokens, cacheReadTokens);
    }

    public void MarkHealthy(string? model = null)
    {
        lock (_stateLock)
        {
            _cooldownUntil = null;
            if (!string.IsNullOrWhiteSpace(model))
            {
                _modelCooldowns.Remove(model.Trim());
            }
            if (_modelCooldowns.Count == 0)
            {
                _lastError = null;
                _lastErrorKind = AgyErrorKind.None;
            }
        }
    }

    public WorkerStatusSnapshot ToSnapshot(DateTimeOffset now)
    {
        lock (_stateLock)
        {
            var coolingDown = _cooldownUntil is not null && now < _cooldownUntil.Value;
            if (!coolingDown && _cooldownUntil is not null)
            {
                _cooldownUntil = null;
            }

            var expiredModels = _modelCooldowns
                .Where(kv => now >= kv.Value.Until)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in expiredModels)
            {
                _modelCooldowns.Remove(key);
            }

            var modelSnapshots = _modelCooldowns.Count > 0
                ? _modelCooldowns
                    .OrderBy(kv => kv.Value.Until)
                    .Select(kv => new ModelCooldownSnapshot(kv.Key, kv.Value.Until, kv.Value.LastError))
                    .ToList()
                : null;

            var status = !Options.Enabled
                ? "disabled"
                : coolingDown
                    ? "cooldown"
                    : "healthy";

            var usage = new WorkerUsageMetrics(
                TotalRequests: Interlocked.Read(ref _totalRequests),
                TotalInputTokens: Interlocked.Read(ref _totalInputTokens),
                TotalOutputTokens: Interlocked.Read(ref _totalOutputTokens),
                TotalCacheReadTokens: Interlocked.Read(ref _totalCacheReadTokens),
                QuotaHitCount: _quotaHitCount,
                LastQuotaHitAt: _lastQuotaHitAt);

            return new WorkerStatusSnapshot(
                Id: Options.Id,
                BaseUrl: Options.BaseUrl,
                Enabled: Options.Enabled,
                Status: status,
                ActiveRequests: ActiveRequests,
                MaxConcurrentRequests: Math.Max(1, Options.MaxConcurrentRequests),
                CooldownUntil: coolingDown ? _cooldownUntil : null,
                LastError: _lastError,
                Usage: usage,
                ModelCooldowns: modelSnapshots);
        }
    }

    public void Dispose() => ConcurrencyGate.Dispose();
}

public sealed record WorkerSelectionResult(
    WorkerSlot? Slot,
    bool IsPinnedConversation,
    bool DroppedConversationPin,
    string? ErrorMessage,
    AgyErrorKind BlockingErrorKind = AgyErrorKind.None,
    int? RetryAfterSeconds = null);

public sealed class WorkerPoolManager : IDisposable
{
    private readonly List<WorkerSlot> _slots = [];
    private readonly Dictionary<string, WorkerSlot> _slotsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _conversationAffinity = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public WorkerPoolManager(IOptions<AgyProxyOptions> options, TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        var configured = options.Value.Workers ?? [];

        for (var i = 0; i < configured.Count; i++)
        {
            var src = configured[i];
            var normalized = new AgyWorkerOptions
            {
                Id = string.IsNullOrWhiteSpace(src.Id) ? $"worker-{i + 1}" : src.Id.Trim(),
                BaseUrl = src.BaseUrl?.Trim().TrimEnd('/') ?? string.Empty,
                ApiSecret = src.ApiSecret,
                MaxConcurrentRequests = Math.Max(1, src.MaxConcurrentRequests),
                Enabled = src.Enabled
            };

            if (string.IsNullOrWhiteSpace(normalized.BaseUrl))
            {
                continue;
            }

            var slot = new WorkerSlot(normalized);
            _slots.Add(slot);
            _slotsById[slot.Id] = slot;
        }
    }

    public bool HasWorkers => _slots.Count > 0;
    public IReadOnlyList<WorkerSlot> AllSlots => _slots;

    public int TotalActiveRequests => _slots.Sum(s => s.ActiveRequests);

    public WorkerSlot? GetSlotById(string? workerId) =>
        !string.IsNullOrWhiteSpace(workerId) && _slotsById.TryGetValue(workerId, out var slot)
            ? slot
            : null;

    public string? GetWorkerIdForConversation(string? conversationId) =>
        !string.IsNullOrWhiteSpace(conversationId) && _conversationAffinity.TryGetValue(conversationId, out var workerId)
            ? workerId
            : null;

    public void BindConversation(string? conversationId, string workerId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId) && !string.IsNullOrWhiteSpace(workerId))
        {
            _conversationAffinity[conversationId] = workerId;
        }
    }

    public void UnbindConversation(string? conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            _conversationAffinity.TryRemove(conversationId, out _);
        }
    }

    public WorkerSelectionResult SelectWorker(
        string? conversationId,
        IReadOnlySet<string> excludedWorkerIds,
        bool fallbackOnPinnedWorkerQuota,
        string? model = null)
    {
        var now = _timeProvider.GetUtcNow();

        // 1. Check conversation affinity first
        if (!string.IsNullOrWhiteSpace(conversationId) &&
            _conversationAffinity.TryGetValue(conversationId, out var pinnedWorkerId) &&
            _slotsById.TryGetValue(pinnedWorkerId, out var pinnedSlot))
        {
            var (pinnedUntil, pinnedKind, pinnedReason) = pinnedSlot.GetEffectiveCooldown(now, model);
            if (pinnedSlot.Options.Enabled &&
                !excludedWorkerIds.Contains(pinnedSlot.Id) &&
                pinnedUntil is null)
            {
                return new WorkerSelectionResult(pinnedSlot, IsPinnedConversation: true, DroppedConversationPin: false, ErrorMessage: null);
            }

            if (!fallbackOnPinnedWorkerQuota)
            {
                var retryAfter = pinnedUntil is not null
                    ? Math.Max(1, (int)Math.Ceiling((pinnedUntil.Value - now).TotalSeconds))
                    : (int?)null;
                var reason = pinnedUntil is not null
                    ? $"Worker '{pinnedSlot.Id}' owning conversation '{conversationId}' is temporarily in cooldown until {pinnedUntil:HH:mm:ss} UTC ({pinnedReason})."
                    : $"Worker '{pinnedSlot.Id}' owning conversation '{conversationId}' is currently unavailable.";
                var blockingKind = pinnedKind != AgyErrorKind.None ? pinnedKind : AgyErrorKind.TransportUnavailable;
                return new WorkerSelectionResult(null, IsPinnedConversation: true, DroppedConversationPin: false, ErrorMessage: reason, BlockingErrorKind: blockingKind, RetryAfterSeconds: retryAfter);
            }

            // Fallback allowed: pick another healthy worker and drop the old conversation pin
            var fallback = SelectLeastBusyWorker(excludedWorkerIds, now, model);
            if (fallback is not null)
            {
                return new WorkerSelectionResult(fallback, IsPinnedConversation: false, DroppedConversationPin: true, ErrorMessage: null);
            }
        }

        // 2. Normal sticky-priority selection
        var selected = SelectLeastBusyWorker(excludedWorkerIds, now, model);
        if (selected is not null)
        {
            return new WorkerSelectionResult(selected, IsPinnedConversation: false, DroppedConversationPin: false, ErrorMessage: null);
        }

        // 3. No healthy worker left: immediately probe workers in TransportUnavailable cooldown
        // so freshly restarted Docker containers recover on the very first message instead of waiting 30s.
        var transportProbe = SelectEarliestRecoverableWorker(excludedWorkerIds, now);
        if (transportProbe is not null)
        {
            var droppedPin = !string.IsNullOrWhiteSpace(conversationId) &&
                             _conversationAffinity.TryGetValue(conversationId, out var prevOwner) &&
                             !string.Equals(prevOwner, transportProbe.Id, StringComparison.OrdinalIgnoreCase);
            return new WorkerSelectionResult(transportProbe, IsPinnedConversation: false, DroppedConversationPin: droppedPin, ErrorMessage: null);
        }

        var earliest = _slots
            .Where(s => s.Options.Enabled)
            .Select(s => s.GetEffectiveCooldown(now, model))
            .Where(c => c.Until is not null)
            .OrderBy(c => c.Until!.Value)
            .FirstOrDefault();

        var earliestRetryAfter = earliest.Until is not null
            ? Math.Max(1, (int)Math.Ceiling((earliest.Until.Value - now).TotalSeconds))
            : (int?)null;

        var errMsg = earliest.Until is not null
            ? $"All configured agy workers are currently in cooldown or unavailable. Next worker recovers at {earliest.Until:HH:mm:ss} UTC."
            : "No enabled agy workers are available.";

        var effectiveBlockingKind = earliest.Kind != AgyErrorKind.None
            ? earliest.Kind
            : AgyErrorKind.TransportUnavailable;

        return new WorkerSelectionResult(null, IsPinnedConversation: false, DroppedConversationPin: false, ErrorMessage: errMsg, BlockingErrorKind: effectiveBlockingKind, RetryAfterSeconds: earliestRetryAfter);
    }

    public void MarkCooldown(string workerId, TimeSpan duration, string reason, AgyErrorKind errorKind = AgyErrorKind.QuotaExceeded, string? model = null)
    {
        if (_slotsById.TryGetValue(workerId, out var slot))
        {
            var now = _timeProvider.GetUtcNow();
            if (errorKind == AgyErrorKind.QuotaExceeded && !string.IsNullOrWhiteSpace(model))
            {
                slot.MarkModelCooldown(model, duration, reason, now);
            }
            else
            {
                slot.MarkCooldown(duration, reason, now, errorKind);
            }
        }
    }

    public void MarkHealthy(string workerId, string? model = null)
    {
        if (_slotsById.TryGetValue(workerId, out var slot))
        {
            slot.MarkHealthy(model);
        }
    }

    public void RecordUsage(string workerId, int inputTokens, int outputTokens, int cacheReadTokens = 0)
    {
        if (_slotsById.TryGetValue(workerId, out var slot))
        {
            slot.RecordUsage(inputTokens, outputTokens, cacheReadTokens);
        }
    }

    public IReadOnlyList<WorkerStatusSnapshot> GetSnapshots()
    {
        var now = _timeProvider.GetUtcNow();
        return _slots.Select(s => s.ToSnapshot(now)).ToList();
    }

    private WorkerSlot? SelectLeastBusyWorker(IReadOnlySet<string> excludedWorkerIds, DateTimeOffset now, string? model = null)
    {
        var candidates = new List<WorkerSlot>(_slots.Count);
        foreach (var slot in _slots)
        {
            if (slot.Options.Enabled &&
                !excludedWorkerIds.Contains(slot.Id) &&
                !slot.IsInCooldown(now, model))
            {
                candidates.Add(slot);
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        // Sticky priority failover: always prefer the first healthy worker (e.g. acc1 -> acc2 -> acc3)
        // and only move to the next worker when the current one hits quota/cooldown or is busy.
        WorkerSlot? best = null;
        var bestActive = int.MaxValue;

        foreach (var candidate in candidates)
        {
            var active = candidate.ActiveRequests;
            if (active < bestActive)
            {
                best = candidate;
                bestActive = active;
            }
        }

        return best;
    }

    private WorkerSlot? SelectEarliestRecoverableWorker(IReadOnlySet<string> excludedWorkerIds, DateTimeOffset now)
    {
        return _slots
            .Where(s => s.Options.Enabled &&
                        !excludedWorkerIds.Contains(s.Id) &&
                        s.IsInCooldown(now) &&
                        s.LastErrorKind == AgyErrorKind.TransportUnavailable)
            .OrderBy(s => s.CooldownUntil ?? DateTimeOffset.MaxValue)
            .FirstOrDefault();
    }

    public void Dispose()
    {
        foreach (var slot in _slots)
        {
            slot.Dispose();
        }
    }
}
