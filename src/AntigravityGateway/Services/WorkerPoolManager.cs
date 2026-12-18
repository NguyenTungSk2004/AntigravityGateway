using System.Collections.Concurrent;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Services;

public sealed class WorkerSlot : IDisposable
{
    private readonly object _stateLock = new();
    private int _activeRequests;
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

    public bool IsInCooldown(DateTimeOffset now)
    {
        lock (_stateLock)
        {
            if (_cooldownUntil is null) return false;
            if (now >= _cooldownUntil.Value)
            {
                _cooldownUntil = null;
                return false;
            }
            return true;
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
        }
    }

    public void MarkHealthy()
    {
        lock (_stateLock)
        {
            _cooldownUntil = null;
            _lastError = null;
            _lastErrorKind = AgyErrorKind.None;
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

            var status = !Options.Enabled
                ? "disabled"
                : coolingDown
                    ? "cooldown"
                    : "healthy";

            return new WorkerStatusSnapshot(
                Id: Options.Id,
                BaseUrl: Options.BaseUrl,
                Enabled: Options.Enabled,
                Status: status,
                ActiveRequests: ActiveRequests,
                MaxConcurrentRequests: Math.Max(1, Options.MaxConcurrentRequests),
                CooldownUntil: coolingDown ? _cooldownUntil : null,
                LastError: _lastError);
        }
    }

    public void Dispose() => ConcurrencyGate.Dispose();
}

public sealed record WorkerSelectionResult(
    WorkerSlot? Slot,
    bool IsPinnedConversation,
    bool DroppedConversationPin,
    string? ErrorMessage);

public sealed class WorkerPoolManager : IDisposable
{
    private readonly List<WorkerSlot> _slots = [];
    private readonly Dictionary<string, WorkerSlot> _slotsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _conversationAffinity = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private int _roundRobinCursor;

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
        bool fallbackOnPinnedWorkerQuota)
    {
        var now = _timeProvider.GetUtcNow();

        // 1. Check conversation affinity first
        if (!string.IsNullOrWhiteSpace(conversationId) &&
            _conversationAffinity.TryGetValue(conversationId, out var pinnedWorkerId) &&
            _slotsById.TryGetValue(pinnedWorkerId, out var pinnedSlot))
        {
            if (pinnedSlot.Options.Enabled &&
                !excludedWorkerIds.Contains(pinnedSlot.Id) &&
                !pinnedSlot.IsInCooldown(now))
            {
                return new WorkerSelectionResult(pinnedSlot, IsPinnedConversation: true, DroppedConversationPin: false, ErrorMessage: null);
            }

            if (!fallbackOnPinnedWorkerQuota)
            {
                var reason = pinnedSlot.IsInCooldown(now)
                    ? $"Worker '{pinnedSlot.Id}' owning conversation '{conversationId}' is temporarily in cooldown until {pinnedSlot.CooldownUntil:HH:mm:ss} UTC ({pinnedSlot.LastError})."
                    : $"Worker '{pinnedSlot.Id}' owning conversation '{conversationId}' is currently unavailable.";
                return new WorkerSelectionResult(null, IsPinnedConversation: true, DroppedConversationPin: false, ErrorMessage: reason);
            }

            // Fallback allowed: pick another healthy worker and drop the old conversation pin
            var fallback = SelectLeastBusyWorker(excludedWorkerIds, now);
            if (fallback is not null)
            {
                return new WorkerSelectionResult(fallback, IsPinnedConversation: false, DroppedConversationPin: true, ErrorMessage: null);
            }
        }

        // 2. Normal least-busy + round-robin selection
        var selected = SelectLeastBusyWorker(excludedWorkerIds, now);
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

        var earliestCooldown = _slots
            .Where(s => s.Options.Enabled && s.CooldownUntil is not null)
            .Select(s => s.CooldownUntil!.Value)
            .OrderBy(t => t)
            .FirstOrDefault();

        var errMsg = earliestCooldown != default
            ? $"All configured agy workers are currently in cooldown or unavailable. Next worker recovers at {earliestCooldown:HH:mm:ss} UTC."
            : "No enabled agy workers are available.";

        return new WorkerSelectionResult(null, IsPinnedConversation: false, DroppedConversationPin: false, ErrorMessage: errMsg);
    }

    public void MarkCooldown(string workerId, TimeSpan duration, string reason, AgyErrorKind errorKind = AgyErrorKind.QuotaExceeded)
    {
        if (_slotsById.TryGetValue(workerId, out var slot))
        {
            slot.MarkCooldown(duration, reason, _timeProvider.GetUtcNow(), errorKind);
        }
    }

    public void MarkHealthy(string workerId)
    {
        if (_slotsById.TryGetValue(workerId, out var slot))
        {
            slot.MarkHealthy();
        }
    }

    public IReadOnlyList<WorkerStatusSnapshot> GetSnapshots()
    {
        var now = _timeProvider.GetUtcNow();
        return _slots.Select(s => s.ToSnapshot(now)).ToList();
    }

    private WorkerSlot? SelectLeastBusyWorker(IReadOnlySet<string> excludedWorkerIds, DateTimeOffset now)
    {
        var candidates = new List<WorkerSlot>(_slots.Count);
        foreach (var slot in _slots)
        {
            if (slot.Options.Enabled &&
                !excludedWorkerIds.Contains(slot.Id) &&
                !slot.IsInCooldown(now))
            {
                candidates.Add(slot);
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        // Start scanning from a rotating cursor so ties in ActiveRequests distribute evenly
        var startIdx = (int)(Interlocked.Increment(ref _roundRobinCursor) & 0x7FFFFFFF) % candidates.Count;
        WorkerSlot? best = null;
        var bestActive = int.MaxValue;

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[(startIdx + i) % candidates.Count];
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
