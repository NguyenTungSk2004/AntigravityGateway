using System.Text.Json;
using System.Text.RegularExpressions;
using AntigravityGateway.Models;

namespace AntigravityGateway.Services;

public sealed record ParsedToolCallResult(string CleanContent, List<OpenAiToolCall> ToolCalls);

/// <summary>
/// Parses OpenAI-compatible function tool calls emitted as &lt;tool_call&gt;{...}&lt;/tool_call&gt; blocks by text-only models.
/// </summary>
public static partial class OpenAiToolCallParser
{
    public static ParsedToolCallResult Parse(string? rawText, IReadOnlyCollection<string>? allowedToolNames = null)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new ParsedToolCallResult(string.Empty, []);
        }

        var allowed = allowedToolNames is { Count: > 0 }
            ? new HashSet<string>(allowedToolNames, StringComparer.OrdinalIgnoreCase)
            : null;

        var toolCalls = new List<OpenAiToolCall>();
        var cleaned = ToolCallTagRegex().Replace(rawText, match =>
        {
            var innerJson = match.Groups[1].Value.Trim();
            if (TryParseToolCalls(innerJson, allowed, toolCalls))
            {
                return string.Empty;
            }

            // Leave unparseable blocks intact so nothing is silently lost.
            return match.Value;
        });

        return new ParsedToolCallResult(cleaned.Trim(), toolCalls);
    }

    private static bool TryParseToolCalls(string json, HashSet<string>? allowed, List<OpenAiToolCall> output)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var addedAny = false;
                foreach (var element in root.EnumerateArray())
                {
                    addedAny |= TryAppendSingle(element, allowed, output);
                }
                return addedAny;
            }

            return TryAppendSingle(root, allowed, output);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryAppendSingle(JsonElement element, HashSet<string>? allowed, List<OpenAiToolCall> output)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!element.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var name = nameProp.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (allowed is not null && !allowed.Contains(name))
        {
            return false;
        }

        var argumentsJson = "{}";
        if (element.TryGetProperty("arguments", out var argsProp))
        {
            argumentsJson = argsProp.ValueKind switch
            {
                JsonValueKind.String => string.IsNullOrWhiteSpace(argsProp.GetString()) ? "{}" : argsProp.GetString()!,
                JsonValueKind.Object or JsonValueKind.Array => argsProp.GetRawText(),
                _ => "{}"
            };
        }

        var id = $"call_{Guid.NewGuid():N}"[..17];
        output.Add(new OpenAiToolCall(
            Id: id,
            Type: "function",
            Function: new OpenAiToolCallFunction(name, argumentsJson)));
        return true;
    }

    [GeneratedRegex(@"<tool_call>\s*([\s\S]*?)\s*</tool_call>", RegexOptions.IgnoreCase)]
    private static partial Regex ToolCallTagRegex();
}
