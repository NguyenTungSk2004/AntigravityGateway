using System.Collections.Concurrent;

namespace AntigravityGateway.Services;

public sealed record ChatSession(
    string SessionId,
    string Model,
    string? Title,
    string? SystemInstruction,
    string? AgyConversationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int MessageCount,
    string? WorkerId = null);

public sealed class SessionStore
{
    private readonly ConcurrentDictionary<string, ChatSession> _sessions = new(StringComparer.Ordinal);

    public ChatSession Create(string model, string? title = null, string? systemInstruction = null)
    {
        var now = DateTimeOffset.UtcNow;
        var session = new ChatSession(
            SessionId: Guid.NewGuid().ToString("N"),
            Model: model,
            Title: title,
            SystemInstruction: systemInstruction,
            AgyConversationId: null,
            CreatedAt: now,
            UpdatedAt: now,
            MessageCount: 0);

        _sessions[session.SessionId] = session;
        return session;
    }

    public ChatSession? Get(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var session) ? session : null;

    public IReadOnlyList<ChatSession> List() =>
        _sessions.Values.OrderByDescending(s => s.UpdatedAt).ToList();

    public bool Delete(string sessionId) => _sessions.TryRemove(sessionId, out _);

    public ChatSession? UpdateAfterTurn(string sessionId, string? agyConversationId, string? workerId = null)
    {
        return _sessions.AddOrUpdate(
            sessionId,
            _ => throw new KeyNotFoundException($"Session '{sessionId}' not found."),
            (_, existing) => existing with
            {
                AgyConversationId = agyConversationId ?? existing.AgyConversationId,
                WorkerId = workerId ?? existing.WorkerId,
                UpdatedAt = DateTimeOffset.UtcNow,
                MessageCount = existing.MessageCount + 1
            });
    }
}
