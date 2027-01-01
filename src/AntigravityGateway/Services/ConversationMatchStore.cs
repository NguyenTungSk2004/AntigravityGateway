using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Services;

public sealed record ConversationMatchResult(string ConversationId, int MatchedMessageCount);

public sealed class ConversationMatchStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, MatchEntry> _entries = new(StringComparer.Ordinal);
    private readonly int _maxEntries;

    public ConversationMatchStore(IOptions<AgyProxyOptions> options)
    {
        _maxEntries = Math.Max(10, options.Value.AutoConversationMaxEntries);
    }

    /// <param name="tools">
    /// Tools whose schemas the conversation was started with. Resumed turns do not repeat the schemas,
    /// so a different tool list must map to a different conversation.
    /// </param>
    /// <param name="leanAgent">Whether the conversation runs on the lean agent; a conversation never changes agent.</param>
    public static string ComputeScopeHash(
        string model,
        string? systemInstruction,
        IReadOnlyList<OpenAiTool>? tools = null,
        string? agent = null,
        string? outputFormat = null)
    {
        var input = $"{model.Trim().ToLowerInvariant()}\n{systemInstruction?.Trim() ?? string.Empty}";
        if (tools is { Count: > 0 })
        {
            input += $"\n[tools:{Sha256Hex(JsonSerializer.Serialize(tools))}]";
        }

        if (agent is not null)
        {
            input += $"\n[agent:{agent}]";
        }

        if (outputFormat is not null)
        {
            input += $"\n[format:{Sha256Hex(outputFormat)}]";
        }

        return Sha256Hex(input);
    }

    public static List<string> ComputeOpenAiChainHashes(IReadOnlyList<OpenAiMessage> nonSystemMessages)
    {
        var hashes = new List<string>(nonSystemMessages.Count);
        var prev = string.Empty;

        foreach (var msg in nonSystemMessages)
        {
            var role = msg.Role.Trim().ToLowerInvariant();
            var text = msg.GetTextContent();
            var toolCallId = msg.ToolCallId ?? string.Empty;
            var name = msg.Name ?? string.Empty;
            var toolCallsJson = msg.ToolCalls is { Count: > 0 }
                ? JsonSerializer.Serialize(msg.ToolCalls)
                : string.Empty;
            var imageDigest = ComputeImageDigest(msg.ExtractImages());

            var payload = $"{prev}\n{role}\n{text}\n{toolCallId}\n{name}\n{toolCallsJson}\n{imageDigest}";
            prev = Sha256Hex(payload);
            hashes.Add(prev);
        }

        return hashes;
    }

    public static string AppendOpenAiAssistantHash(
        string previousChainHash,
        string? content,
        IReadOnlyList<OpenAiToolCall>? toolCalls = null)
    {
        var toolCallsJson = toolCalls is { Count: > 0 }
            ? JsonSerializer.Serialize(toolCalls)
            : string.Empty;
        var payload = $"{previousChainHash}\nassistant\n{content ?? string.Empty}\n\n\n{toolCallsJson}\n";
        return Sha256Hex(payload);
    }

    public static List<string> ComputeGeminiChainHashes(IReadOnlyList<GeminiContent> contents)
    {
        var hashes = new List<string>(contents.Count);
        var prev = string.Empty;

        foreach (var content in contents)
        {
            var role = string.IsNullOrWhiteSpace(content.Role)
                ? "user"
                : content.Role.Trim().ToLowerInvariant();
            var text = ExtractGeminiText(content.Parts);
            var imageDigest = ComputeGeminiImageDigest(content.Parts);

            var payload = $"{prev}\n{role}\n{text}\n{imageDigest}";
            prev = Sha256Hex(payload);
            hashes.Add(prev);
        }

        return hashes;
    }

    public static string AppendGeminiModelHash(string previousChainHash, string? text)
    {
        var payload = $"{previousChainHash}\nmodel\n{text ?? string.Empty}\n";
        return Sha256Hex(payload);
    }

    public ConversationMatchResult? FindLongestMatch(
        string scopeHash,
        IReadOnlyList<string> messageChainHashes)
    {
        if (string.IsNullOrWhiteSpace(scopeHash) || messageChainHashes.Count < 2)
        {
            return null;
        }

        lock (_lock)
        {
            // Walk backwards from Count - 2 so at least 1 new message remains as the delta.
            for (var i = messageChainHashes.Count - 2; i >= 0; i--)
            {
                var key = BuildKey(scopeHash, messageChainHashes[i]);
                if (_entries.TryGetValue(key, out var entry))
                {
                    _entries[key] = entry with { LastUsedAt = DateTimeOffset.UtcNow };
                    return new ConversationMatchResult(entry.ConversationId, i + 1);
                }
            }
        }

        return null;
    }

    public void RecordTurn(string scopeHash, string fullHistoryChainHash, string conversationId)
    {
        if (string.IsNullOrWhiteSpace(scopeHash) ||
            string.IsNullOrWhiteSpace(fullHistoryChainHash) ||
            string.IsNullOrWhiteSpace(conversationId))
        {
            return;
        }

        var key = BuildKey(scopeHash, fullHistoryChainHash);
        lock (_lock)
        {
            _entries[key] = new MatchEntry(conversationId.Trim(), DateTimeOffset.UtcNow);
            EvictIfNeededLocked();
        }
    }

    public void Remove(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return;
        }

        var trimmed = conversationId.Trim();
        lock (_lock)
        {
            var keysToRemove = _entries
                .Where(kv => string.Equals(kv.Value.ConversationId, trimmed, StringComparison.Ordinal))
                .Select(kv => kv.Key)
                .ToList();

            foreach (var key in keysToRemove)
            {
                _entries.Remove(key);
            }
        }
    }

    private void EvictIfNeededLocked()
    {
        if (_entries.Count <= _maxEntries)
        {
            return;
        }

        var removeCount = _entries.Count - _maxEntries;
        var oldestKeys = _entries
            .OrderBy(kv => kv.Value.LastUsedAt)
            .Take(removeCount)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var key in oldestKeys)
        {
            _entries.Remove(key);
        }
    }

    private static string BuildKey(string scopeHash, string chainHash) => $"{scopeHash}:{chainHash}";

    private static string Sha256Hex(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    private static string ComputeImageDigest(IReadOnlyList<ImageAttachment> images)
    {
        if (images.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var img in images)
        {
            sb.Append(img.MimeType).Append(':').Append(Sha256Hex(img.Base64Data)).Append(';');
        }
        return sb.ToString();
    }

    private static string ComputeGeminiImageDigest(IReadOnlyList<GeminiPart>? parts)
    {
        if (parts is null || parts.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            var inline = part.InlineData ?? part.InlineDataSnake;
            if (inline is not null && !string.IsNullOrWhiteSpace(inline.Data))
            {
                sb.Append(inline.ResolvedMimeType).Append(':').Append(Sha256Hex(inline.Data.Trim())).Append(';');
            }
        }
        return sb.ToString();
    }

    private static string ExtractGeminiText(IReadOnlyList<GeminiPart>? parts)
    {
        if (parts is null || parts.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            if (!string.IsNullOrEmpty(part.Text))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(part.Text);
            }
        }
        return sb.ToString();
    }

    private sealed record MatchEntry(string ConversationId, DateTimeOffset LastUsedAt);
}
