namespace AntigravityGateway.Models;

public sealed record ImageAttachment(string MimeType, string Base64Data);

public sealed record AgyRunRequest(
    string Prompt,
    string Model,
    string? ConversationId = null,
    string? JsonSchema = null,
    int? TimeoutSeconds = null,
    IReadOnlyList<ImageAttachment>? Images = null,
    string? FallbackPrompt = null,
    IReadOnlyList<ImageAttachment>? FallbackImages = null);

public sealed record AgyTokenUsage(
    int InputTokens,
    int OutputTokens,
    int ThinkingTokens,
    int CacheReadTokens,
    int TotalTokens);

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
