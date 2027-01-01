using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Services;

public sealed class PromptBuilder(IOptions<AgyProxyOptions> options)
{
    // Prompts are read by the model, not embedded in HTML: \uXXXX escapes only waste tokens.
    private static readonly JsonSerializerOptions PromptJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string BuildFromGeminiRequest(GeminiGenerateContentRequest request, int startIndex = 0)
    {
        var sb = new StringBuilder();

        var allContents = request.Contents ?? [];
        var isDelta = startIndex > 0 && startIndex < allContents.Count;
        var contents = isDelta ? allContents.Skip(startIndex).ToList() : allContents;

        if (contents.Count == 1 && IsUserOrEmptyRole(contents[0].Role))
        {
            sb.AppendLine(ExtractPartsText(contents[0].Parts));
        }
        else if (contents.Count > 0)
        {
            var latestUser = contents.LastOrDefault(c => IsUserOrEmptyRole(c.Role));
            var titleSeed = ExtractPartsText(latestUser?.Parts);
            if (!string.IsNullOrWhiteSpace(titleSeed))
            {
                sb.AppendLine(titleSeed);
                sb.AppendLine();
            }

            sb.AppendLine("[Conversation]");
            foreach (var content in contents)
            {
                var role = string.IsNullOrWhiteSpace(content.Role) ? "user" : content.Role.Trim().ToLowerInvariant();
                var label = role == "model" ? "Assistant" : "User";
                var text = ExtractPartsText(content.Parts);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    sb.AppendLine($"{label}: {text}");
                }
            }
            sb.AppendLine();
            sb.AppendLine("Respond as Assistant to the latest User message.");
        }

        if (!isDelta)
        {
            var sysInstruction = request.SystemInstruction ?? request.SystemInstructionSnake;
            var sysText = ExtractPartsText(sysInstruction?.Parts);
            if (!string.IsNullOrWhiteSpace(sysText))
            {
                sb.AppendLine();
                sb.AppendLine("[System Instruction]");
                sb.AppendLine(sysText);
            }
        }

        if (request.GenerationConfig is { } cfg)
        {
            if (cfg.WantsJson())
            {
                AppendJsonFormat(sb, cfg.GetSchema(), isDelta);
            }

            if (cfg.StopSequences is { Count: > 0 })
            {
                sb.AppendLine();
                sb.AppendLine($"[Stop Sequences]: {string.Join(", ", cfg.StopSequences)}");
            }
        }

