using AntigravityGateway.Models;

namespace AntigravityGateway.Services;

/// <summary>
/// Converts the usage reported by <c>agy</c> into per-request usage.
/// <c>agy</c>'s <c>result.usage</c> is cumulative over the whole conversation, so a resumed turn
/// has to be reported as the difference from the previous total of the same conversation.
/// </summary>
public sealed class ConversationUsageTracker(int maxEntries = 2000)
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (AgyTokenUsage Total, long Sequence)> _totals = new(StringComparer.Ordinal);
    private long _sequence;

    /// <param name="requestedConversationId">Conversation the request asked to resume; null for a new conversation.</param>
    /// <param name="actualConversationId">Conversation the CLI reported for this turn.</param>
    /// <returns>
    /// Usage of this request only, or null when the conversation was resumed but its previous total is unknown
    /// (e.g. after a gateway restart); callers then fall back to estimates instead of reporting an inflated total.
    /// </returns>
    public AgyTokenUsage? ToRequestUsage(
        string workerId,
        string? requestedConversationId,
        string? actualConversationId,
        AgyTokenUsage total)
    {
        var conversationId = string.IsNullOrWhiteSpace(actualConversationId) ? requestedConversationId : actualConversationId;
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return total;
        }

        // Scoped by worker: after a failover the new worker starts its own conversation and its own counters.
        var key = BuildKey(workerId, conversationId);
        var resumed = string.Equals(requestedConversationId?.Trim(), conversationId.Trim(), StringComparison.Ordinal);

        lock (_lock)
        {
            var hasPrevious = _totals.TryGetValue(key, out var previous);
            _totals[key] = (total, ++_sequence);
            EvictIfNeededLocked();

            if (!resumed)
            {
                return total;
            }

            return hasPrevious ? Subtract(total, previous.Total) : null;
        }
    }

    public void Remove(string conversationId)
    {
        var suffix = "\n" + conversationId.Trim();
        lock (_lock)
        {
            foreach (var key in _totals.Keys.Where(k => k.EndsWith(suffix, StringComparison.Ordinal)).ToList())
            {
                _totals.Remove(key);
            }
        }
    }

    private static AgyTokenUsage Subtract(AgyTokenUsage total, AgyTokenUsage previous)
    {
        // Counters never decrease within a conversation; if they do, the CLI restarted counting.
        if (total.InputTokens < previous.InputTokens ||
            total.OutputTokens < previous.OutputTokens ||
            total.ThinkingTokens < previous.ThinkingTokens ||
            total.CacheReadTokens < previous.CacheReadTokens ||
            total.TotalTokens < previous.TotalTokens)
        {
            return total;
        }

        return new AgyTokenUsage(
            InputTokens: total.InputTokens - previous.InputTokens,
            OutputTokens: total.OutputTokens - previous.OutputTokens,
            ThinkingTokens: total.ThinkingTokens - previous.ThinkingTokens,
            CacheReadTokens: total.CacheReadTokens - previous.CacheReadTokens,
            TotalTokens: total.TotalTokens - previous.TotalTokens);
    }

    private void EvictIfNeededLocked()
    {
        if (_totals.Count <= maxEntries)
        {
            return;
        }

        // Drop a batch so eviction does not run on every request once the limit is reached.
        var removeCount = _totals.Count - maxEntries + maxEntries / 10;
        foreach (var key in _totals.OrderBy(kv => kv.Value.Sequence).Take(removeCount).Select(kv => kv.Key).ToList())
        {
            _totals.Remove(key);
        }
    }

    private static string BuildKey(string workerId, string conversationId) => $"{workerId}\n{conversationId.Trim()}";
}
