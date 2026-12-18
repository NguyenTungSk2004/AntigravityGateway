namespace AntigravityGateway.Services;

public enum AgyErrorKind
{
    None,
    QuotaExceeded,
    AuthFailed,
    TransportUnavailable,
    NonRetryable
}

public static class AgyErrorClassifier
{
    private static readonly string[] QuotaMarkers =
    [
        "429",
        "resource_exhausted",
        "resource exhausted",
        "quota",
        "rate limit",
        "rate_limit",
        "too many requests",
        "capacity",
        "overloaded",
        "exhausted your"
    ];

    private static readonly string[] AuthMarkers =
    [
        "401",
        "unauthenticated",
        "unauthorized",
        "login required",
        "not logged in",
        "token expired",
        "invalid credentials",
        "please sign in",
        "authentication"
    ];

    private static readonly string[] TransportMarkers =
    [
        "connection refused",
        "actively refused",
        "no such host",
        "worker http error",
        "502",
        "503",
        "504",
        "bad gateway",
        "service unavailable",
        "unable to connect",
        "failed to start agy cli"
    ];

    public static AgyErrorKind Classify(string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return AgyErrorKind.NonRetryable;
        }

        var lower = errorMessage.ToLowerInvariant();

        foreach (var marker in QuotaMarkers)
        {
            if (lower.Contains(marker, StringComparison.Ordinal))
            {
                return AgyErrorKind.QuotaExceeded;
            }
        }

        foreach (var marker in AuthMarkers)
        {
            if (lower.Contains(marker, StringComparison.Ordinal))
            {
                return AgyErrorKind.AuthFailed;
            }
        }

        foreach (var marker in TransportMarkers)
        {
            if (lower.Contains(marker, StringComparison.Ordinal))
            {
                return AgyErrorKind.TransportUnavailable;
            }
        }

        return AgyErrorKind.NonRetryable;
    }

    public static bool IsRetryable(AgyErrorKind kind) =>
        kind is AgyErrorKind.QuotaExceeded or AgyErrorKind.AuthFailed or AgyErrorKind.TransportUnavailable;
}
