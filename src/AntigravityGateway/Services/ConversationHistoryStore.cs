using System.Text;
using System.Text.Json;
using AntigravityGateway.Options;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Services;

public sealed record ConversationTurn(string UserMessage, string AssistantMessage, DateTimeOffset Timestamp);

public sealed class ConversationHistoryStore
{
    private const int MaxConversations = 200;
    private const int MaxTurnsPerConversation = 30;
    private const int MaxRehydrationChars = 48_000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly object _lock = new();
    private readonly Dictionary<string, ConversationEntry> _entries = new(StringComparer.Ordinal);
    private readonly string? _persistencePath;
    private readonly ILogger<ConversationHistoryStore> _logger;

    public ConversationHistoryStore(
        IOptions<AgyProxyOptions> options,
        ILogger<ConversationHistoryStore> logger,
        bool enableDiskPersistence = true)
    {
        _logger = logger;

        if (enableDiskPersistence)
        {
            var configuredPath = options.Value.SandboxWorkingDirectory;
            var fullDir = Path.IsPathRooted(configuredPath)
                ? configuredPath
                : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configuredPath));
            Directory.CreateDirectory(fullDir);
            _persistencePath = Path.Combine(fullDir, "_conversation_history.json");
            TryLoadFromDisk();
        }
    }

    public void RecordTurn(
        string? previousConversationId,
        string? resolvedConversationId,
        string userMessage,
        string assistantMessage)
    {
        if (string.IsNullOrWhiteSpace(userMessage) && string.IsNullOrWhiteSpace(assistantMessage))
        {
            return;
        }

        var targetId = !string.IsNullOrWhiteSpace(resolvedConversationId)
            ? resolvedConversationId.Trim()
            : previousConversationId?.Trim();

        if (string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var turn = new ConversationTurn(userMessage.Trim(), assistantMessage.Trim(), now);

        lock (_lock)
        {
            List<ConversationTurn> turns;

            if (_entries.TryGetValue(targetId, out var existing))
            {
                turns = existing.Turns;
            }
            else if (!string.IsNullOrWhiteSpace(previousConversationId) &&
                     !string.Equals(previousConversationId, targetId, StringComparison.Ordinal) &&
                     _entries.TryGetValue(previousConversationId.Trim(), out var previousEntry))
            {
                // Migrate history across failover from old conversationId -> new conversationId
                turns = [.. previousEntry.Turns];
            }
            else
            {
                turns = [];
            }

            turns.Add(turn);
            if (turns.Count > MaxTurnsPerConversation)
            {
                turns.RemoveRange(0, turns.Count - MaxTurnsPerConversation);
            }

            _entries[targetId] = new ConversationEntry(turns, now);

            // Also keep previousConversationId updated in case a client retries with the old ID
            if (!string.IsNullOrWhiteSpace(previousConversationId) &&
                !string.Equals(previousConversationId.Trim(), targetId, StringComparison.Ordinal))
            {
                _entries[previousConversationId.Trim()] = new ConversationEntry([.. turns], now);
            }

            EvictOldestIfNeeded();
            TrySaveToDiskLocked();
        }
    }

    public string BuildRehydratedPrompt(string? previousConversationId, string currentPrompt)
    {
        if (string.IsNullOrWhiteSpace(previousConversationId))
        {
            return currentPrompt;
        }

        List<ConversationTurn> snapshot;
        lock (_lock)
        {
            if (!_entries.TryGetValue(previousConversationId.Trim(), out var entry) || entry.Turns.Count == 0)
            {
                return currentPrompt;
            }

            snapshot = [.. entry.Turns];
        }

        // Collect most recent turns that fit inside MaxRehydrationChars
        var selected = new Stack<ConversationTurn>();
        var totalChars = 0;
        for (var i = snapshot.Count - 1; i >= 0; i--)
        {
            var turn = snapshot[i];
            var turnChars = turn.UserMessage.Length + turn.AssistantMessage.Length + 32;
            if (selected.Count > 0 && totalChars + turnChars > MaxRehydrationChars)
            {
                break;
            }

            selected.Push(turn);
            totalChars += turnChars;
        }

        if (selected.Count == 0)
        {
            return currentPrompt;
        }

        var sb = new StringBuilder();
        sb.AppendLine("[Conversation History - Restored automatically after worker failover. Continue seamlessly from this context.]");
        while (selected.Count > 0)
        {
            var turn = selected.Pop();
            sb.AppendLine($"User: {turn.UserMessage}");
            sb.AppendLine($"Assistant: {turn.AssistantMessage}");
            sb.AppendLine();
        }

        sb.AppendLine("[Current User Message]");
        sb.Append(currentPrompt);
        return sb.ToString();
    }

    public void Remove(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return;
        }

        lock (_lock)
        {
            if (_entries.Remove(conversationId.Trim()))
            {
                TrySaveToDiskLocked();
            }
        }
    }

    private void EvictOldestIfNeeded()
    {
        if (_entries.Count <= MaxConversations)
        {
            return;
        }

        var toRemove = _entries
            .OrderBy(kv => kv.Value.UpdatedAt)
            .Take(_entries.Count - MaxConversations)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var key in toRemove)
        {
            _entries.Remove(key);
        }
    }

    private void TryLoadFromDisk()
    {
        if (string.IsNullOrWhiteSpace(_persistencePath) || !File.Exists(_persistencePath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_persistencePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, ConversationEntry>>(json, JsonOptions);
            if (loaded is null) return;

            lock (_lock)
            {
                foreach (var (key, value) in loaded)
                {
                    if (!string.IsNullOrWhiteSpace(key) && value?.Turns is { Count: > 0 })
                    {
                        _entries[key] = value;
                    }
                }
                EvictOldestIfNeeded();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load conversation history cache from {Path}; starting fresh.", _persistencePath);
        }
    }

    private void TrySaveToDiskLocked()
    {
        if (string.IsNullOrWhiteSpace(_persistencePath))
        {
            return;
        }

        try
        {
            var json = JsonSerializer.Serialize(_entries, JsonOptions);
            File.WriteAllText(_persistencePath, json, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not persist conversation history cache to {Path}.", _persistencePath);
        }
    }

    private sealed record ConversationEntry(List<ConversationTurn> Turns, DateTimeOffset UpdatedAt);
}
