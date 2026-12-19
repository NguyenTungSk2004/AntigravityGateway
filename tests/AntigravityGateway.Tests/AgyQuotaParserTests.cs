using AntigravityGateway.Services;
using Xunit;

namespace AntigravityGateway.Tests;

public sealed class AgyQuotaParserTests
{
    [Fact]
    public void Parse_ValidAgyUsageJson_ExtractsGroupsAndBuckets()
    {
        const string sampleJson = """
        {
          "conversation_id": "",
          "status": "SUCCESS",
          "command": {
            "name": "usage",
            "data": {
              "description": "Within each group, models share a weekly limit and a 5-hour limit.",
              "groups": [
                {
                  "name": "Gemini Models",
                  "description": "Models within this group: Gemini Neon, Gemini Carbon, Gemini Helium, Gemini Hydrogen",
                  "buckets": [
                    {
                      "id": "gemini-weekly",
                      "name": "Weekly Limit Remaining",
                      "description": "It will refresh in 6 days.",
                      "window": "weekly",
                      "remaining_fraction": 0.803165,
                      "reset_time": "2026-12-26T13:32:03Z"
                    },
                    {
                      "id": "gemini-5h",
                      "name": "Five Hour Limit Remaining",
                      "window": "5h",
                      "remaining_fraction": 0.321622,
                      "reset_time": "2026-12-19T18:32:03Z"
                    }
                  ]
                },
                {
                  "name": "Claude and GPT models",
                  "buckets": [
                    {
                      "id": "3p-weekly",
                      "name": "Weekly Limit Remaining",
                      "window": "weekly",
                      "remaining_fraction": 1
                    }
                  ]
                }
              ]
            }
          }
        }
        """;

        var fetchedAt = DateTimeOffset.Parse("2026-12-20T00:00:00Z");
        var snapshot = AgyQuotaParser.Parse("acc1", sampleJson, fetchedAt);

        Assert.True(snapshot.Available);
        Assert.Equal("acc1", snapshot.WorkerId);
        Assert.Equal(2, snapshot.Groups.Count);

        var gemini = snapshot.Groups[0];
        Assert.Equal("Gemini Models", gemini.Name);
        Assert.Equal(2, gemini.Buckets.Count);
        Assert.Equal("gemini-weekly", gemini.Buckets[0].Id);
        Assert.Equal(80.32, gemini.Buckets[0].RemainingPercent);
        Assert.Equal(DateTimeOffset.Parse("2026-12-26T13:32:03Z"), gemini.Buckets[0].ResetTime);
        Assert.Equal(32.16, gemini.Buckets[1].RemainingPercent);

        var claude = snapshot.Groups[1];
        Assert.Equal("Claude and GPT models", claude.Name);
        Assert.Equal(100.0, claude.Buckets[0].RemainingPercent);
        Assert.Null(claude.Buckets[0].ResetTime);
    }

    [Fact]
    public void Parse_InvalidOrEmptyJson_ReturnsUnavailable()
    {
        var now = DateTimeOffset.UtcNow;
        var empty = AgyQuotaParser.Parse("acc1", "", now);
        Assert.False(empty.Available);
        Assert.NotNull(empty.Error);

        var bad = AgyQuotaParser.Parse("acc1", "{not json", now);
        Assert.False(bad.Available);
        Assert.Contains("parse", bad.Error!, StringComparison.OrdinalIgnoreCase);
    }
}
