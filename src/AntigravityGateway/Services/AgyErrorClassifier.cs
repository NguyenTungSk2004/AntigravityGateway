using System.Text.RegularExpressions;

namespace AntigravityGateway.Services;

public enum AgyErrorKind
{
    None,
    QuotaExceeded,
    AuthFailed,
    TransportUnavailable,
    NonRetryable,
    Timeout
}

public static partial class AgyErrorClassifier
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

    public static bool TryParseRetryAfter(string? errorMessage, out TimeSpan duration)
    {
        duration = default;
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return false;
        }

        // Pattern 1: JSON retryDelay / retry_after_seconds (e.g. "retryDelay":"45s" or "retry_after": 60)
        var jsonDelayMatch = RetryDelayJsonRegex().Match(errorMessage);
        if (jsonDelayMatch.Success &&
            double.TryParse(jsonDelayMatch.Groups["val"].Value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var jsonSeconds) &&
            jsonSeconds > 0)
        {
            duration = ClampDuration(TimeSpan.FromSeconds(jsonSeconds));
            return true;
        }

        // Pattern 2: Natural phrasing ("retry after 45s", "try again in 2m 30s", "reset in 1h 15m", "Retry-After: 60")
        var phraseMatch = RetryPhraseRegex().Match(errorMessage);
        if (phraseMatch.Success)
        {
            var body = phraseMatch.Groups["body"].Value;
            var total = TimeSpan.Zero;
            var matchedUnit = false;

            foreach (Match part in DurationPartRegex().Matches(body))
            {
                if (!double.TryParse(part.Groups["num"].Value,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var num) || num < 0)
                {
                    continue;
                }

                var unit = part.Groups["unit"].Value.ToLowerInvariant();
                if (unit.StartsWith('h'))
                {
                    total += TimeSpan.FromHours(num);
                    matchedUnit = true;
                }
                else if (unit.StartsWith('m'))
                {
                    total += TimeSpan.FromMinutes(num);
                    matchedUnit = true;
                }
                else if (unit.StartsWith('s'))
                {
                    total += TimeSpan.FromSeconds(num);
                    matchedUnit = true;
                }
            }

            if (!matchedUnit &&
                double.TryParse(body.Trim(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var rawSeconds) &&
                rawSeconds > 0)
            {
                total = TimeSpan.FromSeconds(rawSeconds);
                matchedUnit = true;
            }

            if (matchedUnit && total > TimeSpan.Zero)
            {
                duration = ClampDuration(total);
                return true;
            }
        }

        return false;
    }

    private static TimeSpan ClampDuration(TimeSpan value)
    {
        var min = TimeSpan.FromSeconds(5);
        var max = TimeSpan.FromHours(24);
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }

    [GeneratedRegex(@"(?:retryDelay|retry_delay|retry_after(?:_seconds)?)\s*""?\s*:\s*""?(?<val>\d+(?:\.\d+)?)s?""?", RegexOptions.IgnoreCase)]
    private static partial Regex RetryDelayJsonRegex();

    [GeneratedRegex(@"(?:retry[-\s]?after|try\s+again\s+in|resets?\s+in)\s*:?\s*(?<body>(?:\d+(?:\.\d+)?\s*(?:hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)\s*,?\s*)+|\d+(?:\.\d+)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RetryPhraseRegex();

    [GeneratedRegex(@"(?<num>\d+(?:\.\d+)?)\s*(?<unit>hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DurationPartRegex();
}
