using AntigravityGateway.Services;
using Xunit;

namespace AntigravityGateway.Tests;

public sealed class AgyErrorClassifierTests
{
    [Theory]
    [InlineData("{\"retryDelay\":\"45s\"}", 45)]
    [InlineData("Rate limit exceeded. Retry after 30s.", 30)]
    [InlineData("Quota exceeded, please try again in 2m 15s.", 135)]
    [InlineData("Your quota resets in 1h 5m", 3900)]
    [InlineData("Retry-After: 90", 90)]
    [InlineData("retry after 1s", 5)] // clamped to min 5s
    public void TryParseRetryAfter_ParsesAndClampsDuration(string message, int expectedSeconds)
    {
        var ok = AgyErrorClassifier.TryParseRetryAfter(message, out var duration);

        Assert.True(ok);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), duration);
    }

    [Fact]
    public void TryParseRetryAfter_ReturnsFalseWhenNoHintPresent()
    {
        Assert.False(AgyErrorClassifier.TryParseRetryAfter("RESOURCE_EXHAUSTED: generic quota error", out _));
        Assert.False(AgyErrorClassifier.TryParseRetryAfter("", out _));
    }
}
