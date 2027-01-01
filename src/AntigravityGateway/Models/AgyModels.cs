namespace AntigravityGateway.Models;

public sealed record ImageAttachment(string MimeType, string Base64Data);

/// <param name="Agent">Lean agent that runs the request; null keeps the CLI default, or the agent a resumed conversation started with.</param>
public sealed record AgyRunRequest(
    string Prompt,
    string Model,
    string? ConversationId = null,
    string? JsonSchema = null,
    int? TimeoutSeconds = null,
    IReadOnlyList<ImageAttachment>? Images = null,
    string? FallbackPrompt = null,
    IReadOnlyList<ImageAttachment>? FallbackImages = null,
    string? Agent = null);

/// <param name="InputTokens">Input tokens not served from cache; agy counts CacheReadTokens separately.</param>
/// <param name="TotalTokens">InputTokens + OutputTokens as reported by agy, i.e. without CacheReadTokens.</param>
public sealed record AgyTokenUsage(
    int InputTokens,
    int OutputTokens,
    int ThinkingTokens,
    int CacheReadTokens,
    int TotalTokens)
{
    /// <summary>Whole prompt size. OpenAI and Gemini both include cached tokens in their prompt count.</summary>
    public int PromptTokens => InputTokens + CacheReadTokens;
}

public enum AgyEventType
{
    Init,
    TextDelta,
    ThinkingDelta,
    StepUpdate,
    Result,
    Error,
    Unknown
}

public sealed record AgyStreamEvent(
    AgyEventType Type,
    string? ConversationId = null,
    string? TextDelta = null,
    string? FullResponse = null,
    string? Status = null,
    string? ErrorMessage = null,
    AgyTokenUsage? Usage = null,
    string? RawJson = null,
    string? WorkerId = null,
    Services.AgyErrorKind? ErrorKind = null,
    int? RetryAfterSeconds = null);

public sealed record AgyRunResult(
    string ResponseText,
    string? ConversationId,
    string Status,
    AgyTokenUsage? Usage,
    string? ErrorMessage = null,
    string? WorkerId = null,
    Services.AgyErrorKind? ErrorKind = null,
    int? RetryAfterSeconds = null)
{
    public bool IsSuccess => string.Equals(Status, "SUCCESS", StringComparison.OrdinalIgnoreCase) && ErrorMessage is null;
}

public sealed record AgyModelDescriptor(string Id, string DisplayName);

public sealed record AgyConversationSummary(
    string Id,
    string Size,
    string Modified,
    string Status,
    string Title,
    string? WorkerId = null);

public sealed record GeneratedImageData(byte[] Bytes, string FileExtension);

public sealed record WorkerUsageMetrics(
    long TotalRequests,
    long TotalInputTokens,
    long TotalOutputTokens,
    long TotalCacheReadTokens,
    long QuotaHitCount,
    DateTimeOffset? LastQuotaHitAt);

public sealed record ModelCooldownSnapshot(
    string Model,
    DateTimeOffset CooldownUntil,
    string? LastError);

public sealed record AgyQuotaBucket(
    string Id,
    string Name,
    string Window,
    double RemainingFraction,
    double RemainingPercent,
    DateTimeOffset? ResetTime = null,
    string? Description = null);

public sealed record AgyQuotaGroup(
    string Name,
    string? Description,
    IReadOnlyList<AgyQuotaBucket> Buckets);

public sealed record AgyWorkerQuotaSnapshot(
    string WorkerId,
    bool Available,
    DateTimeOffset FetchedAt,
    string? Description,
    IReadOnlyList<AgyQuotaGroup> Groups,
    string? Error = null);

public sealed record WorkerStatusSnapshot(
    string Id,
    string BaseUrl,
    bool Enabled,
    string Status,
    int ActiveRequests,
    int MaxConcurrentRequests,
    DateTimeOffset? CooldownUntil,
    string? LastError,
    WorkerUsageMetrics? Usage = null,
    IReadOnlyList<ModelCooldownSnapshot>? ModelCooldowns = null);
