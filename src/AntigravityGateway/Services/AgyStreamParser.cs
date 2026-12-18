using System.Text.Json;
using AntigravityGateway.Models;

namespace AntigravityGateway.Services;

public static class AgyStreamParser
{
    public static AgyStreamEvent? ParseLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (!root.TryGetProperty("event", out var eventProp))
            {
                return new AgyStreamEvent(AgyEventType.Unknown, RawJson: trimmed);
            }

            var eventName = eventProp.GetString();
            return eventName switch
            {
                "init" => ParseInit(root, trimmed),
                "step_update" => ParseStepUpdate(root, trimmed),
                "result" => ParseResult(root, trimmed),
                "error" => ParseError(root, trimmed),
                _ => new AgyStreamEvent(AgyEventType.Unknown, RawJson: trimmed)
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AgyStreamEvent ParseInit(JsonElement root, string raw)
    {
        var conversationId = TryGetString(root, "conversation_id");
        return new AgyStreamEvent(
            Type: AgyEventType.Init,
            ConversationId: conversationId,
            RawJson: raw);
    }

    private static AgyStreamEvent ParseStepUpdate(JsonElement root, string raw)
    {
        if (!root.TryGetProperty("step_update", out var step) || step.ValueKind != JsonValueKind.Object)
        {
            return new AgyStreamEvent(AgyEventType.StepUpdate, RawJson: raw);
        }

        var conversationId = TryGetString(step, "conversation_id") ?? TryGetString(root, "conversation_id");
        var stepType = TryGetString(step, "step_type");
        var usage = ParseUsage(step);

        if (string.Equals(stepType, "agent_response", StringComparison.OrdinalIgnoreCase))
        {
            var textDelta = TryGetString(step, "text_delta");
            if (!string.IsNullOrEmpty(textDelta))
            {
                return new AgyStreamEvent(
                    Type: AgyEventType.TextDelta,
                    ConversationId: conversationId,
                    TextDelta: textDelta,
                    Usage: usage,
                    RawJson: raw);
            }
        }

        var thinkingDelta = TryGetString(step, "thinking_delta");
        if (!string.IsNullOrEmpty(thinkingDelta))
        {
            return new AgyStreamEvent(
                Type: AgyEventType.ThinkingDelta,
                ConversationId: conversationId,
                TextDelta: thinkingDelta,
                Usage: usage,
                RawJson: raw);
        }

        return new AgyStreamEvent(
            Type: AgyEventType.StepUpdate,
            ConversationId: conversationId,
            Usage: usage,
            RawJson: raw);
    }

    private static AgyStreamEvent ParseResult(JsonElement root, string raw)
    {
        if (!root.TryGetProperty("result", out var res) || res.ValueKind != JsonValueKind.Object)
        {
            return new AgyStreamEvent(AgyEventType.Result, RawJson: raw);
        }

        var conversationId = TryGetString(res, "conversation_id") ?? TryGetString(root, "conversation_id");
        var status = TryGetString(res, "status") ?? "SUCCESS";
        var response = TryGetString(res, "response");
        var error = TryGetString(res, "error");
        var usage = ParseUsage(res);

        return new AgyStreamEvent(
            Type: AgyEventType.Result,
            ConversationId: conversationId,
            FullResponse: response,
            Status: status,
            ErrorMessage: error,
            Usage: usage,
            RawJson: raw);
    }

    private static AgyStreamEvent ParseError(JsonElement root, string raw)
    {
        var message = TryGetString(root, "message")
                      ?? TryGetString(root, "error")
                      ?? "Unknown agy CLI error.";

        return new AgyStreamEvent(
            Type: AgyEventType.Error,
            ErrorMessage: message,
            RawJson: raw);
    }

    private static AgyTokenUsage? ParseUsage(JsonElement parent)
    {
        if (!parent.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new AgyTokenUsage(
            InputTokens: TryGetInt(u, "input_tokens"),
            OutputTokens: TryGetInt(u, "output_tokens"),
            ThinkingTokens: TryGetInt(u, "thinking_tokens"),
            CacheReadTokens: TryGetInt(u, "cache_read_tokens"),
            TotalTokens: TryGetInt(u, "total_tokens"));
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static int TryGetInt(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.TryGetInt32(out var val)
            ? val
            : 0;
    }
}
