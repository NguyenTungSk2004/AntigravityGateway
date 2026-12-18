using AntigravityGateway.Models;
using AntigravityGateway.Services;
using Xunit;

namespace AntigravityGateway.Tests;

public sealed class AgyStreamParserTests
{
    [Fact]
    public void ParseLine_InitEvent_ExtractsConversationId()
    {
        const string line = """{"event":"init","conversation_id":"conv-123","init":{"cwd":"F:\\Project\\AI"}}""";
        var evt = AgyStreamParser.ParseLine(line);

        Assert.NotNull(evt);
        Assert.Equal(AgyEventType.Init, evt.Type);
        Assert.Equal("conv-123", evt.ConversationId);
    }

    [Fact]
    public void ParseLine_AgentResponseDelta_ExtractsTextAndUsage()
    {
        const string line = """{"event":"step_update","step_update":{"conversation_id":"conv-123","step_index":1,"state":"DONE","step_type":"agent_response","text_delta":"Xin chao","usage":{"input_tokens":100,"output_tokens":12,"thinking_tokens":5,"cache_read_tokens":0,"total_tokens":112}}}""";
        var evt = AgyStreamParser.ParseLine(line);

        Assert.NotNull(evt);
        Assert.Equal(AgyEventType.TextDelta, evt.Type);
        Assert.Equal("Xin chao", evt.TextDelta);
        Assert.NotNull(evt.Usage);
        Assert.Equal(100, evt.Usage.InputTokens);
        Assert.Equal(12, evt.Usage.OutputTokens);
        Assert.Equal(112, evt.Usage.TotalTokens);
    }

    [Fact]
    public void ParseLine_ResultEvent_ExtractsStatusAndResponse()
    {
        const string line = """{"event":"result","result":{"conversation_id":"conv-123","status":"SUCCESS","response":"OK\n","usage":{"input_tokens":10,"output_tokens":2,"thinking_tokens":0,"cache_read_tokens":0,"total_tokens":12}}}""";
        var evt = AgyStreamParser.ParseLine(line);

        Assert.NotNull(evt);
        Assert.Equal(AgyEventType.Result, evt.Type);
        Assert.Equal("SUCCESS", evt.Status);
        Assert.Equal("OK\n", evt.FullResponse);
        Assert.Equal("conv-123", evt.ConversationId);
    }

    [Fact]
    public void ParseLine_NonJsonOrMalformed_ReturnsNull()
    {
        Assert.Null(AgyStreamParser.ParseLine(""));
        Assert.Null(AgyStreamParser.ParseLine("plain log line"));
        Assert.Null(AgyStreamParser.ParseLine("{invalid json"));
    }
}
