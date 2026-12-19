using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using AntigravityGateway.Services;
using Xunit;

namespace AntigravityGateway.Tests;

public sealed class ConversationMatchStoreTests
{
    private static ConversationMatchStore CreateStore(int maxEntries = 100) =>
        new(Microsoft.Extensions.Options.Options.Create(new AgyProxyOptions
        {
            AutoConversationMaxEntries = maxEntries
        }));

    private static OpenAiMessage Msg(string role, string text, List<OpenAiToolCall>? toolCalls = null, string? toolCallId = null, string? name = null) =>
        new()
        {
            Role = role,
            Content = JsonDocument.Parse(JsonSerializer.Serialize(text)).RootElement.Clone(),
            ToolCalls = toolCalls,
            ToolCallId = toolCallId,
            Name = name
        };

    [Fact]
    public void FindLongestMatch_ReturnsNullOnFirstTurn_ThenMatchesContinuation()
    {
        var store = CreateStore();
        var scope = ConversationMatchStore.ComputeScopeHash("gemini-4-hydrogen-medium", "Be concise.");

        // Turn 1: [user("Hi")]
        var turn1 = new[] { Msg("user", "Hi") };
        var turn1Hashes = ConversationMatchStore.ComputeOpenAiChainHashes(turn1);
        Assert.Null(store.FindLongestMatch(scope, turn1Hashes));

        // Record assistant reply
        var afterTurn1 = ConversationMatchStore.AppendOpenAiAssistantHash(turn1Hashes[^1], "Hello!");
        store.RecordTurn(scope, afterTurn1, "conv-123");

        // Turn 2: [user("Hi"), assistant("Hello!"), user("How are you?")]
        var turn2 = new[] { Msg("user", "Hi"), Msg("assistant", "Hello!"), Msg("user", "How are you?") };
        var turn2Hashes = ConversationMatchStore.ComputeOpenAiChainHashes(turn2);
        var match = store.FindLongestMatch(scope, turn2Hashes);

        Assert.NotNull(match);
        Assert.Equal("conv-123", match.ConversationId);
        Assert.Equal(2, match.MatchedMessageCount);
    }

    [Fact]
    public void FindLongestMatch_ReturnsNullWhenHistoryOrScopeChanges()
    {
        var store = CreateStore();
        var scope = ConversationMatchStore.ComputeScopeHash("gemini-4-hydrogen-medium", "System A");
        var otherScope = ConversationMatchStore.ComputeScopeHash("gemini-4-hydrogen-medium", "System B");

        var turn1Hashes = ConversationMatchStore.ComputeOpenAiChainHashes([Msg("user", "Hi")]);
        var afterTurn1 = ConversationMatchStore.AppendOpenAiAssistantHash(turn1Hashes[^1], "Hello!");
        store.RecordTurn(scope, afterTurn1, "conv-1");

        // Different system prompt -> no match
        var turn2 = new[] { Msg("user", "Hi"), Msg("assistant", "Hello!"), Msg("user", "Next") };
        var turn2Hashes = ConversationMatchStore.ComputeOpenAiChainHashes(turn2);
        Assert.Null(store.FindLongestMatch(otherScope, turn2Hashes));

        // Edited earlier message -> no match
        var editedTurn2 = new[] { Msg("user", "Hi (edited)"), Msg("assistant", "Hello!"), Msg("user", "Next") };
        var editedHashes = ConversationMatchStore.ComputeOpenAiChainHashes(editedTurn2);
        Assert.Null(store.FindLongestMatch(scope, editedHashes));
    }

    [Fact]
    public void FindLongestMatch_MatchesToolCallLoops()
    {
        var store = CreateStore();
        var scope = ConversationMatchStore.ComputeScopeHash("gemini-4-hydrogen-medium", null);
        var toolCalls = new List<OpenAiToolCall>
        {
            new("call_1", "function", new OpenAiToolCallFunction("get_weather", "{\"city\":\"Hanoi\"}"))
        };

        var turn1Hashes = ConversationMatchStore.ComputeOpenAiChainHashes([Msg("user", "Weather in Hanoi?")]);
        var afterAssistant = ConversationMatchStore.AppendOpenAiAssistantHash(turn1Hashes[^1], null, toolCalls);
        store.RecordTurn(scope, afterAssistant, "conv-tools");

        var turn2 = new[]
        {
            Msg("user", "Weather in Hanoi?"),
            Msg("assistant", "", toolCalls: toolCalls),
            Msg("tool", "{\"temp\":26}", toolCallId: "call_1", name: "get_weather")
        };
        // Normalize assistant empty content to null check? Notice client usually sends null when tool_calls present
        turn2[1].Content = JsonDocument.Parse("null").RootElement.Clone();

        var turn2Hashes = ConversationMatchStore.ComputeOpenAiChainHashes(turn2);
        var match = store.FindLongestMatch(scope, turn2Hashes);

        Assert.NotNull(match);
        Assert.Equal("conv-tools", match.ConversationId);
        Assert.Equal(2, match.MatchedMessageCount);
    }

    [Fact]
    public void RecordTurn_EvictsOldestEntriesBeyondMaxLimit()
    {
        var store = CreateStore(maxEntries: 10);
        var scope = ConversationMatchStore.ComputeScopeHash("gemini-4-hydrogen-medium", null);

        string? firstHistoryHash = null;
        for (var i = 0; i < 12; i++)
        {
            var hashes = ConversationMatchStore.ComputeOpenAiChainHashes([Msg("user", $"q{i}")]);
            var after = ConversationMatchStore.AppendOpenAiAssistantHash(hashes[^1], $"a{i}");
            firstHistoryHash ??= after;
            store.RecordTurn(scope, after, $"conv-{i}");
        }

        // First entry should be evicted
        var firstFollowUp = ConversationMatchStore.ComputeOpenAiChainHashes([Msg("user", "q0"), Msg("assistant", "a0"), Msg("user", "next")]);
        Assert.Null(store.FindLongestMatch(scope, firstFollowUp));

        // Latest entry should still match
        var lastFollowUp = ConversationMatchStore.ComputeOpenAiChainHashes([Msg("user", "q11"), Msg("assistant", "a11"), Msg("user", "next")]);
        var match = store.FindLongestMatch(scope, lastFollowUp);
        Assert.NotNull(match);
        Assert.Equal("conv-11", match.ConversationId);
    }
}