        AppendSafetyFooter(sb);
        return sb.ToString().Trim();
    }

    public static List<ImageAttachment> ExtractGeminiImages(GeminiGenerateContentRequest request, int startIndex = 0)
    {
        var images = new List<ImageAttachment>();
        if (request.Contents is null) return images;

        var start = startIndex > 0 && startIndex < request.Contents.Count ? startIndex : 0;
        for (var i = start; i < request.Contents.Count; i++)
        {
            var content = request.Contents[i];
            if (content.Parts is null) continue;
            foreach (var part in content.Parts)
            {
                var inline = part.InlineData ?? part.InlineDataSnake;
                if (inline is not null && !string.IsNullOrWhiteSpace(inline.Data))
                {
                    images.Add(new ImageAttachment(inline.ResolvedMimeType, inline.Data.Trim()));
                }
            }
        }

        return images;
    }

    public string BuildFromOpenAiRequest(OpenAiChatCompletionRequest request, int startIndex = 0)
    {
        var sb = new StringBuilder();
        var hasActiveTools = HasActiveTools(request);

        var messages = request.Messages ?? [];
        var allNonSystem = messages
            .Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(m.Role, "developer", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var isDelta = startIndex > 0 && startIndex < allNonSystem.Count;
        var nonSystem = isDelta ? allNonSystem.Skip(startIndex).ToList() : allNonSystem;

        if (hasActiveTools)
        {
            if (isDelta)
            {
                // The resumed conversation already contains the full protocol and every tool schema.
                AppendToolProtocolReminder(sb, request.ToolChoice);
            }
            else
            {
                AppendToolProtocolHeader(sb, request.Tools!, request.ToolChoice);
            }
        }
        else if (isDelta && request.Tools is { Count: > 0 })
        {
            sb.AppendLine("[External Client Tools Protocol] Do not call any client tool in this response.");
            sb.AppendLine();
        }
        else if (!isDelta)
        {
            AppendSafetyHeader(sb);
        }

        if (!isDelta)
        {
            var systemParts = messages
                .Where(m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(m.Role, "developer", StringComparison.OrdinalIgnoreCase))
                .Select(m => m.GetTextContent())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();

            if (systemParts.Count > 0)
            {
                sb.AppendLine("[System Instruction]");
                sb.AppendLine(string.Join("\n", systemParts));
                sb.AppendLine();
            }
        }

        if (nonSystem.Count == 1 && string.Equals(nonSystem[0].Role, "user", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(nonSystem[0].GetTextContent());
        }
        else if (nonSystem.Count > 0)
        {
            sb.AppendLine("[Conversation]");
            foreach (var msg in nonSystem)
            {
                var role = msg.Role.Trim().ToLowerInvariant();
                if (role == "tool")
                {
                    var idText = string.IsNullOrWhiteSpace(msg.ToolCallId) ? "unknown" : msg.ToolCallId;
                    var nameText = string.IsNullOrWhiteSpace(msg.Name) ? "tool" : msg.Name;
                    sb.AppendLine($"ToolResult (id={idText}, name={nameText}): {UnescapeJsonText(msg.GetTextContent())}");
                }
                else if (role == "assistant" && msg.ToolCalls is { Count: > 0 })
                {
                    var text = msg.GetTextContent();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        sb.AppendLine($"Assistant: {text}");
                    }
                    sb.AppendLine($"Assistant [tool_calls]: {SerializeToolCalls(msg.ToolCalls)}");
                }
                else
                {
                    var label = role == "assistant" ? "Assistant" : "User";
                    var text = msg.GetTextContent();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        sb.AppendLine($"{label}: {text}");
                    }
                }
            }
            sb.AppendLine();
            sb.Append("Respond as Assistant to the latest message.");
        }

        if (request.WantsJson())
        {
            AppendJsonFormat(sb, request.GetResponseJsonSchema(), isDelta);
        }

        return sb.ToString().Trim();
    }

    private void AppendJsonFormat(StringBuilder sb, string? schema, bool isDelta)
    {
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("[Output Format]");
        if (isDelta)
        {
            // The resumed conversation already contains the schema.
            sb.AppendLine("Answer with one JSON value only, in the same format as before.");
            return;
        }

        sb.AppendLine("Answer with one strictly valid JSON value only, without markdown code fences or extra commentary.");
        if (schema is not null && !options.Value.EnableJsonSchemaResponseFormat)
        {
            sb.AppendLine($"It must match this JSON Schema: {CompactJson(schema)}");
        }
    }

    private static string CompactJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return JsonSerializer.Serialize(document.RootElement, PromptJsonOptions);
    }

    /// <summary>True when the request offers tools and does not disable them with tool_choice "none".</summary>
    public static bool HasActiveTools(OpenAiChatCompletionRequest request) =>
        request.Tools is { Count: > 0 } && !IsToolChoiceNone(request.ToolChoice);

    private static string SerializeToolCalls(IReadOnlyList<OpenAiToolCall> toolCalls)
    {
        var readable = toolCalls.Select(call => call.Function is null
            ? call
            : call with { Function = call.Function with { Arguments = UnescapeJsonText(call.Function.Arguments) } });
        return JsonSerializer.Serialize(readable, PromptJsonOptions);
    }

    /// <summary>
    /// Clients often send JSON text (tool arguments and tool results) already escaped as \uXXXX.
    /// Re-serializes such JSON with readable characters; any other text is returned unchanged.
    /// </summary>
    private static string UnescapeJsonText(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("\\u", StringComparison.Ordinal))
        {
            return text ?? string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(document.RootElement, PromptJsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return text;
        }
    }

    private static bool IsToolChoiceNone(JsonElement? toolChoice) =>
        toolChoice is { ValueKind: JsonValueKind.String } elem &&
        string.Equals(elem.GetString(), "none", StringComparison.OrdinalIgnoreCase);

    private static void AppendToolProtocolHeader(StringBuilder sb, IReadOnlyList<OpenAiTool> tools, JsonElement? toolChoice)
    {
        sb.AppendLine("[External Client Tools Protocol]");
        sb.AppendLine("Do NOT use any internal CLI/local filesystem/shell tools of your own environment.");
        sb.AppendLine("Instead, the CALLING CLIENT provides the external tools listed below and will execute them for you.");
        sb.AppendLine("NEVER claim you do not have access to these tools.");
        sb.AppendLine("Whenever you need to call one or more tools, emit ONLY XML-wrapped JSON blocks in this exact format:");
        sb.AppendLine("<tool_call>{\"name\":\"tool_name\",\"arguments\":{\"param\":\"value\"}}</tool_call>");
        sb.AppendLine("You may emit multiple <tool_call>...</tool_call> blocks in one response.");
        sb.AppendLine("After receiving ToolResult messages, continue calling more tools if needed or provide your final natural-language answer without <tool_call> tags.");

        var requirement = DescribeToolRequirement(toolChoice);
        if (requirement is not null)
        {
            sb.AppendLine(requirement);
        }

        sb.AppendLine();
        sb.AppendLine("[Available Client Tools]");
        foreach (var tool in tools)
        {
            var fn = tool.Function;
            if (fn is null || string.IsNullOrWhiteSpace(fn.Name)) continue;
            var paramsJson = fn.Parameters.HasValue ? fn.Parameters.Value.GetRawText() : "{}";
            sb.AppendLine($"- {fn.Name}: {fn.Description ?? string.Empty} | parameters: {paramsJson}");
        }
        sb.AppendLine();
    }

    private static void AppendToolProtocolReminder(StringBuilder sb, JsonElement? toolChoice)
    {
        sb.Append("[External Client Tools Protocol] Same client tools as before; call them only with ");
        sb.Append("<tool_call>{\"name\":\"tool_name\",\"arguments\":{...}}</tool_call> blocks, never your own environment's tools.");
        var requirement = DescribeToolRequirement(toolChoice);
        sb.AppendLine(requirement is null ? string.Empty : $" {requirement}");
        sb.AppendLine();
    }

    private static string? DescribeToolRequirement(JsonElement? toolChoice)
    {
        if (toolChoice is { ValueKind: JsonValueKind.String } choiceStr &&
            string.Equals(choiceStr.GetString(), "required", StringComparison.OrdinalIgnoreCase))
        {
            return "IMPORTANT: You MUST call at least one of the available client tools in your response.";
        }

        if (toolChoice is { ValueKind: JsonValueKind.Object } choiceObj &&
            choiceObj.TryGetProperty("function", out var fnProp) &&
            fnProp.TryGetProperty("name", out var nameProp) &&
            nameProp.ValueKind == JsonValueKind.String)
        {
            return $"IMPORTANT: You MUST call the tool '{nameProp.GetString()}' in your response.";
        }

        return null;
    }

    public string BuildForNativeMessage(string message, string? systemInstruction = null, bool isNewConversation = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine(message.Trim());
        if (isNewConversation)
        {
            if (!string.IsNullOrWhiteSpace(systemInstruction))
            {
                sb.AppendLine();
                sb.AppendLine("[System Instruction]");
                sb.AppendLine(systemInstruction.Trim());
            }
            AppendSafetyFooter(sb);
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Rough token estimate: ~4 ASCII characters per token, ~2 accented letters (e.g. Vietnamese) per token,
    /// and ~1 token per Chinese/Japanese/Korean character.
    /// </summary>
    public static int EstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        // Counted in quarter tokens to stay in integer arithmetic.
        long quarters = 0;
        foreach (var ch in text)
        {
            quarters += ch < 0x80 ? 1 : IsCjk(ch) ? 4 : 2;
        }

        return (int)Math.Min(int.MaxValue, (quarters + 3) / 4);
    }

    private static bool IsCjk(char ch) =>
        ch is >= '\u3000' and <= '\u30FF'      // CJK punctuation, Hiragana, Katakana
            or >= '\u3400' and <= '\u4DBF'     // CJK Extension A
            or >= '\u4E00' and <= '\u9FFF'     // CJK Unified Ideographs
            or >= '\uAC00' and <= '\uD7AF'     // Hangul syllables
            or >= '\uF900' and <= '\uFAFF'     // CJK compatibility ideographs
            or >= '\uFF00' and <= '\uFFEF';    // Full-width forms

    private void AppendSafetyFooter(StringBuilder sb)
    {
        var safety = options.Value.ChatOnlySystemPrompt;
        if (!string.IsNullOrWhiteSpace(safety))
        {
            sb.AppendLine();
            sb.AppendLine("[Policy]");
            sb.AppendLine(safety.Trim());
        }
    }

    private void AppendSafetyHeader(StringBuilder sb) => AppendSafetyFooter(sb);

    private static bool IsUserOrEmptyRole(string? role) =>
        string.IsNullOrWhiteSpace(role) || string.Equals(role, "user", StringComparison.OrdinalIgnoreCase);

    public static string ExtractPartsText(IReadOnlyList<GeminiPart>? parts)
    {
        if (parts is null || parts.Count == 0)
        {
            return string.Empty;
        }

        return string.Join("\n", parts.Where(p => !string.IsNullOrEmpty(p.Text)).Select(p => p.Text));
    }
}
