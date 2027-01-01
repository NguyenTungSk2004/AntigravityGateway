using System.Net.Http.Json;
using System.Text.Json;
using AntigravityGateway.Services;
using Xunit;

namespace AntigravityGateway.Tests;

public sealed class JsonAnswerTests
{
    private const string GeminiUrl = "/v1beta/models/gemini-4-hydrogen-medium:generateContent";
    private static readonly object Schema = new { type = "object", properties = new { capital = new { type = "string" } } };

    [Theory]
    [InlineData("{\"a\":1}\n", "{\"a\":1}")]
    [InlineData("{\"a\": 1}\n{\"a\":1}\n", "{\"a\": 1}")]
    [InlineData("```json\n[1,2]\n```", "[1,2]")]
    [InlineData("Here [as asked]: {\"a\":\"}\"} Done.", "{\"a\":\"}\"}")]
    [InlineData("Không có dữ liệu", "Không có dữ liệu")]
    [InlineData("{\"a\": 1", "{\"a\": 1")]
    [InlineData("42", "42")]
    public void Clean_ReturnsOneJsonValue(string text, string expected) => Assert.Equal(expected, JsonAnswer.Clean(text));

    [Fact]
    public async Task GeminiSchema_GoesIntoThePromptOfTheLeanAgent()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync(GeminiUrl, new
        {
            contents = new[] { new { role = "user", parts = new[] { new { text = "Capital of France?" } } } },
            generationConfig = new { responseMimeType = "application/json", responseSchema = Schema }
        });

        var request = factory.FakeRunner.RecordedRequests[^1];
        Assert.Equal("gateway-chat", request.Agent);
        Assert.Null(request.JsonSchema);
        Assert.Contains("\"capital\":{\"type\":\"string\"}", request.Prompt);
    }

    [Fact]
    public async Task OpenAiFollowUp_DoesNotRepeatTheSchema_ButAnotherSchemaStartsOver()
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();
        object[] first = [new { role = "user", content = "Hello" }];
        object[] followUp = [.. first, new { role = "assistant", content = "Hello from agy!" }, new { role = "user", content = "Next" }];
        async Task<Models.AgyRunRequest> Send(object[] messages, object schema)
        {
            var format = new { type = "json_schema", json_schema = new { name = "n", schema } };
            await client.PostAsJsonAsync("/v1/chat/completions", new { messages, response_format = format });
            return factory.FakeRunner.RecordedRequests[^1];
        }

        Assert.Contains("\"capital\"", (await Send(first, Schema)).Prompt);

        var resumed = await Send(followUp, Schema);
        Assert.Equal("conv-fake-001", resumed.ConversationId);
        Assert.DoesNotContain("\"capital\"", resumed.Prompt);
        Assert.Contains("[Output Format]", resumed.Prompt);

        Assert.Null((await Send(followUp, new { type = "array" })).ConversationId);
    }

    [Theory]
    [InlineData("/v1/images/generations", "gateway-image")]
    [InlineData("/api/chat", "gateway-chat")]
    public async Task OtherEndpoints_UseALeanAgentToo(string url, string agent)
    {
        using var factory = new TestProxyFactory();
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync(url, new { message = "Hi", prompt = "A red apple" });

        Assert.Equal(agent, factory.FakeRunner.RecordedRequests[^1].Agent);
    }
}
