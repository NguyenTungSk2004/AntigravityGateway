using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using AntigravityGateway.Services;
using Microsoft.Extensions.Options;
using Xunit;

namespace AntigravityGateway.Tests;

public sealed class PromptBuilderTests
{
    private readonly PromptBuilder _builder = new(Microsoft.Extensions.Options.Options.Create(new AgyProxyOptions()));

    [Fact]
    public void BuildFromGeminiRequest_IncludesSystemInstructionAndMultiTurnContents()
    {
        var req = new GeminiGenerateContentRequest
        {
            SystemInstruction = new GeminiContent
            {
                Parts = [new GeminiPart { Text = "Answer concisely in Vietnamese." }]
            },
            Contents =
            [
                new GeminiContent { Role = "user", Parts = [new GeminiPart { Text = "Hi" }] },
                new GeminiContent { Role = "model", Parts = [new GeminiPart { Text = "Chao ban!" }] },
                new GeminiContent { Role = "user", Parts = [new GeminiPart { Text = "1+1=?" }] }
            ],
            GenerationConfig = new GeminiGenerationConfig { ResponseMimeType = "application/json" }
        };

        var prompt = _builder.BuildFromGeminiRequest(req);

        Assert.Contains("[Policy]", prompt);
        Assert.Contains("Answer concisely in Vietnamese.", prompt);
        Assert.Contains("strictly valid JSON", prompt);
        Assert.Contains("User: Hi", prompt);
        Assert.Contains("Assistant: Chao ban!", prompt);
        Assert.Contains("User: 1+1=?", prompt);
    }

    [Fact]
    public void BuildFromOpenAiRequest_FormatsSystemAndMessages()
    {
        var req = new OpenAiChatCompletionRequest
        {
            Messages =
            [
                new OpenAiMessage { Role = "system", Content = JsonDocument.Parse("\"Be brief.\"").RootElement.Clone() },
                new OpenAiMessage { Role = "user", Content = JsonDocument.Parse("\"Hello\"").RootElement.Clone() }
            ]
        };

        var prompt = _builder.BuildFromOpenAiRequest(req);

        Assert.Contains("Be brief.", prompt);
        Assert.Contains("Hello", prompt);
    }

    [Fact]
    public void BuildFromGeminiRequest_WithStartIndex_EmitsOnlyDeltaWithoutSystemInstruction()
    {
        var req = new GeminiGenerateContentRequest
        {
            SystemInstruction = new GeminiContent
            {
                Parts = [new GeminiPart { Text = "Answer concisely in Vietnamese." }]
            },
            Contents =
            [
                new GeminiContent { Role = "user", Parts = [new GeminiPart { Text = "Hi" }] },
                new GeminiContent { Role = "model", Parts = [new GeminiPart { Text = "Chao ban!" }] },
                new GeminiContent { Role = "user", Parts = [new GeminiPart { Text = "2+2=?" }] }
            ]
        };

        var delta = _builder.BuildFromGeminiRequest(req, startIndex: 2);

        Assert.Contains("2+2=?", delta);
        Assert.DoesNotContain("Chao ban!", delta);
        Assert.DoesNotContain("[System Instruction]", delta);
    }

    [Fact]
    public void BuildFromOpenAiRequest_WithStartIndex_EmitsOnlyDeltaWithoutSystemInstruction()
    {
        var req = new OpenAiChatCompletionRequest
        {
            Messages =
            [
                new OpenAiMessage { Role = "system", Content = JsonDocument.Parse("\"Be brief.\"").RootElement.Clone() },
                new OpenAiMessage { Role = "user", Content = JsonDocument.Parse("\"First question\"").RootElement.Clone() },
                new OpenAiMessage { Role = "assistant", Content = JsonDocument.Parse("\"First answer\"").RootElement.Clone() },
                new OpenAiMessage { Role = "user", Content = JsonDocument.Parse("\"Follow-up\"").RootElement.Clone() }
            ]
        };

        var delta = _builder.BuildFromOpenAiRequest(req, startIndex: 2);

        Assert.Contains("Follow-up", delta);
        Assert.DoesNotContain("First question", delta);
        Assert.DoesNotContain("First answer", delta);
        Assert.DoesNotContain("[System Instruction]", delta);
    }
}
